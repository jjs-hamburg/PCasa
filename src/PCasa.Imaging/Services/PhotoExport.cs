using NetVips;
using PCasa.App.Services.Ai;

namespace PCasa.App.Services;

// Portable image preparation. Originals are only read, under the same
// per-source lock as other catalog operations. Host sharing/crop controls
// are deliberately outside this assembly.
public static class PhotoExport
{
    public static byte[] ReadJpeg(string path,int maxEdge,bool removeMetadata,CancellationToken token=default,int quality=90)
    {
        if(maxEdge<0)throw new ArgumentOutOfRangeException(nameof(maxEdge));
        if(quality is <1 or >100)throw new ArgumentOutOfRangeException(nameof(quality));
        return ReadDisplayPixels(path,maxEdge,token,image=>Encode(image,removeMetadata,token,quality));
    }

    // Only a JPEG source without alpha uses JPEG. Keep PNG sources PNG,
    // and use lossless PNG for all other decoded formats (including alpha).
    // As with the previous AI export, strip private metadata and orient pixels.
    public static AiImageInput ReadAiInput(string path,CancellationToken token=default)
        => ReadDisplayPixels(path,0,token,image=>
        {
            var extension=Path.GetExtension(path).ToLowerInvariant();
            if((extension is ".jpg" or ".jpeg" or ".jpe" or ".jfif")&&!image.HasAlpha())
                return new AiImageInput(Encode(image,true,token,95),"image/jpeg");
            using var srgb=image.Colourspace(Enums.Interpretation.Srgb);
            using var pixels=srgb.Cast(Enums.BandFormat.Uchar,shift:true);
            pixels.SetProgress(new Progress<int>(_=>{}),token);
            token.ThrowIfCancellationRequested();
            var bytes=pixels.PngsaveBuffer(keep:Enums.ForeignKeep.None);
            token.ThrowIfCancellationRequested();
            return new AiImageInput(bytes,"image/png");
        });

    private static T ReadDisplayPixels<T>(string path,int maxEdge,CancellationToken token,Func<Image,T> encode)
    {
        using var lease=SourceFileLocks.Enter(path,token);
        using var rendered=VipsImageSource.Resolve(path,token);
        if(maxEdge==0){var size=VipsImageSource.ReadDimensions(rendered.Path);maxEdge=Math.Max(size.Width,size.Height);}
        using var image=VipsImageSource.LoadDisplayThumbnail(rendered.Path,path,maxEdge,maxEdge,token);
        return encode(image);
    }

    public static byte[] CropContactPhoto(byte[] source,ContactPhotoCrop crop,CancellationToken token=default)
    {
        NativeImageCachePolicy.EnsureConfigured();
        using var image=Image.NewFromBuffer(source);
        using var selected=image.ExtractArea(crop.X,crop.Y,crop.Width,crop.Height);
        double scale=Math.Min(1,512.0/Math.Max(selected.Width,selected.Height));
        using var resized=scale<1?selected.Resize(scale):selected.Copy();
        return Encode(resized,true,token);
    }

    private static byte[] Encode(Image image,bool strip,CancellationToken token,int quality=90)
    {
        using var srgb=image.Colourspace(Enums.Interpretation.Srgb);
        using var flat=srgb.HasAlpha()?srgb.Flatten(background:new[]{255.0,255.0,255.0}):srgb.Copy();
        using var pixels=flat.Cast(Enums.BandFormat.Uchar,shift:true);
        pixels.SetProgress(new Progress<int>(_=>{}),token);
        token.ThrowIfCancellationRequested();
        var result=pixels.JpegsaveBuffer(q:quality,optimizeCoding:true,keep:strip?Enums.ForeignKeep.None:Enums.ForeignKeep.All);
        token.ThrowIfCancellationRequested();
        return result;
    }
}
