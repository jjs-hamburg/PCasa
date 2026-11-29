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
        using var original=new FileStream(path,FileMode.Open,FileAccess.Read,
            FileShare.Read,128*1024,FileOptions.SequentialScan);
        if(!Matches(source,original))return false;
        var raw=VipsImageSource.IsRawPath(path);
        var psd=VipsImageSource.IsPsdPath(path);
        // For ordinary still images, hash and snapshot in a single read.
        // RAW and PSD keep the established source resolver/cache identity;
        // staging those would create redundant preview cache entries.
        using var snapshot=!raw&&!psd
            ? ScanSourceSnapshot.Create(original,path,source.FileSize,token) : null;
        if(source.SourceSha256 is not null&&!source.HasMetadataWriteReceipt)
        {
            var fingerprint=snapshot?.Fingerprint??
                SHA256.HashDataAsync(original,token).GetAwaiter().GetResult();
            if(!string.Equals(source.SourceSha256,Convert.ToHexString(fingerprint),
                StringComparison.OrdinalIgnoreCase))return false;
        }
        var mediaPath=snapshot?.Path??path;
        var rendered=media.ResolveSource(mediaPath,token);
        using var resident=VipsFacePixels.Load(rendered,mediaPath,token);
        var result=pipeline.Analyze(resident.WriteToMemory<byte>(),
            resident.Width,resident.Height,token);
        token.ThrowIfCancellationRequested();
        return Matches(source,original)&&publish(result);
    }

    private static bool Matches(FaceCatalogRepository.AnalysisTicket source,FileStream original)
    {
        var file=new FileInfo(source.LocalPath);
        return file.Exists&&original.Length==source.FileSize&&file.Length==source.FileSize&&
            file.LastWriteTimeUtc.Ticks==source.ModifiedUtcTicks;
    }
}
