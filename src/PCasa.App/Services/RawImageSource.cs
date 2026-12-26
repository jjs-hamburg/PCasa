using NetVips;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PCasa.App.Services;

// Windows composition root for the existing viewer and import callers.
// The shared decoder has no WPF dependency.
public static class RawImageSource
{
    static RawImageSource()
    {
        VipsImageSource.HostDimensions=ReadWicDimensions;
        VipsImageSource.HostThumbnail=LoadWicThumbnail;
    }
    public static void Configure() { }

    private static (int Width,int Height) ReadWicDimensions(string path)
    {
        using var input=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        var frame=BitmapDecoder.Create(input,BitmapCreateOptions.DelayCreation,BitmapCacheOption.None).Frames[0];
        return (frame.PixelWidth,frame.PixelHeight);
    }

    private static Image LoadWicThumbnail(string path,int width,int height,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        var frame=BitmapDecoder.Create(input,BitmapCreateOptions.DelayCreation,BitmapCacheOption.None).Frames[0];
        int w=frame.PixelWidth,h=frame.PixelHeight;
        if(w<=0||h<=0)throw new FileFormatException("Invalid WIC dimensions.");
        double scale=Math.Min(1.0,Math.Min(width/(double)w,height/(double)h));
        input.Position=0;
        var bitmap=new BitmapImage();
        bitmap.BeginInit();bitmap.CacheOption=BitmapCacheOption.OnLoad;
        if(scale<1)
        {
            if(w>=h)bitmap.DecodePixelWidth=Math.Max(1,(int)Math.Round(w*scale));
            else bitmap.DecodePixelHeight=Math.Max(1,(int)Math.Round(h*scale));
        }
        bitmap.StreamSource=input;bitmap.EndInit();bitmap.Freeze();
        var oriented=ExifOrientation.Apply(bitmap,input);
        bool png=PngTransparency.IsPng(path);
        int bands=png?4:3;
        var rgb=new FormatConvertedBitmap(oriented,png?PixelFormats.Bgra32:PixelFormats.Rgb24,null,0);
        rgb.Freeze();
        int stride=checked(rgb.PixelWidth*bands);
        var bytes=new byte[checked(stride*rgb.PixelHeight)];
        rgb.CopyPixels(bytes,stride,0);
        if(png)for(int i=0;i<bytes.Length;i+=4)(bytes[i],bytes[i+2])=(bytes[i+2],bytes[i]);
        token.ThrowIfCancellationRequested();
        using var pixels=Image.NewFromMemory(bytes,rgb.PixelWidth,rgb.PixelHeight,bands,Enums.BandFormat.Uchar);
        using var srgb=pixels.Copy(interpretation:Enums.Interpretation.Srgb);
        return srgb.CopyMemory();
    }
    public static bool IsRawPath(string path) => VipsImageSource.IsRawPath(path);
    public static bool IsPsdPath(string path) => VipsImageSource.IsPsdPath(path);

    public static ResolvedMediaSource Resolve(string path, CancellationToken cancellationToken = default)
        => IsPsdPath(path) ? new ResolvedMediaSource(PsdCompositePreview.Resolve(path, cancellationToken))
            : VipsImageSource.Resolve(path, cancellationToken);

    public static Image LoadDisplayThumbnail(string renderedPath, string originalPath,
        int width, int height, CancellationToken token = default)
        => VipsImageSource.LoadDisplayThumbnail(renderedPath, originalPath, width, height, token);

    public static Image LoadViewerThumbnail(string originalPath, int width, int height,
        CancellationToken token = default)
    {
        if(IsRawPath(originalPath))return VipsImageSource.LoadViewerThumbnail(originalPath,width,height,token);
        using var rendered=Resolve(originalPath,token);
        return LoadDisplayThumbnail(rendered.Path,originalPath,width,height,token);
    }

    public static int GetRawOrientation(string path, CancellationToken token = default)
        => VipsImageSource.GetRawOrientation(path, token);

    public static Image ApplyOrientation(Image pixels, int orientation)
        => VipsImageSource.ApplyOrientation(pixels, orientation);
}
