// SPDX-License-Identifier: MPL-2.0
using System.IO;
namespace FlintBox;

// External users may opt into a portable data folder. Existing installations keep their location.
internal static class LocalData
{
    static readonly Lazy<string> DirectoryRoot=new(Resolve);
    internal static string Root => DirectoryRoot.Value;
    internal static bool OnDisk(string path)
    {
        if(!Path.IsPathFullyQualified(path) || path.Length<3 || !char.IsAsciiLetter(path[0]) ||
            path[1]!=':' || path[2]!='\\'||path[2..].Contains(':'))return false;
        return new DriveInfo(path[..3]).DriveType is DriveType.Fixed or DriveType.Removable;
    }
    private static string Resolve()
    {
        string portable=Path.Combine(AppContext.BaseDirectory,"FlintBox.data");
        string legacy=@"D:\FlintBox\Public";
        string preferred=Environment.GetEnvironmentVariable("FLINTBOX_PUBLIC_DATA")??"";
        var value=Choose(preferred,portable,Directory.Exists(portable),legacy,
            (AppContext.BaseDirectory.StartsWith(@"D:\",StringComparison.OrdinalIgnoreCase) || Directory.Exists(legacy)),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        if(!OnDisk(value))throw new IOException("Нужен абсолютный путь к локальному каталогу данных.");
        return AdminBackup.SafeDestination(value);
    }
    private static string Choose(string preferred,string portable,bool portableExists,string legacy,bool preserve,string local)
    {
        if(preferred.Length>0)return preferred;
        if(portableExists)return portable;
        if(preserve)return legacy;
        if(string.IsNullOrEmpty(local))throw new IOException("Нет локального каталога.");
        return Path.Combine(local,"FlintBox","Public");
    }
    internal static bool NeedsDataSelection(string nextFolder)
    {
        if(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FLINTBOX_PUBLIC_DATA")))return false;
        string legacy=@"D:\FlintBox\Public";
        return DifferentLocation(Root,Choose("", "", false, legacy,
            nextFolder.StartsWith(@"D:\",StringComparison.OrdinalIgnoreCase)||Directory.Exists(legacy),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
    }
    private static bool DifferentLocation(string current,string target) =>
        !string.Equals(Path.TrimEndingDirectorySeparator(current),Path.TrimEndingDirectorySeparator(target),StringComparison.OrdinalIgnoreCase);
    internal static string Child(params string[] parts)=>AdminBackup.SafeDestination(Path.Combine([Root,..parts]));
    internal static void CheckOffline()
    {
        if(!DifferentLocation(@"D:\app\FlintBox.data",@"D:\FlintBox\Public") ||
           DifferentLocation(@"D:\app\",@"d:\App") ||
           Choose("","portable",false,"old",false,"user")!=Path.Combine("user","FlintBox","Public") ||
           Choose("","portable",false,"old",true,"user")!="old"||
           Choose("","portable",true,"old",true,"user")!="portable"||
           Choose("explicit","portable",true,"old",true,"user")!="explicit"||
           OnDisk("relative")||OnDisk(@"\\dummy\share")||OnDisk(@"D:\test:ads"))
            throw new InvalidDataException("Local data location error");
    }
}
