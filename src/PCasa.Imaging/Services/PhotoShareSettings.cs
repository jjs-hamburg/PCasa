using System.Diagnostics;
using System.Text.Json;

namespace PCasa.App.Services;

// Independent executable integrations, with one common image-export profile.
// ArgumentList avoids interpreting file names as shell syntax. A standalone
// {files} argument expands to the selected paths, never to a quoted shell line.
public sealed record PhotoShareProgram(string Name,string ExecutablePath,string Arguments="",bool Enabled=true)
{
    public ProcessStartInfo CreateStartInfo(IReadOnlyList<string> files)
    {
        if(!Enabled||string.IsNullOrWhiteSpace(Name)||!Path.IsPathFullyQualified(ExecutablePath)||!File.Exists(ExecutablePath))
            throw new InvalidOperationException("Ungültiges oder nicht verfügbares Teilen-Programm.");
        if(files.Count==0)throw new ArgumentException("No files selected.",nameof(files));
        var start=new ProcessStartInfo(ExecutablePath){UseShellExecute=false};
        var args=(Arguments??"").Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        if(args.Count(a=>a=="{files}")>1||args.Any(a=>a.Contains("{files}",StringComparison.Ordinal)&&a!="{files}"))
            throw new ArgumentException("{files} muss als einzelner Parameter angegeben werden.");
        bool inserted=false;
        foreach(var arg in args)
        {
            if(arg=="{files}"){foreach(var file in files)start.ArgumentList.Add(file);inserted=true;}
            else start.ArgumentList.Add(arg);
        }
        if(!inserted)foreach(var file in files)start.ArgumentList.Add(file);
        return start;
    }
}

public sealed class PhotoShareSettings
{
    public int MaxEdge{get;set;}=0;
    public bool AsJpeg{get;set;}=true;
    public bool RemoveGps{get;set;}=false;
    public bool RemoveTags{get;set;}=false;
    public bool Clipboard{get;set;}=true;
    public List<PhotoShareProgram> Programs{get;set;}=new();
    public PhotoShareOptions ExportOptions()=>new(MaxEdge,AsJpeg,false){RemoveGps=RemoveGps,RemoveTags=RemoveTags};
    private static string ConfigPath=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PCasa","photo-share.json");

    public static PhotoShareSettings Load(string? path=null)
    {
        path??=ConfigPath;
        if(!File.Exists(path))return new();
        try
        {
            var result=JsonSerializer.Deserialize<PhotoShareSettings>(File.ReadAllText(path))??new();
            result.Programs??=new();
            if(result.MaxEdge is not (0 or 3840 or 1920 or 1280))throw new InvalidDataException("Invalid share size.");
            if(!result.AsJpeg&&result.MaxEdge!=0)throw new InvalidDataException("Resizing requires JPEG.");
            return result;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException)
        {return new();}
    }

    public void Save(string? path=null)
    {
        path??=ConfigPath;
        if(MaxEdge is not (0 or 3840 or 1920 or 1280)||!AsJpeg&&MaxEdge!=0)
            throw new InvalidDataException("Ungültige Bildgröße.");
        foreach(var program in Programs)
        {
            if(string.IsNullOrWhiteSpace(program.Name)||!Path.IsPathFullyQualified(program.ExecutablePath)||!File.Exists(program.ExecutablePath))
                throw new InvalidDataException("Programmdatei nicht gefunden: "+program.ExecutablePath);
            // Validate argument grammar without launching any program.
            _=(program with {Enabled=true}).CreateStartInfo(new[]{"example.jpg"});
        }
        if(Programs.Select(p=>p.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).Count()!=Programs.Count)
            throw new InvalidDataException("Die Namen der Teilen-Programme müssen eindeutig sein.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(temp,JsonSerializer.Serialize(this,new JsonSerializerOptions{WriteIndented=true}));
            File.Move(temp,path,true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
}

public sealed class ExecutablePhotoShareTarget(PhotoShareProgram program):IPhotoShareTarget
{
    public void Share(string directory,IReadOnlyList<string> files)
    {
        var info=program.CreateStartInfo(files);
        info.WorkingDirectory=directory;
        using var process=Process.Start(info)??throw new IOException("Teilen-Programm konnte nicht gestartet werden.");
        // The receiving application owns the process and further user actions.
        // Never block PCasa while the user composes a message.
    }
}
