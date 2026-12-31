// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlintBox;

internal sealed class MemoryHistory(string device)
{
    private const long SizeLimit=128*1024*1024;
    private const int LinesLimit=7200;
    private static readonly object DiskLock=new();
    private readonly string directory=Path.Combine(@"D:\FlintBox\Public\History",
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(device))));

    private string SettingsPath => Path.Combine(directory,"thresholds.json");

    private void EnsureDirectory()
    {
        for(var current=new DirectoryInfo(directory);current.Parent is not null;current=current.Parent)
            if(current.Exists && (current.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new IOException("Хранилище истории перенаправлено.");
        Directory.CreateDirectory(directory);
    }

    internal (List<MemorySample> History, MemoryThresholds Settings) Load(DateTimeOffset now)
    {
        lock(DiskLock)
        {
            EnsureDirectory();
            var files=Files(now).OrderBy(f=>f.Name);
            var history=new List<MemorySample>();
            foreach(var file in files)
            {
                if(file.Length>SizeLimit) continue;
                foreach(string line in File.ReadLines(file.FullName).Take(120))
                {
                    if(history.Count>=LinesLimit) break;
                    if(line.Length is 0 or >512*1024) continue;
                    try
                    {
                        using var data=new MemoryStream(Convert.FromBase64String(line));
                        using var gzip=new GZipStream(data,CompressionMode.Decompress);
                        using var decoded=new MemoryStream();
                        var buffer=new byte[4096];
                        int count;
                        while((count=gzip.Read(buffer))>0)
                        {
                            if(decoded.Length+count>1024*1024) throw new InvalidDataException();
                            decoded.Write(buffer,0,count);
                        }
                        var sample=JsonSerializer.Deserialize<MemorySample>(decoded.ToArray());
                        if(sample is not null && sample.Time>=now.AddHours(-49) && sample.Time<=now.AddMinutes(2)) history.Add(sample);
                    }
                    catch(Exception error) when(error is FormatException or InvalidDataException or JsonException){}
                }
            }
            var settings=File.Exists(SettingsPath) && new FileInfo(SettingsPath).Length<=4096
                ? JsonSerializer.Deserialize<MemoryThresholds>(File.ReadAllText(SettingsPath)) : null;
            return (history.OrderBy(x=>x.Time).ToList(),settings is { Valid:true } ? settings : new());
        }
    }

    internal void SaveSettings(MemoryThresholds settings)
    {
        lock(DiskLock)
        {
            EnsureDirectory();
            string staging=Path.Combine(directory,$"settings-{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(staging,JsonSerializer.Serialize(settings));
                File.Move(staging,SettingsPath,true);
            }
            finally { if(File.Exists(staging)) File.Delete(staging); }
        }
    }

    internal void Append(MemorySample sample)
    {
        lock(DiskLock)
        {
            EnsureDirectory();
            string file=Path.Combine(directory,$"{sample.Time.UtcDateTime:yyyyMMddHH}.ram");
            if(File.Exists(file) && (File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("Файл истории перенаправлен.");
            using var compressed=new MemoryStream();
            using(var gzip=new GZipStream(compressed,CompressionLevel.Fastest,true)) JsonSerializer.Serialize(gzip,sample);
            File.AppendAllText(file,Convert.ToBase64String(compressed.ToArray())+Environment.NewLine);
            var files=Files(sample.Time).OrderByDescending(item=>item.Name);
            long size=0;
            foreach(var item in files)
            {
                size+=item.Length;
                if(size>SizeLimit) item.Delete();
            }
        }
    }

    private List<FileInfo> Files(DateTimeOffset now)
    {
        string cutoff=now.UtcDateTime.AddHours(-49).ToString("yyyyMMddHH",System.Globalization.CultureInfo.InvariantCulture);
        var files=new List<FileInfo>();
        foreach(var file in new DirectoryInfo(directory).EnumerateFiles("*.ram"))
        {
            if(!Regex.IsMatch(file.Name,@"\A[0-9]{10}\.ram\z") || (file.Attributes&FileAttributes.ReparsePoint)!=0) continue;
            if(string.CompareOrdinal(file.Name[..10],cutoff)<0) file.Delete();
            else files.Add(file);
        }
        return files;
    }
}
