using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace PCasa.App.Services;

public sealed class RawPreviewOptions
{
    private static string SettingsPath=>Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData),"PCasa","raw-preview-cache.json");
    public long MaximumBytes {get;set;}=0;
    public const long MaximumAllowedBytes=100L*1024*1024*1024*1024;
    public bool IsValid()=>MaximumBytes>=0&&MaximumBytes<=MaximumAllowedBytes;
    public static RawPreviewOptions Load()
    {
        try
        {
            if(File.Exists(SettingsPath)&&JsonSerializer.Deserialize<RawPreviewOptions>(
                File.ReadAllText(SettingsPath)) is { } value&&value.IsValid())return value;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException){}
        return new();
    }
    public void Save()
    {
        if(!IsValid())throw new ArgumentOutOfRangeException(nameof(MaximumBytes));
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        string temporary=SettingsPath+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllText(temporary,JsonSerializer.Serialize(this));File.Move(temporary,SettingsPath,true);}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
}

// One owner of derived RAW JPEGs. Import, analysis and export use temporary
// leases; only the single-image viewer may retain a bounded reusable copy.
public sealed class RawPreviewCache
{
    private sealed class Entry(long bytes,DateTime lastUse)
    {
        public long Bytes=bytes;
        public DateTime LastUse=lastUse;
        public int Pins;
    }
    private readonly object _gate=new();
    private readonly string _root;
    private readonly string _work;
    private readonly Dictionary<string,Entry> _entries=new(StringComparer.OrdinalIgnoreCase);
    private long _maximum,_total;
    private bool _initialized;
    public static RawPreviewCache Shared {get;}=new(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData),"PCasa","raw-previews"),RawPreviewOptions.Load().MaximumBytes);
    public RawPreviewCache(string root,long maximumBytes)
    {
        _root=Path.GetFullPath(root);_maximum=maximumBytes;
        _work=Path.Combine(_root,"work",Environment.ProcessId+"-"+Guid.NewGuid().ToString("N"));
        if(maximumBytes<0)throw new ArgumentOutOfRangeException(nameof(maximumBytes));
    }

    private static bool IsHash(string value)=>value.Length==64&&value.All(Uri.IsHexDigit);
    private static bool DeleteDerived(string path)
    {
        try{File.Delete(path);return true;}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return false;}
    }
    private static bool Alive(int pid)
    {
        try{using var process=Process.GetProcessById(pid);return !process.HasExited;}
        catch(ArgumentException){return false;}
        catch(System.ComponentModel.Win32Exception){return true;}
    }

    private void Initialize()
    {
        if(_initialized)return;
        _entries.Clear();_total=0;
        Directory.CreateDirectory(_root);
        // Only existing hash-addressed JPEGs belong to this cache.
        foreach(var folder in Directory.EnumerateDirectories(_root))
        {
            string prefix=Path.GetFileName(folder);
            if(prefix.Length!=2||!prefix.All(Uri.IsHexDigit))continue;
            if((File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0)continue;
            // Alpha.216 could leave an extraction scratch file after a crash.
            foreach(var path in Directory.EnumerateFiles(folder,"*.tmp",SearchOption.TopDirectoryOnly))
            {
                var pieces=Path.GetFileName(path).Split('.');
                if(pieces.Length==4&&IsHash(pieces[0])&&pieces[0].StartsWith(prefix,StringComparison.OrdinalIgnoreCase)&&
                   pieces[1]=="jpg"&&Guid.TryParseExact(pieces[2],"N",out _)&&pieces[3]=="tmp")
                    DeleteDerived(path);
            }
            foreach(var path in Directory.EnumerateFiles(folder,"*.jpg",SearchOption.TopDirectoryOnly))
            {
                string hash=Path.GetFileNameWithoutExtension(path);
                if(!IsHash(hash)||!hash.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))continue;
                var file=new FileInfo(path);
                if((file.Attributes&FileAttributes.ReparsePoint)!=0)continue;
                _entries[path]=new(file.Length,file.LastWriteTimeUtc);_total+=file.Length;
            }
        }
        var workRoot=Path.Combine(_root,"work");
        if(Directory.Exists(workRoot))
        foreach(var folder in Directory.EnumerateDirectories(workRoot))
        {
            string[] name=Path.GetFileName(folder).Split('-',2);
            if(name.Length!=2||!int.TryParse(name[0],out int pid)||!Guid.TryParseExact(name[1],"N",out _)||Alive(pid))continue;
            if((File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0)continue;
            try{Directory.Delete(folder,true);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){}
        }
        _initialized=true;
    }

    private bool Remove(string path,Entry entry)
    {
        if(entry.Pins!=0||!DeleteDerived(path))return false;
        _entries.Remove(path);_total-=entry.Bytes;return true;
    }

    private void Trim(long wanted)
    {
        if(_total<=wanted)return;
        foreach(var pair in _entries.OrderBy(p=>p.Value.LastUse).ToArray())
        {
            if(_total<=wanted)break;
            Remove(pair.Key,pair.Value);
        }
    }

    public long SetLimit(long maximumBytes)
    {
        if(maximumBytes<0||maximumBytes>RawPreviewOptions.MaximumAllowedBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        lock(_gate){_maximum=maximumBytes;Initialize();Trim(_maximum);return _total;}
    }

    private ResolvedMediaSource Pin(string path,Entry entry)
    {
        entry.Pins++;entry.LastUse=DateTime.UtcNow;
        try{File.SetLastWriteTimeUtc(path,entry.LastUse);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){}
        return new(path,()=>{lock(_gate){entry.Pins--;Trim(_maximum);}});
    }

    public ResolvedMediaSource Acquire(string hash,bool retain,Func<string,bool> valid,
        Action<string> populate,CancellationToken token=default)
    {
        if(!IsHash(hash))throw new ArgumentException("Invalid RAW preview identity.");
        string destination=Path.Combine(_root,hash[..2],hash+".jpg");
        ResolvedMediaSource? hit=null;
        lock(_gate)
        {
            token.ThrowIfCancellationRequested();Initialize();Trim(_maximum);
            if(retain&&_maximum>0&&_entries.TryGetValue(destination,out var entry))
            {
                if(File.Exists(destination))hit=Pin(destination,entry);
                else Remove(destination,entry);
            }
            Directory.CreateDirectory(_work);
        }
        if(hit is not null)
        {
            try{if(valid(hit.Path))return hit;}
            catch{hit.Dispose();throw;}
            hit.Dispose();
            lock(_gate)if(_entries.TryGetValue(destination,out var invalid))Remove(destination,invalid);
        }
        string temporary=Path.Combine(_work,Guid.NewGuid().ToString("N")+".jpg");
        bool leased=false;
        try
        {
            populate(temporary);token.ThrowIfCancellationRequested();
            long size=new FileInfo(temporary).Length;
            lock(_gate)
            {
                // Never evict a file which is actively decoded. If there is
                // no room, the new preview remains temporary instead.
                if(retain&&size<=_maximum&&_maximum>0&&!_entries.ContainsKey(destination))
                {
                    Trim(_maximum-size);
                    if(_total<=_maximum-size)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        File.Move(temporary,destination,true);
                        var entry=new Entry(size,DateTime.UtcNow);
                        _entries.Add(destination,entry);_total+=size;
                        return Pin(destination,entry);
                    }
                }
            }
            leased=true;
            return new(temporary,()=>DeleteDerived(temporary));
        }
        finally{if(!leased)DeleteDerived(temporary);}
    }
}
