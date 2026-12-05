using PCasa.App.Services;

internal static class PhotoShareSettingsTests
{
    public static void Run(string root)
    {
        string config=Path.Combine(root,"test-share.json");
        var executable=Path.Combine(root,"test sharing app.exe");
        File.WriteAllText(executable,"not launched");
        var program=new PhotoShareProgram("Test",executable,"--attach\n{files}\n--compose");
        var settings=new PhotoShareSettings{MaxEdge=1280,AsJpeg=true,RemoveGps=true,RemoveTags=false,Clipboard=false,Programs=new(){program}};
        settings.Save(config);
        var loaded=PhotoShareSettings.Load(config);
        if(loaded.MaxEdge!=1280||!loaded.AsJpeg||!loaded.RemoveGps||loaded.RemoveTags||loaded.Clipboard||
            loaded.Programs.Single()!=program)
            throw new Exception("Global share preferences must roundtrip.");
        var files=new[]{Path.Combine(root,"file one.jpg"),Path.Combine(root,"file & two.jpg")};
        var args=program.CreateStartInfo(files);
        if(args.UseShellExecute||args.FileName!=executable||
            !args.ArgumentList.SequenceEqual(new[]{"--attach",files[0],files[1],"--compose"}))
            throw new Exception("Share paths must be separate verbatim arguments.");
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
