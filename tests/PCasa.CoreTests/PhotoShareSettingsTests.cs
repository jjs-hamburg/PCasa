using PCasa.App.Services;

internal static class PhotoShareSettingsTests
{
    public static void Run(string root)
    {
        string config=Path.Combine(root,"test-share.json");
        // Upgrade keeps global settings but ignores obsolete executable
        // paths and parameter strings, including unavailable applications.
        File.WriteAllText(config,"""
            {"MaxEdge":1280,"AsJpeg":true,"RemoveGps":true,"RemoveTags":false,"Clipboard":false,
             "Programs":[{"Name":"Old target","ExecutablePath":"missing.exe","Arguments":"--attach"}]}
            """);
        var settings=PhotoShareSettings.Load(config);
        if(!settings.Enabled||settings.MaxEdge!=1280||!settings.AsJpeg||!settings.RemoveGps||settings.RemoveTags||settings.Clipboard||settings.JpegQuality!=90)
            throw new Exception("Legacy global share settings must survive upgrade.");
        settings.JpegQuality=81;settings.Enabled=false;settings.Save(config);
        var loaded=PhotoShareSettings.Load(config);
        if(loaded.Enabled||loaded.MaxEdge!=1280||!loaded.AsJpeg||!loaded.RemoveGps||loaded.RemoveTags||loaded.Clipboard||
            loaded.JpegQuality!=81||loaded.ExportOptions().JpegQuality!=81||
            File.ReadAllText(config).Contains("Programs",StringComparison.Ordinal))
            throw new Exception("Share export settings must roundtrip without executable targets.");
        loaded.Enabled=true;loaded.Save(config);
        if(!PhotoShareSettings.Load(config).Enabled||PhotoShareSettings.Load(config).JpegQuality!=81)
            throw new Exception("Re-enabling sharing must retain global export preferences.");
        var first=Path.Combine(root,"original.jpg");File.WriteAllBytes(first,new byte[]{1,2,3,4});
        var result=PhotoSharePreparation.Prepare(new[]{first},new PhotoShareOptions(0,false,false));
        try
        {
            if(result.Files.Length!=1||result.Files[0]==first||
                !File.ReadAllBytes(result.Files[0]).SequenceEqual(File.ReadAllBytes(first)))
                throw new Exception("Sharing must prepare an independent copy without changing the source.");
        }
        finally{Directory.Delete(result.Directory,true);}
    }
}
