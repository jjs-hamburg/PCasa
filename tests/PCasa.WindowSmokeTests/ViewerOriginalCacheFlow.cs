using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Models;
using PCasa.App.Services;

internal static class ViewerOriginalCacheFlow
{
    internal static void Run()
    {
        static void Check(bool condition,string message)
        {
            if (!condition) throw new Exception(message);
        }
        var entries = Enumerable.Range(1,10).Select(id =>
            new BrowseThumbnailIndexEntry(id,1,96,"",0,0,16,16,$"{id}.jpg")).ToArray();
        var sequence = PhotoSequence.Create(entries,new HashSet<long>(),5,PhotoSequenceScope.Gallery);
        long[] Plan(int direction,bool rapid) =>
            ViewerOriginalCache.Plan(sequence,4,direction,rapid).Select(e => e.ImageId).ToArray();
        Check(Plan(1,false).SequenceEqual(new long[]{5,6,4,7,3}),"Normal window.");
        Check(Plan(1,true).SequenceEqual(new long[]{5,6,7,4,8,9,3,10}),"Fast forward window.");
        Check(Plan(-1,true).SequenceEqual(new long[]{5,4,3,6,2,1,7,10}),"Immediate reversal.");
        var shortSequence = PhotoSequence.Create(entries.Take(2).ToArray(),new HashSet<long>(),
            1,PhotoSequenceScope.Gallery);
        Check(ViewerOriginalCache.Plan(shortSequence,0,1,true).Length==2,"Wrap must not duplicate slots.");

        var pace = new ViewerNavigationPace();
        pace.Observe(0);
        Check(!pace.Rapid,"First step is normal.");
        pace.Observe(Stopwatch.Frequency/10);
        Check(pace.Rapid,"Repeated navigation expands the window.");
        pace.Observe(Stopwatch.Frequency);
        Check(!pace.Rapid,"Slow navigation returns to normal.");
        pace.Reset();
        Check(!pace.Rapid,"Viewer close resets navigation pace.");

        static ViewerCachedOriginal Original(int pixels,byte hash)
        {
            var bitmap = BitmapSource.Create(pixels,pixels,96,96,PixelFormats.Bgra32,null,
                new byte[pixels*pixels*4],pixels*4);
            bitmap.Freeze();
            return new ViewerCachedOriginal(bitmap,pixels,new[]{hash});
        }
        var original=Original(16,1);
        var changed=Original(16,2);
        var cache=new ViewerOriginalCache(3*original.Bytes);
        cache.SetWindow(Plan(1,true));
        foreach(var id in Plan(1,true))
            cache.Store(id,cache.Revision(id),original);
        Check(cache.Bytes==3*original.Bytes && cache.Count==3,"Hard memory budget.");
        Check(cache.Get(5,16)!=null && cache.Get(6,16)!=null &&
            cache.Get(7,16)!=null && cache.Get(4,16)==null,"Nearest forward slots have priority.");
        Check(!cache.CanPrefetch(4,original.Bytes),"No useless decode beyond budget.");
        cache.SetWindow(Plan(-1,true));
        Check(cache.Store(4,cache.Revision(4),original) &&
            cache.Store(3,cache.Revision(3),original) &&
            cache.Get(6,16)==null && cache.Get(7,16)==null,"Reversal evicts old direction.");

        // Repeated save, immediate navigation, then return. An asynchronous
        // read started before the save may never resurrect the old bitmap.
        for(int i=0;i<20;i++)
        {
            cache.SetWindow(Plan(1,true));
            var inFlight=cache.Revision(5);
            cache.Invalidate(5);
            cache.SetWindow(new long[]{6,7,5,8,4,9,3,10});
            Check(!cache.Store(5,inFlight,original),"Old prefetch republished an edited image.");
            Check(cache.Store(5,cache.Revision(5),changed),"New original rejected.");
            cache.SetWindow(Plan(-1,true));
            Check(ReferenceEquals(cache.Get(5,16),changed),"Returning to edit must use new bitmap.");
        }
        var revision=cache.Revision(5);
        cache.SetWindow(new long[]{10});
        cache.SetWindow(Plan(1,true));
        Check(!cache.Store(5,revision,original),"Evicted slot admitted an obsolete read.");
        revision=cache.Revision(5);
        cache.Clear();
        cache.SetWindow(Plan(1,true));
        Check(!cache.Store(5,revision,original),"Closed viewer admitted an obsolete read.");
        Check(!cache.Store(5,cache.Revision(5),Original(64,3)) && cache.Bytes==0,
            "An oversized original must not be retained.");
        Check(cache.Store(5,cache.Revision(5),changed),"Unable to cache verified image.");
        Check(cache.Store(5,cache.Revision(5),Original(8,2)) &&
            ReferenceEquals(cache.Get(5,16),changed),"Smaller decode replaced larger matching original.");
        Console.WriteLine("PASS: Sliding original cache: save/navigation races, direction, wrap, pace and memory bound.");
    }
}
