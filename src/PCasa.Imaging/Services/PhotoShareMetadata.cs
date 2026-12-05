using System.Diagnostics;

namespace PCasa.App.Services;

// Existing ExifTool executable, only on the prepared temporary copy.
// Separate GPS and catalog/person tag categories. No original file is written.
internal static class PhotoShareMetadata
{
    public static void Remove(string path,bool gps,bool tags,CancellationToken token)
    {
        if(!gps&&!tags)return;
        var executable=Environment.GetEnvironmentVariable("PCASA_EXIFTOOL_PATH");
        if(string.IsNullOrWhiteSpace(executable))executable=OperatingSystem.IsWindows()
            ?Path.Combine(AppContext.BaseDirectory,"exiftool","exiftool.exe"):"exiftool";
        var args=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardError=true,RedirectStandardOutput=true};
        args.ArgumentList.Add("-overwrite_original");
        if(gps)
        {
            foreach(var arg in new[]{"-GPS:all=","-XMP:GPS*="})args.ArgumentList.Add(arg);
        }
        if(tags)
        {
            foreach(var arg in new[]{"-IPTC:Keywords=","-XMP-dc:Subject=","-XMP-lr:HierarchicalSubject=",
                "-XMP-mwg-rs:Region*=","-XMP-MP:Region*=","-XMP-iptcExt:PersonInImage=",
                "-IFD0:XPKeywords=","-XMP-microsoft:LastKeywordXMP=","-XMP-microsoft:LastKeywordIPTC="})
                args.ArgumentList.Add(arg);
        }
        args.ArgumentList.Add(path);
        token.ThrowIfCancellationRequested();
        var process=ExifToolProcessRegistry.Start(args);
        var error=process.StandardError.ReadToEndAsync();
        var output=process.StandardOutput.ReadToEndAsync();
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            var diagnostics=error.GetAwaiter().GetResult();
            var result=output.GetAwaiter().GetResult();
            if(process.ExitCode!=0||diagnostics.Contains("Error",StringComparison.OrdinalIgnoreCase)||
                diagnostics.Contains("Warning",StringComparison.OrdinalIgnoreCase)||
                !result.Contains("image files",StringComparison.OrdinalIgnoreCase))
                throw new IOException("Metadaten der Freigabekopie konnten nicht sicher entfernt werden: "+diagnostics);
        }
        finally{ExifToolProcessRegistry.Retire(process);}
    }
}
