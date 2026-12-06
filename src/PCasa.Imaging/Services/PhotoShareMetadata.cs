using System.Diagnostics;
using System.Text.Json;

namespace PCasa.App.Services;

// Existing ExifTool executable, only on the prepared temporary copy.
// Separate GPS and catalog/person tag categories. No original file is written.
internal static class PhotoShareMetadata
{
    internal static string[] Selectors(bool gps,bool tags)
    {
        var selectors=new List<string>();
        if(gps)selectors.AddRange(new[]{"-GPS:all","-XMP:GPS*"});
        if(tags)selectors.AddRange(new[]{"-IPTC:Keywords","-XMP-dc:Subject","-XMP-lr:HierarchicalSubject",
            "-XMP-mwg-rs:Region*","-XMP-MP:Region*","-XMP-iptcExt:PersonInImage",
            "-IFD0:XPKeywords","-XMP-microsoft:LastKeywordXMP","-XMP-microsoft:LastKeywordIPTC"});
        return selectors.ToArray();
    }

    // Only the explicit ExifTool minor-warning class is tolerable; an
    // unknown diagnostic, real warning or error is not silently discarded.
    internal static bool OnlyMinorWarnings(string diagnostics)
        =>diagnostics.Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
            .All(line=>line.StartsWith("Warning: [minor]",StringComparison.OrdinalIgnoreCase));

    internal static bool RemovalVerified(string json,string path)
    {
        try
        {
            using var doc=JsonDocument.Parse(json);
            if(doc.RootElement.ValueKind!=JsonValueKind.Array||doc.RootElement.GetArrayLength()!=1)return false;
            var row=doc.RootElement[0];
            if(row.ValueKind!=JsonValueKind.Object||
               !row.TryGetProperty("SourceFile",out var source)||source.ValueKind!=JsonValueKind.String||
               !string.Equals(Path.GetFullPath(source.GetString()!),Path.GetFullPath(path),
                   OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))return false;
            // Request exactly the same selectors used in the write. Any
            // returned metadata value (even an empty string) is a failure.
            return row.EnumerateObject().All(p=>p.Name=="SourceFile");
        }
        catch(JsonException){return false;}
        catch(ArgumentException){return false;}
        catch(NotSupportedException){return false;}
    }

    public static void Remove(string path,bool gps,bool tags,CancellationToken token)
    {
        var selectors=Selectors(gps,tags);
        if(selectors.Length==0)return;
        var executable=Environment.GetEnvironmentVariable("PCASA_EXIFTOOL_PATH");
        if(string.IsNullOrWhiteSpace(executable))executable=OperatingSystem.IsWindows()
            ?Path.Combine(AppContext.BaseDirectory,"exiftool","exiftool.exe"):"exiftool";

        var write=Run(executable,new[]{"-overwrite_original"}.Concat(selectors.Select(s=>s+"=")).Append(path),token);
        LogDiagnostics("write",write.Diagnostics);
        if(!OnlyMinorWarnings(write.Diagnostics))
            throw Failed(write.Diagnostics);
        // Some minor MakerNotes errors prevent the write unless -m is
        // supplied. Retry only on the temporary copy and only for an
        // explicitly minor warning. Never use -m for the independent read.
        if(write.Code!=0&&!string.IsNullOrWhiteSpace(write.Diagnostics))
        {
            write=Run(executable,new[]{"-m","-overwrite_original"}.Concat(selectors.Select(s=>s+"=")).Append(path),token);
            LogDiagnostics("retry",write.Diagnostics);
        }
        if(write.Code!=0||!OnlyMinorWarnings(write.Diagnostics))
            throw Failed(write.Diagnostics);

        // A successful exit or "files updated" is NOT evidence that GPS or
        // tags are absent. Read the actual output file with independent
        // selectors; reject malformed output, any serious diagnostic or
        // any remaining requested field. Missing metadata is a normal case.
        var read=Run(executable,new[]{"-json","-G1","-a","-s"}.Concat(selectors).Append(path),token);
        LogDiagnostics("verify",read.Diagnostics);
        if(read.Code!=0||!OnlyMinorWarnings(read.Diagnostics)||!RemovalVerified(read.Output,path))
            throw Failed(read.Diagnostics);
    }

    private static IOException Failed(string diagnostics)
        =>new("Metadaten der Freigabekopie konnten nicht sicher entfernt werden: "+diagnostics);

    private static void LogDiagnostics(string stage,string diagnostics)
    {
        if(!string.IsNullOrWhiteSpace(diagnostics))
            PCasaDiagnostics.WriteMessage("Share.Metadata",$"{stage}: {diagnostics}");
    }

    private static (int Code,string Diagnostics,string Output) Run(
        string executable,IEnumerable<string> arguments,CancellationToken token)
    {
        var args=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardError=true,RedirectStandardOutput=true};
        foreach(var arg in arguments)args.ArgumentList.Add(arg);
        token.ThrowIfCancellationRequested();
        var process=ExifToolProcessRegistry.Start(args);
        var error=process.StandardError.ReadToEndAsync();
        var output=process.StandardOutput.ReadToEndAsync();
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            return(process.ExitCode,error.GetAwaiter().GetResult(),output.GetAwaiter().GetResult());
        }
        finally{ExifToolProcessRegistry.Retire(process);}
    }
}
