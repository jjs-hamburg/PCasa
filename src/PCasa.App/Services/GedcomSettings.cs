using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PCasa.App.Services;

// Personal source configuration. Original GEDCOM exports are never written.
// A private last-good snapshot is maintained separately from the source directory.
internal sealed record GedcomSettings(string FilePath)
{
    public static string StandardFolder=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PCasa","GEDCOM");
    private static string ConfigPath=>Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PCasa","gedcom.json");

    // FilePath is the original anchor, not the current export. Retain the
    // legacy key verbatim so existing catalog links need no destructive rewrite.
    public bool Enabled {get;init;}=true;
    public string? DirectoryPath {get;init;}
    public string? TreeId {get;init;}
    // Older builds never recorded an explicit source choice. Only those
    // configurations may default to recovery of an orphaned linked tree.
    public bool TreeSelectionConfirmed {get;init;}
    public string FolderPath=>DirectoryPath??Path.GetDirectoryName(Path.GetFullPath(FilePath))!;
    public string SourceKey=>TreeId??Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        Path.GetFullPath(FilePath).ToUpperInvariant())));
    public static GedcomSettings ForFolder(string folder,string anchor,GedcomSettings? previous)
    {
        folder=Path.GetFullPath(folder);
        return new GedcomSettings(anchor)
        {
            DirectoryPath=folder,TreeId=previous?.SourceKey??Guid.NewGuid().ToString("N"),
            Enabled=previous?.Enabled??true,TreeSelectionConfirmed=previous?.TreeSelectionConfirmed??false
        };
    }

    public static GedcomSettings? Load()
    {
        var settings=LoadConfigured();
        return settings?.Enabled==true?settings:null;
    }
    public static GedcomSettings? LoadConfigured(string? path=null)
    {
        bool standard=path is null;
        path??=ConfigPath;
        if(!File.Exists(path))return null;
        var settings=JsonSerializer.Deserialize<GedcomSettings>(File.ReadAllText(path))
            ??throw new InvalidDataException("Invalid GEDCOM settings.");
        if(!Path.IsPathFullyQualified(settings.FilePath)||!Path.IsPathFullyQualified(settings.FolderPath)||
            (settings.TreeId is not null&&(!settings.TreeId.All(Uri.IsHexDigit)||settings.TreeId.Length is not (32 or 64))))
            throw new InvalidDataException("Invalid GEDCOM path or identity.");
        return standard?settings with {DirectoryPath=StandardFolder,TreeId=settings.SourceKey}:settings;
    }

    public void Save()=>(this with {DirectoryPath=StandardFolder,TreeId=SourceKey}).SaveTo(ConfigPath);
    public void SaveTo(string path)
    {
        if(!Path.IsPathFullyQualified(FilePath))throw new ArgumentException("GEDCOM path must be absolute.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(temporary,JsonSerializer.Serialize(new{FilePath,DirectoryPath=FolderPath,TreeId=SourceKey,Enabled,TreeSelectionConfirmed}));
            File.Move(temporary,path,true);
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }

    public static void Remove()=>File.Delete(ConfigPath);
}
