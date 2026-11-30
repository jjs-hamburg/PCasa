using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PCasa.App.Services;

// Personal file selection. The GEDCOM itself is never written or copied.
internal sealed record GedcomSettings(string FilePath)
{
    private static string ConfigPath=>Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PCasa","gedcom.json");

    public string SourceKey=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        Path.GetFullPath(FilePath).ToUpperInvariant())));

    public static GedcomSettings? Load()
    {
        if(!File.Exists(ConfigPath))return null;
        var settings=JsonSerializer.Deserialize<GedcomSettings>(File.ReadAllText(ConfigPath))
            ??throw new InvalidDataException("Invalid GEDCOM settings.");
        if(!Path.IsPathFullyQualified(settings.FilePath))throw new InvalidDataException("Invalid GEDCOM path.");
        return settings;
    }

    public void Save()
    {
        if(!Path.IsPathFullyQualified(FilePath))throw new ArgumentException("GEDCOM path must be absolute.");
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        var temporary=ConfigPath+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(temporary,JsonSerializer.Serialize(new{FilePath}));
            File.Move(temporary,ConfigPath,true);
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }

    public static void Remove()=>File.Delete(ConfigPath);
}
