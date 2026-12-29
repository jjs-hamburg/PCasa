using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App;
using PCasa.App.Controls;
using PCasa.App.Models;

internal static class Alpha266GalleryFlow
{
    internal static void Run()
    {
        const BindingFlags instance=BindingFlags.Instance|BindingFlags.NonPublic;
        var surface=new BrowseGallerySurface();
        var type=typeof(BrowseGallerySurface);
        var images=Enumerable.Range(1,8).Select(i=>new BrowseThumbnailIndexEntry(i,1,192,"",0,0,180,180,$"{i}.jpg")).ToArray();
        type.GetField("_index",instance)!.SetValue(surface,images);
        type.GetField("_folders",instance)!.SetValue(surface,new[]{new PhotoFolderSummary(1,1,@"C:\photos",@"C:\photos","photos",8)});
        surface.Measure(new Size(450,10000));surface.Arrange(new Rect(0,0,450,10000));
        var hits=type.GetMethod("RectangleHits",instance)!;
        HashSet<long> Select(Rect r)=>(HashSet<long>)hits.Invoke(surface,[r])!;
        void Expect(Rect rectangle,params long[] expectedIds)
        {
            var actual=Select(rectangle);
            if(!actual.SetEquals(expectedIds))
                throw new Exception($"Gallery rectangle {rectangle}: expected IDs [{string.Join(",",expectedIds)}], actual [{string.Join(",",actual.Order())}].");
        }
        // 180-wide square thumbnails fit into 129.6-high rows. With
        // filename captions and the row gap, row two begins at Y=197.6.
        // The rectangle ending at Y=222 touches both left-column images.
        Expect(new Rect(0,0,450,10000),images.Select(x=>x.ImageId).ToArray());
        Expect(new Rect(0,0,450,15));
        Expect(new Rect(0,42,225,100),1);
        Expect(new Rect(0,42,225,180),1,3);

        // Actual two-frame GIF with cropped second frame, transparency,
        // disposal=restore background and unequal frame delays.
        string path=Path.Combine(Path.GetTempPath(),"pcasa-gif-"+Guid.NewGuid().ToString("N")+".gif");
        var bytes=Convert.FromBase64String("R0lGODlhCAAGAIEAAAAAAP8AAAAAAAAAACH/C05FVFNDQVBFMi4wAwECAAAh+QQJDAAAACwAAAAACAAGAAAIDwABCBw4MADBgwgTKlQYEAAh+QQJGAAAACwFAAMAAQABAIEAAAAA/wAAAAAAAAAIBAADBAQAOw==");
        File.WriteAllBytes(path,bytes);
        try
        {
            var gif=typeof(MainWindow).Assembly.GetType("PCasa.App.Services.GifPlayback")!;
            var playback=gif.GetMethod("Load",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[path,8,1024L*1024,CancellationToken.None])
                ??throw new Exception("Animated GIF did not decode.");
            var frames=(BitmapSource[])gif.GetProperty("Frames",instance)!.GetValue(playback)!;
            var delays=(int[])gif.GetProperty("Delays",instance)!.GetValue(playback)!;
            var frameAt=gif.GetMethod("FrameAt",instance)!;
            if(frames.Length!=2||!delays.SequenceEqual(new[]{120,240})||
                frames.Any(f=>f.PixelWidth!=8||f.PixelHeight!=6)||
                (int)frameAt.Invoke(playback,[119L])! !=0||(int)frameAt.Invoke(playback,[120L])! !=1)
                throw new Exception("GIF frame timing or canvas dimensions changed.");
            byte[] Pixels(BitmapSource frame)
            {
                var pixels=new byte[8*6*4];
                new FormatConvertedBitmap(frame,PixelFormats.Bgra32,null,0).CopyPixels(pixels,8*4,0);
                return pixels;
            }
            var first=Pixels(frames[0]);var second=Pixels(frames[1]);
            if(first[(1*8+1)*4+2]!=255||first[3]!=0||
                second[(3*8+5)*4+1]!=255||second[(1*8+1)*4+3]!=0||
                !bytes.SequenceEqual(File.ReadAllBytes(path)))
                throw new Exception("GIF disposal, alpha or source integrity changed.");
        }
        finally{File.Delete(path);}
        Console.WriteLine("PASS: Gallery rectangle geometry and native animated GIF timing, transparency and disposal.");
    }
}
