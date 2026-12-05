using System.Windows;
using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

// High-resolution face crops are generated on first use and cached locally.
// No gallery-thumbnail fallback; offline originals use verified cached crops.
internal sealed class FacePreviewReader : IDisposable
{
    private readonly PhotoViewerImageRepository _sources;
    private readonly LocalDatabase _database;
    private static string CropDirectory=>Path.Combine(PcasaDataPaths.SharedDataRoot,"FacePreviews-v2");
 
    public FacePreviewReader(LocalDatabase database)
    {
        _database=database;
        _sources=new PhotoViewerImageRepository(database);
    }

    private static string? CachePath(PhotoViewerImageInfo info,double x,double y,double width,double height)
    {
        if(info.ContentFingerprint is not {Length:32} fingerprint)return null;
        var key=FormattableString.Invariant($"{info.Id}:{Convert.ToHexString(fingerprint)}:{x:R}:{y:R}:{width:R}:{height:R}");
        return Path.Combine(CropDirectory,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))+".jpg");
    }

    private static BitmapSource? ReadCache(string? path)
    {
        if(path is null||!File.Exists(path))return null;
        try
        {
            using var input=File.OpenRead(path);
            var cached=BitmapDecoder.Create(input,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames[0];
            cached.Freeze();return cached;
        }
        catch(Exception ex){PCasaDiagnostics.Write("Face.ReadPreview",ex);return null;}
    }

    // Register reads only the local database and local small JPEG files.
    public BitmapSource? LoadCached(long imageId,double x,double y,double width,double height,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var info=_sources.Get(imageId);
        return info is null?null:ReadCache(CachePath(info,x,y,width,height));
    }

    private static BitmapSource MakeCrop(BitmapSource bitmap,double x,double y,double width,double height)
    {
        var crop=CropBitmap(bitmap,x,y,width,height);
        double scale=Math.Min(1,512d/Math.Max(crop.PixelWidth,crop.PixelHeight));
        BitmapSource preview=scale<1?new TransformedBitmap(crop,new ScaleTransform(scale,scale)):crop;
        var pixels=new FormatConvertedBitmap(preview,PixelFormats.Bgra32,null,0);
        int stride=pixels.PixelWidth*4;
        var buffer=new byte[stride*pixels.PixelHeight];pixels.CopyPixels(buffer,stride,0);
        var detached=BitmapSource.Create(pixels.PixelWidth,pixels.PixelHeight,96,96,PixelFormats.Bgra32,null,buffer,stride);
        detached.Freeze();return detached;
    }

    private static void SaveCache(string path,BitmapSource preview,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(CropDirectory);
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            var encoder=new JpegBitmapEncoder{QualityLevel=92};
            encoder.Frames.Add(BitmapFrame.Create(preview));
            using(var output=File.Create(temp))encoder.Save(output);
            File.Move(temp,path,true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }

    // One source read and one full-resolution decode for ALL missing
    // observations on this image. Cached crops are durable receipts.
    public bool PrepareImage(long imageId,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var info=_sources.Get(imageId);
        if(info?.ContentFingerprint is not {Length:32} fingerprint)return false;
        var missing=new FacePersonOperations(_database).ImageFaces(imageId)
            .Where(f=>f.State!=FaceAssignmentState.Ignored)
            .Select(f=>(Face:f,Path:CachePath(info,f.X,f.Y,f.Width,f.Height)!))
            .Where(f=>ReadCache(f.Path) is null).ToArray();
        if(missing.Length==0)return false;
        using var lease=SourceFileLocks.Enter(info.LocalPath,token);
        var loaded=PhotoViewerImageLoader.LoadVerified(info,32768,token);
        if(!fingerprint.AsSpan().SequenceEqual(loaded.Hash))return false;
        foreach(var (f,path) in missing)
        {
            token.ThrowIfCancellationRequested();
            SaveCache(path,MakeCrop(loaded.Bitmap,f.X,f.Y,f.Width,f.Height),token);
        }
        return true;
    }

    // Explicit modal photo tools may also need a crop immediately.
    public BitmapSource? Load(long imageId,double x,double y,double width,double height,CancellationToken token)
    {
        try
        {
            var info=_sources.Get(imageId);
            if(info is null)return null;
            var path=CachePath(info,x,y,width,height);
            var cached=ReadCache(path);
            if(cached is not null)return cached;
            PrepareImage(imageId,token);
            cached=ReadCache(path);
            if(cached is not null)return cached;
            // Tag-only portrait choices need a full photo, not a face.
            // A missing catalog hash cannot serve as a persistent receipt.
            if(path is not null&&!(x==0&&y==0&&width==1&&height==1))return null;
            var loaded=PhotoViewerImageLoader.LoadVerified(info,32768,token);
            if(info.ContentFingerprint is {Length:32} fingerprint&&!fingerprint.AsSpan().SequenceEqual(loaded.Hash))return null;
            var preview=MakeCrop(loaded.Bitmap,x,y,width,height);
            if(path is not null)SaveCache(path,preview,token);
            return preview;
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex){PCasaDiagnostics.Write("Face.OriginalPreview",ex);return null;}
    }

    private static CroppedBitmap CropBitmap(BitmapSource bitmap,double x,double y,double width,double height)
    {
        int left=Math.Clamp((int)(x*bitmap.PixelWidth),0,bitmap.PixelWidth-1);
        int top=Math.Clamp((int)(y*bitmap.PixelHeight),0,bitmap.PixelHeight-1);
        int w=Math.Clamp((int)Math.Ceiling(width*bitmap.PixelWidth),1,bitmap.PixelWidth-left);
        int h=Math.Clamp((int)Math.Ceiling(height*bitmap.PixelHeight),1,bitmap.PixelHeight-top);
        var cropped=new CroppedBitmap(bitmap,new Int32Rect(left,top,w,h));
        cropped.Freeze();return cropped;
    }
    public void Dispose(){}
}
