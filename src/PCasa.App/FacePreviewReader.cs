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
    private readonly PhotoViewerImageRepository _sources;
    private static string CropDirectory=>Path.Combine(PcasaDataPaths.SharedDataRoot,"FacePreviews-v2");
 
    public FacePreviewReader(LocalDatabase database)
    {
        _sources=new PhotoViewerImageRepository(database);
    }

    public BitmapSource? Load(long imageId,double x,double y,double width,double height,CancellationToken token)
    {
        try
        {
            var info=_sources.Get(imageId);
            if(info is not null)
            {
                // Older catalogs may not yet have an original content hash.
                // Such previews are decoded from source but not persisted.
                var fingerprint=info.ContentFingerprint;
                bool cacheable=fingerprint is {Length:32};
                var key=FormattableString.Invariant($"{imageId}:{(cacheable?Convert.ToHexString(fingerprint!):"uncached")}:{x:R}:{y:R}:{width:R}:{height:R}");
                var path=Path.Combine(CropDirectory,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))+".jpg");
                if(cacheable&&File.Exists(path))
                {
                    using var input=File.OpenRead(path);
                    var cached=BitmapDecoder.Create(input,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames[0];
                    cached.Freeze();return cached;
                }
                // Crop first from the original's complete pixel raster.
                // No detector-sized or gallery-sized input is used here.
                var loaded=PhotoViewerImageLoader.LoadVerified(info,32768,token);
                if(!cacheable||fingerprint!.AsSpan().SequenceEqual(loaded.Hash))
                {
                    var crop=CropBitmap(loaded.Bitmap,x,y,width,height);
                    double scale=Math.Min(1,512d/Math.Max(crop.PixelWidth,crop.PixelHeight));
                    BitmapSource preview=scale<1?new TransformedBitmap(crop,new ScaleTransform(scale,scale)):crop;
                    preview.Freeze();
                    token.ThrowIfCancellationRequested();
                    if(!cacheable)
                    {
                        var pixels=new FormatConvertedBitmap(preview,PixelFormats.Bgra32,null,0);
                        int stride=pixels.PixelWidth*4;
                        var buffer=new byte[stride*pixels.PixelHeight];pixels.CopyPixels(buffer,stride,0);
                        var detached=BitmapSource.Create(pixels.PixelWidth,pixels.PixelHeight,96,96,PixelFormats.Bgra32,null,buffer,stride);
                        detached.Freeze();return detached;
                    }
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
                PCasaDiagnostics.WriteMessage("Face.OriginalPreview",$"Original hash differs for image {imageId}; no unverified crop published.");
            }
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex){PCasaDiagnostics.Write("Face.OriginalPreview",ex);}
        // Never upscale a gallery thumbnail into a seemingly valid face
        // preview. Offline images retain any previously verified cached crop.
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
    public void Dispose(){}
}
