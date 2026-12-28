using System.Security.Cryptography;
using PCasa.App.Data;

namespace PCasa.App.Services;

// Existing-photo analysis uses the same bounded upright RGB input as
// import. No thumbnail is written by this adapter.
public sealed class VipsFaceInference(IntelFacePipeline pipeline,
    IFolderImportMedia media) : IFaceInference
{
    public FaceInferenceResult Analyze(FaceCatalogRepository.AnalysisTicket source,
        CancellationToken token)
    {
        FaceInferenceResult? result=null;
        AnalyzeAndPublish(source,value=>{result=value;return true;},token);
        return result??throw new IOException("Face source changed before analysis.");
    }

    public bool AnalyzeAndPublish(FaceCatalogRepository.AnalysisTicket source,
        Func<FaceInferenceResult,bool> publish,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path=source.LocalPath;
        // Also supports direct callers; Monitor leases are reentrant.
        using var guard=SourceFileLocks.Enter(path,token);
        using var original=SourceStep(()=>new FileStream(path,FileMode.Open,FileAccess.Read,
            FileShare.Read,128*1024,FileOptions.SequentialScan));
        if(!SourceStep(()=>Matches(source,original)))return false;
        var raw=VipsImageSource.IsRawPath(path);
        var psd=VipsImageSource.IsPsdPath(path);
        // For ordinary still images, hash and snapshot in a single read.
        // RAW and PSD keep the established source resolver/cache identity;
        // staging those would create redundant preview cache entries.
        using var snapshot=!raw&&!psd
            ? SourceStep(()=>ScanSourceSnapshot.Create(original,path,source.FileSize,token)) : null;
        if(source.SourceSha256 is not null&&!source.HasMetadataWriteReceipt)
        {
            var fingerprint=snapshot?.Fingerprint??
                SourceStep(()=>SHA256.HashDataAsync(original,token).GetAwaiter().GetResult());
            if(!string.Equals(source.SourceSha256,Convert.ToHexString(fingerprint),
                StringComparison.OrdinalIgnoreCase))return false;
        }
        var mediaPath=snapshot?.Path??path;
        using var rendered=SourceStep(()=>media.ResolveSource(mediaPath,token));
        using var resident=SourceStep(()=>VipsFacePixels.Load(rendered.Path,mediaPath,token));
        var rgb=SourceStep(()=>resident.WriteToMemory<byte>());
        var result=pipeline.Analyze(rgb,
            resident.Width,resident.Height,token,detailed:source.ManualRequestedUtc is not null);
        token.ThrowIfCancellationRequested();
        return SourceStep(()=>Matches(source,original))&&publish(result);
    }

    // Validate the same upright RGB representation as face analysis.
    // 1600 was the historical edge before Alpha.121; do not make those
    // stored observations unusable just because the current detector is 3200.
    public static bool MatchesPixelFingerprint(string renderedPath,string originalPath,byte[] expected,CancellationToken token)
    {
        if(expected.Length!=32)return false;
        foreach(var edge in new[]{VipsFacePixels.MaxEdge,1600})
        {
            token.ThrowIfCancellationRequested();
            using var resident=VipsFacePixels.Load(renderedPath,originalPath,token,edge);
            var fingerprint=IntelFacePipeline.PixelFingerprint(resident.WriteToMemory<byte>(),resident.Width,resident.Height);
            if(expected.AsSpan().SequenceEqual(fingerprint))return true;
            if(Math.Max(resident.Width,resident.Height)<1600)break;
        }
        return false;
    }

    public static byte[] CurrentPixelFingerprint(string path,CancellationToken token)
    {
        using var resident=VipsFacePixels.Load(path,path,token);
        return IntelFacePipeline.PixelFingerprint(resident.WriteToMemory<byte>(),resident.Width,resident.Height);
    }

    private static T SourceStep<T>(Func<T> operation)
    {
        try{return operation();}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or
            NetVips.VipsException or InvalidDataException or NotSupportedException or FormatException or
            System.Runtime.InteropServices.COMException)
        {throw new FaceSourceException(ex.Message,ex);}
    }

    private static bool Matches(FaceCatalogRepository.AnalysisTicket source,FileStream original)
    {
        var file=new FileInfo(source.LocalPath);
        return file.Exists&&original.Length==source.FileSize&&file.Length==source.FileSize&&
            file.LastWriteTimeUtc.Ticks==source.ModifiedUtcTicks;
    }
}
