using System.IO;
using NetVips;

namespace PCasa.App.Services;

// A demand-driven native renderer for geometry exceeding WPF's contiguous
// 32-bit BGRA buffer capacity. It shares the editor's exact crop/straighten
// rectangle and records the same ImageGeometry; only pixel storage differs.
internal static class LargeGeometryEdit
{
    internal static bool RequiresNative(int width,int height)=>
        (long)width*height*4>int.MaxValue;

    internal static (int Width,int Height) VerifyOutput(string path,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var image=Image.NewFromFile(path,access:Enums.Access.Sequential,failOn:Enums.FailOn.Error);
        // Force complete streaming decode, not merely a header check. The
        // original must remain untouched if the staged JPEG is truncated.
        _=image.Avg();
        token.ThrowIfCancellationRequested();
        return (image.Width,image.Height);
    }

    internal static bool TryRender(string source,string staged,IReadOnlyList<PhotoEditStep> steps,
        CancellationToken token,out ImageGeometry? geometry)
    {
        geometry=null;
        if(Path.GetExtension(source).ToLowerInvariant() is not (".jpg" or ".jpeg"))return false;
        NativeImageCachePolicy.EnsureConfigured();
        // Header only: no WPF full-size BitmapImage or contiguous pixel array.
        using(var header=Image.NewFromFile(source,access:Enums.Access.Sequential))
            if(!RequiresNative(header.Width,header.Height))return false;
        if(steps.Any(step=>step.Kind is not ("crop" or "rotate")))
            throw new InvalidDataException("Das Bild überschreitet die Speichergrenze der internen Tonwertbearbeitung. Zuschneiden und Begradigen sind in voller Auflösung möglich.");
        token.ThrowIfCancellationRequested();
        using var original=Image.NewFromFile(source,access:steps.All(s=>s.Kind=="crop")?Enums.Access.Sequential:Enums.Access.Random);
        using var oriented=original.Autorot();
        geometry=new ImageGeometry(oriented.Width,oriented.Height);
        // Keep the entire lazy operation graph alive until the output is
        // evaluated, then release all file handles before metadata/publication.
        var images=new List<Image>();
        Image current=oriented;
        void Next(Image image){images.Add(image);current=image;}
        try
        {
            foreach(var step in steps)
            {
                token.ThrowIfCancellationRequested();
                if(step.Kind=="crop")
                {
                    var (x,y,w,h)=PhotoEditSession.EditCropRectangle(step,current.Width,current.Height);
                    geometry.Crop(x,y,w,h);
                    Next(current.Crop(x,y,w,h));
                }
                else
                {
                    var (quarters,fine)=PhotoEditSession.EditRotation(step);
                    var turns=(quarters%4+4)%4;
                    if(turns!=0)
                    {
                        geometry.RotateQuarter(quarters);
                        Next(current.Rot(turns switch {1=>Enums.Angle.D90,2=>Enums.Angle.D180,_=>Enums.Angle.D270}));
                    }
                    if(Math.Abs(fine)>.00001)
                    {
                        var (w,h,sin,cos)=PhotoEditSession.StraightenRectangle(current.Width,current.Height,fine);
                        double cx=(current.Width-1)/2d,cy=(current.Height-1)/2d;
                        geometry.Straighten(w,h,sin,cos);
                        // Same centre-to-centre forward mapping as WPF's
                        // inverse bilinear sampling, with explicit output area.
                        Next(current.Affine(new[]{cos,-sin,sin,cos},oarea:new[]{0,0,w,h},
                            idx:-cx,idy:-cy,odx:(w-1)/2d,ody:(h-1)/2d));
                    }
                }
                PhotoEditSession.VerifyEditDimensions(current.Width,current.Height);
            }
            token.ThrowIfCancellationRequested();
            current.Jpegsave(staged,q:95,keep:Enums.ForeignKeep.Icc);
            token.ThrowIfCancellationRequested();
            return true;
        }
        finally
        {
            for(int i=images.Count-1;i>=0;i--)images[i].Dispose();
        }
    }
}
