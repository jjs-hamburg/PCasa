using System.IO;
using NetVips;

namespace PCasa.App.Services;

// A bounded full-width row band with the exact editor kernel. Whole-image
// statistics are accumulated before applying any automatic corrections.
// Spatial filters use overlapping rows; only their uncontaminated centre
// is written. The temporary raster is never an intermediate JPEG.
internal static class LargeToneEdit
{
    internal static Image Render(Image source, PhotoEditStep step, string raster, CancellationToken token)
    {
        if (step.Kind is not ("auto-fix" or "auto-contrast" or "auto-color" or "brightness"
            or "highlights" or "shadows" or "contrast" or "temperature" or "tint" or "saturation"
            or "sharpen" or "auto-sharpen" or "denoise-luma" or "denoise-chroma"))
            throw new InvalidDataException("Unbekannte Bildbearbeitung: " + step.Kind);
        if (!double.IsFinite(step.Amount) || Math.Abs(step.Amount) > 3)
            throw new InvalidDataException("Ungültige Helligkeitskorrektur.");
        if (!PhotoEditMasks.Modes.Contains(step.Mask,StringComparer.Ordinal))
            throw new InvalidDataException("Unknown edit mask: "+step.Mask);

        using var color = source.Colourspace(Enums.Interpretation.Srgb);
        using var rgb = color.Cast(Enums.BandFormat.Uchar);
        if (rgb.Bands != 3) throw new InvalidDataException("Unerwartetes JPEG-Pixelformat.");
        int width=rgb.Width,height=rgb.Height;
        int rows=Math.Max(1,Math.Min(256, (8*1024*1024)/checked(width*4)));
        byte[] Read(int y,int count)
        {
            token.ThrowIfCancellationRequested();
            using var strip=rgb.Crop(0,y,width,count);
            var input=strip.WriteToMemory<byte>();
            var result=new byte[checked(width*count*4)];
            for(int i=0,j=0;i<input.Length;i+=3,j+=4)
            {
                result[j]=input[i+2];result[j+1]=input[i+1];result[j+2]=input[i];result[j+3]=255;
            }
            return result;
        }
        var global=PhotoEditMasks.IsGlobal(step.Mask)
            ? PhotoEditMasks.BuildGlobal(width,height,step.Mask,y=>Read(y,1),step.MaskStrokes,token)
            : null;
        byte[,]? balance=null;
        byte[]? contrast=null;
        if(step.Kind is "auto-color" or "auto-fix")
        {
            var stats=new PhotoEditSession.ToneStatistics();
            for(int y=0;y<height;y+=rows)stats.Add(Read(y,Math.Min(rows,height-y)));
            balance=stats.WhiteBalance();
        }
        if(step.Kind is "auto-contrast" or "auto-fix")
        {
            var stats=new PhotoEditSession.ToneStatistics();
            for(int y=0;y<height;y+=rows)
            {
                var pixels=Read(y,Math.Min(rows,height-y));
                if(balance is not null)PhotoEditSession.ApplyWhiteBalance(pixels,balance);
                stats.Add(pixels);
            }
            contrast=stats.Luminance();
        }
        int halo=step.Kind switch {"sharpen" or "auto-sharpen"=>6,"denoise-luma" or "denoise-chroma"=>2,_=>0};
        using(var output=new FileStream(raster,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            for(int y=0;y<height;y+=rows)
            {
                int count=Math.Min(rows,height-y),top=Math.Max(0,y-halo),bottom=Math.Min(height,y+count+halo);
                var pixels=Read(top,bottom-top);
                PhotoEditSession.RenderTonePixels(pixels,width,bottom-top,step.Kind,step.Amount,
                    token,step.Radius,step.Detail,step.Mask,step.MaskStrokes,balance,contrast,
                    global?.Band(pixels,top,bottom-top,token));
                var result=new byte[checked(width*count*3)];
                int offset=checked((y-top)*width*4);
                for(int j=0,i=offset;j<result.Length;j+=3,i+=4)
                {
                    result[j]=pixels[i+2];result[j+1]=pixels[i+1];result[j+2]=pixels[i];
                }
                output.Write(result);
            }
        }
        return Image.Rawload(raster,width,height,3,interpretation:Enums.Interpretation.Srgb,access:Enums.Access.Random);
    }
}
