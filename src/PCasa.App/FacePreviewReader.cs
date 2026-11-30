using System.Windows;
using System.Windows.Media.Imaging;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

// Shared local-only face preview source. No source-image I/O.
internal sealed class FacePreviewReader : IDisposable
{
    private readonly BrowseCacheRepository _cache;
    private readonly PackedThumbnailReader _reader;
    private readonly int[] _tiers;

    public FacePreviewReader(LocalDatabase database)
    {
        _cache=new BrowseCacheRepository(database);
        _reader=new PackedThumbnailReader(_cache);
        _tiers=new BrowseThumbnailProfileRepository(database).Get().Tiers.OrderByDescending(x=>x).ToArray();
    }

    public BitmapSource? Load(long imageId,double x,double y,double width,double height,CancellationToken token)
    {
        foreach(var tier in _tiers)
        {
            token.ThrowIfCancellationRequested();
            var entry=_cache.GetIndexEntry(tier,imageId);
            if(entry is null)continue;
            var bitmap=_reader.Load(entry,token);
            if(bitmap is null)continue;
            int left=Math.Clamp((int)(x*bitmap.PixelWidth),0,bitmap.PixelWidth-1);
            int top=Math.Clamp((int)(y*bitmap.PixelHeight),0,bitmap.PixelHeight-1);
            int w=Math.Clamp((int)Math.Ceiling(width*bitmap.PixelWidth),1,bitmap.PixelWidth-left);
            int h=Math.Clamp((int)Math.Ceiling(height*bitmap.PixelHeight),1,bitmap.PixelHeight-top);
            var cropped=new CroppedBitmap(bitmap,new Int32Rect(left,top,w,h));
            cropped.Freeze();
            return cropped;
        }
        return null;
    }

    public void Dispose()=>_reader.Dispose();
}
