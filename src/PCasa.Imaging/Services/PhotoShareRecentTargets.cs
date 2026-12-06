using System.Text.Json;

namespace PCasa.App.Services;

// Display names reported by Windows TargetApplicationChosen. They are
// observations, NOT executable identities, routes, or successful sends.
// Keep separate from export settings so an options save cannot erase them.
public static class PhotoShareRecentTargets
{
    private const int Limit=8;
    private static readonly object Gate=new();
    private static string ConfigPath=>Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PCasa","photo-share-recent.json");

    public static string[] Load(string? path=null)
    {
        path??=ConfigPath;
        lock(Gate)
        {
            try
            {
                return Clean(JsonSerializer.Deserialize<string[]>(File.ReadAllText(path))??[]);
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException)
            {return [];}
        }
    }

    private static string[] Clean(IEnumerable<string> names)
        =>names.Where(n=>!string.IsNullOrWhiteSpace(n)).Select(n=>n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(Limit).ToArray();

    public static void Record(string name,string? path=null)
    {
        if(string.IsNullOrWhiteSpace(name))return;
        path??=ConfigPath;
        lock(Gate)
        {
            var recent=Clean(new[]{name}.Concat(Load(path)));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                File.WriteAllText(temp,JsonSerializer.Serialize(recent));
                File.Move(temp,path,true);
            }
            finally{if(File.Exists(temp))File.Delete(temp);}
        }
    }
}
