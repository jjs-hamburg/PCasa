using System.Text.Json;

namespace PCasa.App.Services;

// One global image-export profile. Windows owns discovery and invocation
// of share targets. Old JSON program entries are ignored on read and
// disappear on the next settings save.
public sealed class PhotoShareSettings
{
    public bool Enabled{get;set;}=true;
    public int MaxEdge{get;set;}=0;
    public bool AsJpeg{get;set;}=true;
    public int JpegQuality{get;set;}=90;
    public bool RemoveGps{get;set;}=false;
    public bool RemoveTags{get;set;}=false;
    public bool Clipboard{get;set;}=true;
    public PhotoShareOptions ExportOptions()=>new(MaxEdge,AsJpeg,false)
        {JpegQuality=JpegQuality,RemoveGps=RemoveGps,RemoveTags=RemoveTags};
    private static string ConfigPath=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PCasa","photo-share.json");

    private void Validate()
    {
        if(MaxEdge is not (0 or 3840 or 1920 or 1280)||!AsJpeg&&MaxEdge!=0)
            throw new InvalidDataException("Ungültige Bildgröße.");
        if(JpegQuality is <1 or >100)
            throw new InvalidDataException("Ungültige JPEG-Qualität.");
    }

    public static PhotoShareSettings Load(string? path=null)
    {
        path??=ConfigPath;
        if(!File.Exists(path))return new();
        try
        {
            var result=JsonSerializer.Deserialize<PhotoShareSettings>(File.ReadAllText(path))??new();
            result.Validate();
            return result;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException)
        {return new();}
    }

    public void Save(string? path=null)
    {
        path??=ConfigPath;
        Validate();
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
