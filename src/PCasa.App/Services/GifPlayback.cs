using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NetVips;

namespace PCasa.App.Services;

// libvips coalesces GIF partial frames, including transparency and disposal,
// before returning the vertical page stack. The persistent thumb cache is
// untouched; only an active view owns these detached, immutable frames.
internal sealed class GifPlayback
{
    internal static bool IsGif(string path)=>Path.GetExtension(path).Equals(".gif",StringComparison.OrdinalIgnoreCase);
    internal BitmapSource[] Frames { get; }
    internal int[] Delays { get; }
    internal int Loops { get; }
    private readonly long _start=Stopwatch.GetTimestamp();
    private readonly long[] _ends;
    private readonly long _duration;

    internal GifPlayback(BitmapSource[] frames,int[] delays,int loops)
    {
        Frames=frames;Delays=delays;Loops=loops;
        _ends=new long[delays.Length];
        for(int i=0;i<delays.Length;i++)_ends[i]=(i==0?0:_ends[i-1])+Math.Max(20,delays[i]);
        _duration=_ends[^1];
    }
    internal int FrameAt(long elapsed)
    {
        if(Loops>0&&elapsed/_duration>=Loops)return Frames.Length-1;
        long phase=elapsed%_duration;
        int index=Array.BinarySearch(_ends,phase+1);
        return index>=0?index:~index;
    }
    internal bool Finished=>Loops>0&&Stopwatch.GetElapsedTime(_start).TotalMilliseconds/_duration>=Loops;
    internal BitmapSource Current=>Frames[FrameAt((long)Stopwatch.GetElapsedTime(_start).TotalMilliseconds)];
    internal static GifPlayback? Load(string path,int size,long budget,CancellationToken token)
    {
        using var lease=SourceFileLocks.Enter(path,token);
        token.ThrowIfCancellationRequested();
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length>64L*1024*1024)return null;
        var bytes=new byte[(int)input.Length];
        input.ReadExactlyAsync(bytes.AsMemory(),token).AsTask().GetAwaiter().GetResult();
        NativeImageCachePolicy.EnsureConfigured();
        using var header=NetVips.Image.GifloadBuffer(bytes,n:1);
        int count=header.Contains("n-pages")?Convert.ToInt32(header.Get("n-pages")):1;
        if(count<=1)return null;
        int w=header.Width,h=header.Height;
        // Bound native decompression as well as the managed frame cache.
        if(w<=0||h<=0||(double)w*h*count*4>256L*1024*1024)return null;
        int[] delays=header.Contains("delay")&&header.Get("delay") is int[] durations?durations: [];
        int loops=header.Contains("loop")?Convert.ToInt32(header.Get("loop")):1;
        double scale=Math.Min(1,Math.Min(size/(double)Math.Max(w,h),Math.Sqrt(budget/(4.0*w*h*count))));
        if(scale*Math.Min(w,h)<1)return null;
        using var stack=NetVips.Image.GifloadBuffer(bytes,n:-1,access:Enums.Access.Random);
        using var resident=stack.CopyMemory();
        if(resident.Height!=(long)h*count||resident.Width!=w)return null;
        var frames=new BitmapSource[count];
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            using var frame=resident.Crop(0,i*h,w,h);
            using var scaled=scale<1?frame.Resize(scale):frame.Copy();
            using var rgb=scaled.Colourspace(Enums.Interpretation.Srgb);
            using var eight=rgb.Cast(Enums.BandFormat.Uchar);
            var pixels=eight.WriteToMemory<byte>();
            var format=PixelFormats.Rgb24;
            if(eight.Bands==4)
            {
                for(int j=0;j<pixels.Length;j+=4)(pixels[j],pixels[j+2])=(pixels[j+2],pixels[j]);
                format=PixelFormats.Bgra32;
            }
            else if(eight.Bands!=3)throw new InvalidDataException("Unsupported GIF pixel layout.");
            var bitmap=BitmapSource.Create(eight.Width,eight.Height,96,96,format,null,pixels,eight.Width*eight.Bands);
            bitmap.Freeze();frames[i]=bitmap;
        }
        return new GifPlayback(frames,Enumerable.Range(0,count).Select(i=>i<delays.Length?Math.Max(20,delays[i]):100).ToArray(),loops);
    }
}
