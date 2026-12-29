using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App.Controls;

public sealed partial class BrowseGallerySurface
{
    private bool _animateGifs;
    private sealed class VisibleGif(string path,long modified,int size)
    {
        public readonly CancellationTokenSource Cancellation=new();
        public readonly string Path=path;
        public readonly long Modified=modified;
        public readonly int Size=size;
        public GifPlayback? Playback;
        public BitmapSource? Last;
    }
    private readonly Dictionary<long,VisibleGif> _visibleGifs=new();
    private readonly SemaphoreSlim _gifDecodeSlots=new(2);
    private DispatcherTimer? _gifTimer;
    internal Func<BrowseThumbnailIndexEntry,string?>? GifPath { get; set; }
    internal void SetAnimatedGifs(bool enabled)
    {
        if(_animateGifs==enabled)return;
        _animateGifs=enabled;
        if(!enabled)ClearVisibleGifs();
        InvalidateContent();
    }
    private void ClearVisibleGifs()
    {
        foreach(var gif in _visibleGifs.Values)gif.Cancellation.Cancel();
        _visibleGifs.Clear();_gifTimer?.Stop();
    }
    private void SyncVisibleGifs()
    {
        if(!_animateGifs||!IsVisible||DuplicateMode||GifPath is null)
        {if(_visibleGifs.Count>0)ClearVisibleGifs();return;}
        var desired=new Dictionary<long,(BrowseThumbnailIndexEntry Entry,string Path)>();
        foreach(var (first,last) in GetVisibleIndexRanges())
            for(int i=first;i<=last;i++)
            {
                var entry=_index[i];
                if(GifPlayback.IsGif(entry.FileName)&&GifPath(entry) is { } path)
                    desired.TryAdd(entry.ImageId,(entry,path));
            }
        int size=(int)Math.Ceiling(_thumbnailWidth);
        foreach(var id in _visibleGifs.Keys.ToArray())
        {
            var gif=_visibleGifs[id];
            if(desired.TryGetValue(id,out var item)&&gif.Path==item.Path&&gif.Modified==item.Entry.ModifiedUtcTicks&&gif.Size==size)continue;
            gif.Cancellation.Cancel();_visibleGifs.Remove(id);
        }
        long budget=Math.Min(4L*1024*1024,64L*1024*1024/Math.Max(1,desired.Count));
        foreach(var (id,item) in desired)
        {
            if(_visibleGifs.ContainsKey(id))continue;
            var gif=new VisibleGif(item.Path,item.Entry.ModifiedUtcTicks,size);
            _visibleGifs[id]=gif;
            _=LoadVisibleGifAsync(id,gif,budget);
        }
    }
    private async Task LoadVisibleGifAsync(long id,VisibleGif gif,long budget)
    {
        var token=gif.Cancellation.Token;
        try
        {
            await _gifDecodeSlots.WaitAsync(token);
            try { gif.Playback=await Task.Run(()=>GifPlayback.Load(gif.Path,gif.Size,budget,token),token); }
            finally {_gifDecodeSlots.Release();}
            if(token.IsCancellationRequested||!_visibleGifs.TryGetValue(id,out var active)||!ReferenceEquals(active,gif))return;
            if(gif.Playback is null)return;
            _gifTimer??=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(20)};
            _gifTimer.Tick-=GifTick;_gifTimer.Tick+=GifTick;_gifTimer.Start();
            base.InvalidateVisual();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Gallery.GifPlayback",ex);}
    }
    private void GifTick(object? sender,EventArgs e)
    {
        if(!IsVisible||!_animateGifs){ClearVisibleGifs();return;}
        bool change=false,playing=false;
        foreach(var gif in _visibleGifs.Values)
        {
            if(gif.Playback is not { } playback)continue;
            var current=playback.Current;
            if(!ReferenceEquals(current,gif.Last)){gif.Last=current;change=true;}
            playing|=!playback.Finished;
        }
        if(change)base.InvalidateVisual();
        if(!playing)_gifTimer?.Stop();
    }
    private BitmapSource? GalleryPixels(int index)
    {
        if(_visibleGifs.TryGetValue(_index[index].ImageId,out var gif)&&gif.Playback is not null)
            return gif.Last??gif.Playback.Frames[0];
        return _pageCache is not null&&_pageCache.TryGet(index,out var bitmap)?bitmap:null;
    }
}
