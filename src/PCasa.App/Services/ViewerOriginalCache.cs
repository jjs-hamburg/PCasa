using System.Diagnostics;
using System.Windows.Media.Imaging;
using PCasa.App.Models;

namespace PCasa.App.Services;

// One dispatcher-owned bounded window, not independently maintained cache
// and eviction maps. A slot's revision also fences delayed asynchronous reads.
public sealed record ViewerCachedOriginal(BitmapSource Bitmap, int RequiredSize, byte[] Hash)
{
    public long Bytes => (long)Bitmap.PixelWidth * Bitmap.PixelHeight *
        Math.Max(4,(Bitmap.Format.BitsPerPixel+7)/8);
}

public sealed class ViewerOriginalCache(long byteLimit = 128L * 1024 * 1024)
{
    private sealed class Slot(long id,long revision)
    {
        public long Id { get; } = id;
        public long Revision { get; set; } = revision;
        public ViewerCachedOriginal? Original { get; set; }
    }

    private List<Slot> _slots = [];
    private long _nextRevision;
    public long Bytes => _slots.Sum(s=>s.Original?.Bytes??0);
    public int Count => _slots.Count(s=>s.Original is not null);

    // Ordered by the current visible photo and the next likely visits.
    public static BrowseThumbnailIndexEntry[] Plan(PhotoSequence sequence,int index,
        int direction,bool rapid)
    {
        if(index<0||index>=sequence.Count)return [];
        direction=direction<0?-1:1;
        var offsets=rapid?new[]{0,1,2,-1,3,4,-2,5}:new[]{0,1,-1,2,-2};
        return offsets.Select(offset=>sequence.At(sequence.Move(index,offset*direction)))
            .Where(entry=>!VideoFormats.IsVideo(entry.FileName))
            .DistinctBy(entry=>entry.ImageId).ToArray();
    }

    public void SetWindow(IEnumerable<long> orderedIds)
    {
        _slots=orderedIds.Distinct().Select(id=>_slots.FirstOrDefault(s=>s.Id==id)
            ??new Slot(id,++_nextRevision)).ToList();
        Trim();
    }

    public long? Revision(long imageId)=>_slots.FirstOrDefault(s=>s.Id==imageId)?.Revision;

    public ViewerCachedOriginal? Get(long imageId,int requiredSize)
        =>_slots.FirstOrDefault(s=>s.Id==imageId)?.Original is { } original&&
            original.RequiredSize>=requiredSize?original:null;

    public void Invalidate(long imageId)
    {
        if(_slots.FirstOrDefault(s=>s.Id==imageId) is not { } slot)return;
        slot.Original=null;
        slot.Revision=++_nextRevision;
    }

    public void Clear()=>_slots.Clear();

    public bool CanPrefetch(long imageId,long estimatedBytes)
    {
        var index=_slots.FindIndex(s=>s.Id==imageId);
        return index>=0&&estimatedBytes<=byteLimit-
            _slots.Take(index).Sum(s=>s.Original?.Bytes??0);
    }

    public bool Store(long imageId,long? revision,ViewerCachedOriginal original)
    {
        if(_slots.FirstOrDefault(s=>s.Id==imageId) is not { } slot||
           slot.Revision!=revision||original.Bytes>byteLimit)return false;
        if(slot.Original is { } existing&&existing.RequiredSize>original.RequiredSize&&
           existing.Hash.AsSpan().SequenceEqual(original.Hash))return true;
        slot.Original=original;
        Trim();
        return ReferenceEquals(slot.Original,original);
    }

    private void Trim()
    {
        var remaining=byteLimit;
        foreach(var slot in _slots)
        {
            if(slot.Original is not { } original)continue;
            if(original.Bytes>remaining)slot.Original=null;
            else remaining-=original.Bytes;
        }
    }
}

public sealed class ViewerNavigationPace
{
    private long? _previous;
    public bool Rapid { get; private set; }
    public void Reset(){_previous=null;Rapid=false;}
    public void Observe(long timestamp)
    {
        Rapid=_previous is long prior&&timestamp>=prior&&
            Stopwatch.GetElapsedTime(prior,timestamp)<=TimeSpan.FromMilliseconds(450);
        _previous=timestamp;
    }
}
