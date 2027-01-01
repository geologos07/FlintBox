// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace FlintBox;

internal sealed partial class UpdateCenter
{
    private readonly TextBox feed=new(){MaxLength=1500,Margin=new(0,0,6,3)};
    private static Uri DirectoryUri(string raw)
    {
        if(!Uri.TryCreate(raw.Trim(),UriKind.Absolute,out var url) || url.Scheme!="https" ||
            url.UserInfo.Length!=0 || !url.IsDefaultPort || url.HostNameType!=UriHostNameType.Dns ||
            url.Query.Length!=0 || url.Fragment.Length!=0 || url.IsLoopback || url.Authority.Contains('@') ||
            raw.Contains('@') || raw.Contains('\\') || raw.Any(char.IsControl))
            throw new InvalidDataException("HTTPS directory required.");
        return new Uri(url.AbsoluteUri.TrimEnd('/')+"/");
    }

    private async Task OnlineAsync(bool download)
    {
        var address=feed.Text;
        string key=publicKey.Text, pin=fingerprint.Text.Trim();
        if(!IsHash(pin)||key.Length==0||address.Length==0){
            result.Text=L("Для проверки укажите канал HTTPS, ключ издателя и независимый отпечаток.",
                "Enter the HTTPS directory, publisher key and independent fingerprint.");return;
        }
        string? parent=null;
        if(download){
            var picker=new OpenFolderDialog();
            if(picker.ShowDialog(this)!=true)return;
            parent=picker.FolderName;
        }
        await RunAsync(cancellation=>{
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            using var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,
                UseDefaultCredentials=false,UseProxy=false,AutomaticDecompression=DecompressionMethods.None});
            var uri=DirectoryUri(address);
            var token=timeout.Token;
            byte[] manifest=Fetch(http,new(uri,"manifest.json"),ManifestLimit,token);
            byte[] signature=Fetch(http,new(uri,"manifest.sig"),128,token);
            if(!VerifySignature(manifest,signature,Encoding.UTF8.GetString(SmallFile(key,8192)),pin))
                throw new CheckException("Не подтверждён издатель.","Publisher verification failed.");
            var release=ReadRelease(manifest,edition);
            var comparison=ParseVersion(release.Version).CompareTo(new Version(installed.Major,installed.Minor,installed.Build));
            string? destination=null;
            if(parent!=null){
                destination=SafePath(Path.Combine(parent,$"FlintBox-{edition}-{release.Version}-bundle"));
                if(comparison<0)throw new CheckException("Версия старее установленной.","Older version rejected.");
                StoreBundle(destination,manifest,signature,release.PackageBytes,output=>{
                    using var response=http.Send(new HttpRequestMessage(HttpMethod.Get,new Uri(uri,"package.zip")),HttpCompletionOption.ResponseHeadersRead,token);
                    if(response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentLength is long n && n!=release.PackageBytes)
                        throw new InvalidDataException();
                    using var stream=response.Content.ReadAsStream(token);
                    using var cancel=token.Register(stream.Dispose);
                    if(!Matches(release.PackageSha256,CopyHash(stream,output,release.PackageBytes,token)))throw new InvalidDataException();
                    output.Flush();output.Position=0;
                    using var zip=new ZipArchive(output,ZipArchiveMode.Read,true);
                    VerifyEntries(zip,release.Files,token);
                    VerifyIdentity(zip.GetEntry("FlintBox.dll")!,release.Version,edition);
                },token);
            }
            return $"{release.Version} · {edition} · {release.Mode}\n"+
                (comparison>0?L("Есть обновление","Update available"):comparison==0?L("Версии совпадают","Up to date"):L("Установлена более новая версия","Installed version is newer"))+
                $"\n{release.Source}\n{release.Notes}\n{destination}";
        });
    }

    private static void CheckTarget(string target)
    {
        if(Path.Exists(target) || target.StartsWith(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)+
            Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new CheckException("Выберите отдельный каталог вне установленного приложения.",
                "Choose a separate folder outside the running application.");
    }

    // A virus checker or indexer can still hold a handle after all of our streams close.
    private static void CommitDirectory(string stage,string target,CancellationToken token)
    {
        for(int attempt=0;;attempt++){
            token.ThrowIfCancellationRequested();
            try{
                Directory.Move(SafePath(stage),SafePath(target));
                return;
            }catch(IOException error) when(attempt<5 && (error.HResult & 0xFFFF) is 5 or 32 or 33 &&
                Directory.Exists(stage) && !Path.Exists(target)){
                if(token.WaitHandle.WaitOne(50<<attempt))token.ThrowIfCancellationRequested();
            }
        }
    }

    private static void StoreBundle(string path,byte[] manifest,byte[] signature,long size,
        Action<FileStream> write,CancellationToken token,Action<string>? verifyStage=null)
    {
        var target=SafePath(path);
        CheckTarget(target);
        var stage=SafePath(target+"."+Guid.NewGuid().ToString("N")+".part");
        Directory.CreateDirectory(stage);
        var files=new List<string>();
        void Add(string name,byte[] data){
            string file=SafePath(Path.Combine(stage,name));
            using var stream=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            files.Add(file);
            stream.Write(data);
        }
        try{
            Add("manifest.json",manifest);
            Add("manifest.sig",signature);
            var zip=SafePath(Path.Combine(stage,"package.zip"));
            WritePrepared(zip,size,write,token);
            files.Add(zip);
            token.ThrowIfCancellationRequested();
            verifyStage?.Invoke(stage);
            token.ThrowIfCancellationRequested();
            CommitDirectory(stage,target,token);
        }catch{
            CleanStage(stage,files,[stage]);
            throw;
        }
    }

    private static void CleanStage(string stage,IEnumerable<string> files,IEnumerable<string> directories)
    {
        foreach(string file in files)
            try{File.Delete(SafePath(file));}catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
        foreach(var folder in directories.Distinct().OrderByDescending(x=>x.Length))
            if(folder==stage || folder.StartsWith(stage+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                try{Directory.Delete(SafePath(folder),false);}catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
    }

    private static byte[] Fetch(HttpClient client,Uri source,int maximum,CancellationToken token)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,source);
        using var response=client.Send(request,HttpCompletionOption.ResponseHeadersRead,token);
        if(response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentLength>maximum)throw new InvalidDataException();
        using var stream=response.Content.ReadAsStream(token);
        using var cancel=token.Register(stream.Dispose);
        byte[] buffer=new byte[maximum+1];
        int length=stream.ReadAtLeast(buffer,buffer.Length,false);
        if(length==0||length>maximum||response.Content.Headers.ContentLength is long n && n!=length)
            throw new InvalidDataException();
        return buffer[..length];
    }

    private async Task InstallCopyAsync()
    {
        string folder=bundle.Text,key=publicKey.Text,pin=fingerprint.Text.Trim();
        if(folder.Length==0 || key.Length==0 || !IsHash(pin)){
            result.Text=L("Выберите подписанный комплект, ключ и отпечаток.","Select a signed bundle, key and fingerprint.");return;
        }
        var picker=new OpenFolderDialog();
        if(picker.ShowDialog(this)!=true)return;
        var parent=picker.FolderName;
        await RunAsync(token=>{
            var release=VerifyRelease(folder,key,pin,edition,installed,null,token);
            if(ParseVersion(release.Version)<new Version(installed.Major,installed.Minor,installed.Build))throw new InvalidDataException();
            var target=SafePath(Path.Combine(parent,$"FlintBox-{edition}-{release.Version}"));
            CheckTarget(target);
            if(new DriveInfo(Path.GetPathRoot(target)!).AvailableFreeSpace<release.Files.Sum(c=>c.Bytes))
                throw new IOException();
            string reminder=LocalData.NeedsDataSelection(target) ? DataReminder() : "";
            using var input=OpenLocal(Path.Combine(folder,"package.zip"));
            if(input.Length!=release.PackageBytes || !Matches(release.PackageSha256,HashStream(input,input.Length,token)))
                throw new InvalidDataException();
            input.Position=0;
            using var zip=new ZipArchive(input,ZipArchiveMode.Read);
            string staging=SafePath(target+"."+Guid.NewGuid().ToString("N")+".part");
            Directory.CreateDirectory(staging);
            var created=new List<string>();
            var folders=new HashSet<string>{staging};
            try{
                foreach(var file in release.Files){
                    token.ThrowIfCancellationRequested();
                    string path=SafePath(Path.Combine(staging,file.Name));
                    if(!path.StartsWith(staging+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();
                    for(var dir=Path.GetDirectoryName(path);dir!=null && dir.Length>staging.Length;dir=Path.GetDirectoryName(dir))
                        folders.Add(dir);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var writer=new FileStream(SafePath(path),FileMode.CreateNew,FileAccess.Write,FileShare.None);
                    created.Add(path);
                    using var stream=(zip.GetEntry(file.Name)??throw new InvalidDataException()).Open();
                    if(!Matches(file.Sha256,CopyHash(stream,writer,file.Bytes,token)))throw new InvalidDataException();
                }
                token.ThrowIfCancellationRequested();
                CommitDirectory(staging,target,token);
                return L("Сборка проверена и распакована. Запустите вручную из ","Verified. Start manually from ")+target+reminder;
            }catch{
                CleanStage(staging,created,folders);
                throw;
            }
        });
    }

    private sealed class Fixture(HttpStatusCode code,int size):HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request,CancellationToken token)
        {token.ThrowIfCancellationRequested();return new(code){Content=new ByteArrayContent(new byte[size])};}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)=>Task.FromResult(Send(request,token));
    }
    private static void CheckRoundTrip()
    {
        var current=typeof(UpdateCenter).Assembly.GetName().Version!;
        var channel=typeof(UpdateCenter).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute),false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion.Contains("-public",StringComparison.Ordinal)?"public":"working";
        var directory=Directory.CreateTempSubdirectory("FlintBox-InstallCheck-");
        try{
            string PathTo(string file)=>SafePath(Path.Combine(directory.FullName,file));
            var download=PathTo("download");
            try{
                StoreBundle(download,[1],[2],1,_=>throw new IOException(),default);
                throw new InvalidOperationException("Failed download accepted");
            }catch(IOException){}
            if(directory.EnumerateFileSystemInfos().Any())throw new IOException("Abandoned transfer");
            StoreBundle(download,[1],[2],1,output=>output.WriteByte(3),default);
            foreach(var (name,value) in new[]{("manifest.json",1),("manifest.sig",2),("package.zip",3)}){
                var item=Path.Combine(download,name);
                if(!File.ReadAllBytes(item).SequenceEqual(new byte[]{(byte)value}))throw new InvalidDataException();
                File.Delete(item);
            }
            Directory.Delete(download,false);
            string backup=PathTo("backup.zip"), recovered=PathTo("package.zip");
            SaveBackup(channel,current,backup,default);
            PrepareRollback(channel,backup,recovered,default);
            using var signer=System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var contents=File.ReadAllBytes(recovered);
            using var source=new ZipArchive(new MemoryStream(contents),ZipArchiveMode.Read);
            var inventory=source.Entries.Select(e=>{
                using var input=e.Open();
                return new Component(e.FullName,e.Length,HashStream(input,e.Length,default));
            }).ToArray();
            string mode=inventory.Any(x=>x.Name.StartsWith("runtime/")||x.Name=="coreclr.dll")?"offline":"portable";
            if(mode=="offline" && inventory.Any(x=>x.Name.StartsWith("runtime/"))){
                var reduced=inventory.Select(x=>x.Name).Where(x=>!x.EndsWith("/System.Console.dll",StringComparison.Ordinal));
                try{
                    CheckFrameworks(reduced,name=>SmallFile(Path.Combine(AppContext.BaseDirectory,name),ManifestLimit));
                    throw new InvalidDataException("Dependency test failed to reject the package.");
                }catch(InvalidDataException ex)when(ex.Message=="Runtime dependency missing."){}
            }
            string version=current.ToString(3);
            var release=new Release(1,channel,version,mode,"https://github.com/geologos07/FlintBox/tree/v"+version,
                "fixture",contents.Length,Digest(contents),inventory);
            var manifest=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(release,Json);
            File.WriteAllBytes(PathTo("manifest.json"),manifest);
            File.WriteAllBytes(PathTo("manifest.sig"),signer.SignData(manifest,System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence));
            File.WriteAllText(PathTo("check.pem"),signer.ExportSubjectPublicKeyInfoPem());
            var pin=Digest(signer.ExportSubjectPublicKeyInfo());
            VerifyRelease(directory.FullName,PathTo("check.pem"),pin,channel,current,null,default);
            contents[0]^=1;File.WriteAllBytes(recovered,contents);
            try{VerifyRelease(directory.FullName,PathTo("check.pem"),pin,channel,current,null,default);}
            catch(CheckException){return;}
            throw new InvalidDataException("A modified package was accepted.");
        }finally{
            foreach(string name in new[]{"manifest.json","manifest.sig","check.pem","backup.zip","package.zip"})
                File.Delete(SafePath(Path.Combine(directory.FullName,name)));
            directory.Delete(false);
        }
    }

    private static void CheckOnlineOffline()
    {
        var url=DirectoryUri("https://updates.example/release");
        using var ok=new HttpClient(new Fixture(HttpStatusCode.OK,12));
        if(Fetch(ok,url,12,default).Length!=12)throw new InvalidOperationException();
        foreach(var code in new[]{HttpStatusCode.OK,HttpStatusCode.Found,HttpStatusCode.ServiceUnavailable}){
            using var fixture=new HttpClient(new Fixture(code,13));
            try{Fetch(fixture,url,12,default);throw new InvalidOperationException("Download bounds");}
            catch(InvalidDataException){}
        }
        try{Fetch(ok,url,12,new CancellationToken(true));throw new InvalidOperationException("Cancelled request");}
        catch(OperationCanceledException){}
    }
}
