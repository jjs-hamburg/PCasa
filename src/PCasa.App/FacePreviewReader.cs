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
// A missing/offline original can still use the existing gallery thumbnail.
internal sealed class FacePreviewReader : IDisposable
{
    private readonly BrowseCacheRepository _cache;
    private readonly PhotoViewerImageRepository _sources;
    private static string CropDirectory=>Path.Combine(PcasaDataPaths.SharedDataRoot,"FacePreviews-v1");
    private readonly PackedThumbnailReader _reader;
    private readonly int[] _tiers;

    public FacePreviewReader(LocalDatabase database)
    {
        _cache=new BrowseCacheRepository(database);
        _sources=new PhotoViewerImageRepository(database);
        _reader=new PackedThumbnailReader(_cache);
        _tiers=new BrowseThumbnailProfileRepository(database).Get().Tiers.OrderByDescending(x=>x).ToArray();
    }

    public BitmapSource? Load(long imageId,double x,double y,double width,double height,CancellationToken token)
    {
        try
        {
            var info=_sources.Get(imageId);
            if(info?.ContentFingerprint is {Length:32} fingerprint)
            {
                var key=FormattableString.Invariant($"{imageId}:{Convert.ToHexString(fingerprint)}:{x:R}:{y:R}:{width:R}:{height:R}");
                var path=Path.Combine(CropDirectory,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))+".jpg");
                if(File.Exists(path))
                {
                    using var input=File.OpenRead(path);
                    var cached=BitmapDecoder.Create(input,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames[0];
                    cached.Freeze();return cached;
                }
                // Decode sufficient source pixels for a useful face preview.
                // Bound memory independently of the size of the original.
                int edge=Math.Clamp((int)Math.Ceiling(384/Math.Max(.0001,Math.Min(width,height))),1600,8192);
                var loaded=PhotoViewerImageLoader.LoadVerified(info,edge,token);
                if(fingerprint.AsSpan().SequenceEqual(loaded.Hash))
                {
                    var crop=CropBitmap(loaded.Bitmap,x,y,width,height);
                    double scale=Math.Min(1,384d/Math.Max(crop.PixelWidth,crop.PixelHeight));
                    BitmapSource preview=scale<1?new TransformedBitmap(crop,new ScaleTransform(scale,scale)):crop;
                    preview.Freeze();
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
                    // Reopen the small JPEG so the WPF crop cannot retain a
                    // reference to an entire high-resolution source bitmap.
                    using var saved=File.OpenRead(path);
                    var frame=BitmapDecoder.Create(saved,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames[0];
                    frame.Freeze();return frame;
                }
            }
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex){PCasaDiagnostics.Write("Face.OriginalPreview",ex);}
        foreach(var tier in _tiers)
        {
            token.ThrowIfCancellationRequested();
            var entry=_cache.GetIndexEntry(tier,imageId);
            if(entry is null)continue;
            var bitmap=_reader.Load(entry,token);
            if(bitmap is null)continue;
            return CropBitmap(bitmap,x,y,width,height);
        }
        return null;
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
    public void Dispose()=>_reader.Dispose();
}
