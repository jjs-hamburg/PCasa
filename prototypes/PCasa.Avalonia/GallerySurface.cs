using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PCasa.App.Models;

namespace PCasa.AvaloniaPrototype;

// Avalonia renderer for the existing gallery projection. Its geometry follows
// BrowseGallerySurface.cs (section header 42, outer margin 10, equal surplus
// gutters, per-row tallest image, caption below the individual image).
// There are no controls or decoded bitmaps for offscreen catalog rows.
internal sealed class GallerySurface : Control, IDisposable
{
    private sealed record Row(int Start,int Count,long Folder,double Top,double Height,int HeaderCount=0);
    private IReadOnlyList<BrowseThumbnailIndexEntry> _index=[];
    private readonly List<Row> _rows=[];
    private readonly Dictionary<long,double> _folderTops=[];
    private IReadOnlyDictionary<long,PhotoFolderSummary> _folders=new Dictionary<long,PhotoFolderSummary>();
    private sealed record Decoded(Bitmap? Bitmap,long Bytes,LinkedListNode<long> Node);
    private readonly Dictionary<long,Decoded> _bitmaps=[];
    private readonly LinkedList<long> _lru=new();
    private const long MaximumDecodedBytes=512L*1024*1024;
    private const int MaximumDecodedEntries=4096, BatchSize=12;
    private long _decodedBytes;
    private int _scrollDirection=1;
    private long _viewportRevision;
    private bool _loadQueued,_loadRunning;
    private readonly Func<LiveCatalog,IReadOnlyList<BrowseThumbnailIndexEntry>,CancellationToken,Dictionary<long,byte[]?>> _readPreviews;

    private readonly Dictionary<long,Rect> _hit=[];
    private LiveCatalog? _catalog;
    private double _width=1000,_top,_viewport=700,_size=190,_gap=10;
    private int _columns=1,_fontSize=10;
    private bool _showFileNames=true,_boldFileNames,_showIcons=true;
    private string _shadow="Dezent";
    private double LabelHeight=>_showFileNames?_fontSize+8:0;
    private static readonly double[] ShadowFactors=[1.8,1.4,1];
    private static readonly Geometry FavoriteStar=Geometry.Parse("M6,0 L7.7,4 L12,4.6 L8.8,7.6 L9.5,12 L6,9.8 L2.5,12 L3.2,7.6 L0,4.6 L4.3,4 Z");
    private static readonly Geometry GpsPin=Geometry.Parse("M4.5,0 C2,0 0,2 0,4.5 C0,7 4.5,12 4.5,12 C4.5,12 9,7 9,4.5 C9,2 7,0 4.5,0 Z");
    private static readonly Geometry TagShape=Geometry.Parse("M0,0 L6,0 L10,4 L5,9 L0,4 Z");
    private static readonly Geometry RestoreShape=Geometry.Parse("M4.7,0.8 C7,0.3 9.6,2.1 9.9,4.5 M8.2,3.5 L10,5 L11,3.1 M10.2,6.1 C9.7,8.6 7.5,10.2 5.2,9.7 M6.9,8.7 L4.7,9.7 L6.2,11.2 M3.9,9 C1.4,7.5 1.1,4.5 2.8,2.5 M2.8,4.7 L2.8,2.1 L0.6,2.7");
    private static readonly Geometry PersonShape=Geometry.Parse("M5,0 A2.1,2.1 0 1 1 5,4.2 A2.1,2.1 0 1 1 5,0 Z M0,11 V9 C0,5 10,5 10,9 V11 Z");
    private static readonly IBrush GpsBrush=new SolidColorBrush(Color.Parse("#E1444C"));
    private static readonly IBrush RawBrush=new SolidColorBrush(Color.FromArgb(215,33,37,42));
    private static readonly IBrush CompletedBrush=new SolidColorBrush(Color.Parse("#258B39"));
    private static readonly Pen RestorePen=new(new SolidColorBrush(Color.Parse("#34AA4C")),1.55);
    private static readonly Pen GpsOutline=new(Brushes.White,.5),TagOutline=new(Brushes.DimGray,.8),StarOutline=new(Brushes.DarkGoldenrod,.55);
    private static readonly Dictionary<byte,IBrush> ShadowBrushes=new();
    public void SetAppearance(PrototypeAppearance a)
    { _fontSize=a.CaptionSize;_showFileNames=a.FileNames;_boldFileNames=a.Bold;_showIcons=a.StatusIcons;_shadow=a.Shadow;_size=a.Size;_gap=a.Spacing;Rebuild(); }
    private CancellationTokenSource? _request;
    private bool _disposed;
    private long? _selected;
    private readonly Typeface _regular=new(new FontFamily("avares://PCasa.Avalonia/Assets/Fonts#Readex Pro"));
    private readonly Typeface _semibold=new(new FontFamily("avares://PCasa.Avalonia/Assets/Fonts#Readex Pro"),FontStyle.Normal,FontWeight.SemiBold);
    public event Action<BrowseThumbnailIndexEntry,bool>? Picked;
    public event Action<string>? PreviewError;
    public BrowseThumbnailIndexEntry? Selected => _index.FirstOrDefault(e=>e.ImageId==_selected);
    public int Count => _index.Count;
    public GallerySurface():this((catalog,entries,token)=>catalog.ReadPreviews(entries,token)){}
    internal GallerySurface(Func<LiveCatalog,IReadOnlyList<BrowseThumbnailIndexEntry>,CancellationToken,Dictionary<long,byte[]?>> readPreviews)
    {_readPreviews=readPreviews;ClipToBounds=true;Focusable=true;PointerPressed+=OnPointer;}
    public void SetData(LiveCatalog? catalog,IReadOnlyList<BrowseThumbnailIndexEntry> index,IReadOnlyList<PhotoFolderSummary> folders)
    {
        // The read-only catalog is an immutable pixel identity for its
        // lifetime. Filtering/reordering that same snapshot retains its bitmaps.
        if(!ReferenceEquals(_catalog,catalog)||catalog is null){Cancel();ClearBitmaps();}
        _catalog=catalog;_index=index;_folders=folders.ToDictionary(f=>f.Id);_selected=null;
        Rebuild();
    }
    public void SetViewport(double width,double offset,double height)
    {
        if(_disposed||width<=0||height<=0)return;
        var next=Math.Max(0,offset);
        if(Math.Abs(next-_top)>.5)_scrollDirection=next>_top?1:-1;
        if(next!=_top||height!=_viewport||Math.Abs(_width-width)>1)_viewportRevision++;
        _top=next;_viewport=height;
        if(Math.Abs(_width-width)>1){_width=width;Rebuild();}else{InvalidateVisual();QueueVisible();}
    }
    public void SetGeometry(double size,double gap)
    {if(_size==size&&_gap==gap)return;_size=size;_gap=gap;Rebuild();}
    public double FolderTop(long folder)=>_folderTops.GetValueOrDefault(folder);
    public double SelectedTop => _selected is long id? _rows.FirstOrDefault(r=>r.Count>0&&Enumerable.Range(r.Start,r.Count).Any(i=>_index[i].ImageId==id))?.Top??0:0;
    public BrowseThumbnailIndexEntry? SelectRelative(int delta)
    {
        if(_index.Count==0)return null;
        var ix=-1;for(int i=0;i<_index.Count;i++)if(_index[i].ImageId==_selected){ix=i;break;}
        var entry=_index[Math.Clamp(ix+delta,0,_index.Count-1)];_selected=entry.ImageId;InvalidateVisual();return entry;
    }
    public void Select(long id){_selected=id;InvalidateVisual();}
    private void Rebuild()
    {
        _viewportRevision++;
        _rows.Clear();_folderTops.Clear();_hit.Clear();
        var available=Math.Max(1,_width-20);_columns=Math.Max(1,(int)((available+_gap)/(_size+_gap)));
        var maxHeight=Math.Max(72,_size*.72);double y=0;
        for(int i=0;i<_index.Count;)
        {
            var folder=_index[i].GallerySectionId;int end=i+1;while(end<_index.Count&&_index[end].GallerySectionId==folder)end++;
            _folderTops[folder]=y;_rows.Add(new Row(i,0,folder,y,42,end-i));y+=42;
            while(i<end)
            {
                int count=Math.Min(_columns,end-i);double h=1;
                for(int j=0;j<count;j++){var e=_index[i+j];double ratio=e.PixelWidth>0&&e.PixelHeight>0?(double)e.PixelHeight/e.PixelWidth:.72;h=Math.Max(h,Math.Min(maxHeight,_size*ratio));}
                _rows.Add(new Row(i,count,folder,y,h));y+=h+LabelHeight+Math.Max(0,_gap-2);i+=count;
            }
            y+=8;
        }
        Height=Math.Max(1,y);InvalidateVisual();QueueVisible();
    }
    private IEnumerable<Row> VisibleRows(double prefetch=0)
    {
        double start=Math.Max(0,_top-prefetch),end=_top+_viewport+prefetch;
        int lo=0,hi=_rows.Count;while(lo<hi){int m=(lo+hi)/2;if(_rows[m].Top+_rows[m].Height+LabelHeight+_gap<start)lo=m+1;else hi=m;}
        for(int i=lo;i<_rows.Count&&_rows[i].Top<=end;i++)yield return _rows[i];
    }
    private static double Distance(Row row,double top,double bottom)=>row.Top<top?top-row.Top:Math.Max(0,row.Top-bottom);
    private BrowseThumbnailIndexEntry[] Wanted()
    {
        // Like Windows, visible work comes first. Prefer the next screen
        // in travel direction and only then warm the reverse direction.
        var visible=VisibleRows().Where(r=>r.Count>0).ToArray();
        var visibleRows=visible.ToHashSet();
        var nearby=VisibleRows(Math.Min(_viewport,1000)).Where(r=>r.Count>0&&!visibleRows.Contains(r))
            .OrderBy(r=>_scrollDirection>0?r.Top<_top:r.Top>=_top)
            .ThenBy(r=>Distance(r,_top,_top+_viewport));
        return (_scrollDirection>0?visible:visible.Reverse()).Concat(nearby)
            .SelectMany(r=>Enumerable.Range(r.Start,r.Count).Select(i=>_index[i])).ToArray();
    }
    private void Cancel(){_request?.Cancel();_request=null;}
    private void ClearBitmaps()
    {foreach(var b in _bitmaps.Values)b.Bitmap?.Dispose();_bitmaps.Clear();_lru.Clear();_decodedBytes=0;}
    private void Touch(Decoded item){_lru.Remove(item.Node);_lru.AddLast(item.Node);}
    private void Evict()
    {
        if(_decodedBytes<=MaximumDecodedBytes&&_bitmaps.Count<=MaximumDecodedEntries)return;
        // Never evict the just-painted viewport merely because it exceeds a
        // budget. The offscreen cache is bounded by bytes AND entry count.
        var visible=VisibleRows().Where(r=>r.Count>0)
            .SelectMany(r=>Enumerable.Range(r.Start,r.Count).Select(i=>_index[i].ImageId)).ToHashSet();
        for(var node=_lru.First;node is not null&&(_decodedBytes>MaximumDecodedBytes||_bitmaps.Count>MaximumDecodedEntries);)
        {
            var next=node.Next;
            if(!visible.Contains(node.Value))
            {
                var old=_bitmaps[node.Value];_bitmaps.Remove(node.Value);_lru.Remove(node);
                _decodedBytes-=old.Bytes;old.Bitmap?.Dispose();
            }
            node=next;
        }
    }
    private void QueueVisible()
    {
        if(_disposed||_catalog is null||_loadQueued||_loadRunning)return;
        _loadQueued=true;
        Dispatcher.UIThread.Post(()=>{_loadQueued=false;LoadVisible();},DispatcherPriority.Background);
    }
    private async void LoadVisible()
    {
        if(_disposed||_catalog is null||_loadRunning)return;
        _loadRunning=true;
        var catalog=_catalog;
        using var ticket=new CancellationTokenSource();
        _request=ticket;var token=ticket.Token;
        try
        {
            // One in-flight batch; a stream of scroll events updates the
            // viewport, NEVER cancels a useful decoding/read operation.
            // Recompute the priorities against the latest viewport after
            // every batch instead of queuing stale viewport snapshots.
            var attempted=new HashSet<long>();long revision=-1;
            while(!_disposed&&ReferenceEquals(_request,ticket)&&ReferenceEquals(_catalog,catalog))
            {
                if(revision!=_viewportRevision){revision=_viewportRevision;attempted.Clear();}
                var wanted=Wanted();
                var missing=wanted.Where(e=>!_bitmaps.ContainsKey(e.ImageId)&&!attempted.Contains(e.ImageId)).Take(BatchSize).ToArray();
                if(missing.Length==0)break;
                foreach(var entry in missing)attempted.Add(entry.ImageId);
                var bytes=await Task.Run(()=>_readPreviews(catalog,missing,token),token);
                if(_disposed||!ReferenceEquals(_request,ticket)||token.IsCancellationRequested)return;
                ApplyBytes(bytes);InvalidateVisual();
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!_disposed&&ReferenceEquals(_request,ticket))PreviewError?.Invoke(ex.Message);}
        finally
        {
            bool replaced=!ReferenceEquals(_request,ticket);
            if(!replaced)_request=null;
            _loadRunning=false;
            if(replaced)QueueVisible();
        }
    }
    private void ApplyBytes(Dictionary<long,byte[]?> bytes)
    {
        foreach(var (id,data) in bytes)
        {
            if(_bitmaps.TryGetValue(id,out var existing)){Touch(existing);continue;}
            Bitmap? bitmap=null;
            if(data is not null)try{using var ms=new MemoryStream(data,false);bitmap=new Bitmap(ms);}catch(ArgumentException){}catch(InvalidOperationException){}
            var size=bitmap is null?0:4L*bitmap.PixelSize.Width*bitmap.PixelSize.Height;
            _bitmaps[id]=new Decoded(bitmap,size,_lru.AddLast(id));_decodedBytes+=size;
        }
        Evict();
    }
    internal bool IsDecodedForCapture(long id)=>_bitmaps.TryGetValue(id,out var entry)&&entry.Bitmap is not null;
    internal bool VisibleDecodedForCapture()=>VisibleRows().Where(r=>r.Count>0)
        .SelectMany(r=>Enumerable.Range(r.Start,r.Count)).All(i=>IsDecodedForCapture(_index[i].ImageId));
    // Same location/read/decode path for deterministic headless capture.
    internal void FillForCapture()
    {
        if(_catalog is null)return;Cancel();ApplyBytes(_catalog.ReadPreviews(Wanted(),CancellationToken.None));
        if(_bitmaps.Count==0||_bitmaps.Values.All(x=>x.Bitmap is null))throw new InvalidDataException("No real cached thumbnail was rendered.");
        InvalidateVisual();
    }
    internal void SetDemo(IReadOnlyList<BrowseThumbnailIndexEntry> entries,IReadOnlyList<PhotoFolderSummary> folders,Dictionary<long,byte[]?> bytes)
    {SetData(null,entries,folders);ApplyBytes(bytes);InvalidateVisual();}
    private FormattedText Text(string value,double size,IBrush color,bool bold=false)=>new(value,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,bold?_semibold:_regular,size,color);
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);_hit.Clear();
        var available=Math.Max(1,_width-20);double extra=Math.Max(0,available-_columns*_size-(_columns-1)*_gap)/(_columns+1);
        foreach(var row in VisibleRows())
        {
            if(row.Count==0)
            {
                var heading=Text(_folders.TryGetValue(row.Folder,out var f)?f.DisplayName:$"Ordner {row.Folder}",15,Ui.B("Text"),true);
                dc.DrawText(heading,new Point(10,row.Top+8));
                dc.DrawText(Text($"{row.HeaderCount:N0} Bilder",11,Ui.B("MutedText")),new Point(20+heading.Width,row.Top+11));continue;
            }
            for(int col=0;col<row.Count;col++)
            {
                var entry=_index[row.Start+col];var x=10+(col+1)*extra+col*(_size+_gap);
                var pixelW=Math.Max(1,entry.PixelWidth);var pixelH=Math.Max(1,entry.PixelHeight);
                var scale=Math.Min(_size/pixelW,row.Height/pixelH);double w=Math.Max(1,pixelW*scale),h=Math.Max(1,pixelH*scale);
                var rect=new Rect(x+(_size-w)/2,row.Top+(row.Height-h)/2,w,h);
                _hit[entry.ImageId]=new Rect(x,row.Top,_size,row.Height+LabelHeight);
                if(_bitmaps.TryGetValue(entry.ImageId,out var cached)&&cached.Bitmap is { } bitmap)
                {
                    Touch(cached);
                    if(!entry.FileName.EndsWith(".png",StringComparison.OrdinalIgnoreCase))DrawShadow(dc,rect);
                    dc.DrawImage(bitmap,new Rect(bitmap.Size),rect);
                    if(_showIcons)DrawStatus(dc,rect,entry);
                }
                else dc.DrawRectangle(Ui.B("Panel"),null,rect);
                if(entry.ImageId==_selected)dc.DrawRectangle(null,new Pen(Ui.B("Accent"),2),rect.Deflate(1));
                if(_catalog?.Favorites.Contains(entry.ImageId)==true&&rect.Width>=16&&rect.Height>=16)
                    using(dc.PushTransform(Matrix.CreateTranslation(rect.Left+2,rect.Bottom-14)))dc.DrawGeometry(Brushes.Gold,StarOutline,FavoriteStar);
                if(_showFileNames){var caption=Text(entry.FileName,_fontSize,Ui.B("Text"),_boldFileNames);caption.MaxTextWidth=_size;caption.Trimming=TextTrimming.CharacterEllipsis;
                dc.DrawText(caption,new Point(x+Math.Max(0,(_size-caption.Width)/2),rect.Bottom+4));}
            }
        }
    }
    private void DrawShadow(DrawingContext dc,Rect rect)
    {
        if(_shadow=="Aus")return;
        var (depth,outer,core)=_shadow switch{"Normal"=>(5d,(byte)41,(byte)112),"Stark"=>(8d,(byte)62,(byte)150),_=>(3d,(byte)24,(byte)76)};
        foreach(var factor in ShadowFactors)
        {
            var alpha=factor>1.4?(byte)(outer/2):factor>1?outer:core;
            if(!ShadowBrushes.TryGetValue(alpha,out var brush))ShadowBrushes[alpha]=brush=new SolidColorBrush(Color.FromArgb(alpha,0,0,0));
            dc.DrawRectangle(brush,null,new Rect(rect.X+depth*factor,rect.Y+depth*factor,rect.Width,rect.Height));
        }
    }
    private void DrawStatus(DrawingContext dc,Rect rect,BrowseThumbnailIndexEntry e)
    {
        if(rect.Width<16||rect.Height<16)return;
        double x=rect.Right-11,y=rect.Bottom-14;
        if(e.HasRestore){using(dc.PushTransform(Matrix.CreateTranslation(x-1,y+1)))dc.DrawGeometry(null,RestorePen,RestoreShape);x-=15;}
        if(e.HasGps){using(dc.PushTransform(Matrix.CreateTranslation(x,y))){dc.DrawGeometry(GpsBrush,GpsOutline,GpsPin);dc.DrawEllipse(Brushes.White,null,new Point(4.5,4.3),1.6,1.6);}x-=15;}
        if(_catalog?.AnalyzedImages.Contains(e.ImageId)==true){using(dc.PushTransform(Matrix.CreateTranslation(x,y)))dc.DrawGeometry(Brushes.White,null,PersonShape);x-=15;}
        if(e.HasTags){using(dc.PushTransform(Matrix.CreateTranslation(x,y+2))){dc.DrawGeometry(Brushes.White,TagOutline,TagShape);dc.DrawEllipse(Brushes.DimGray,null,new Point(2.5,2.2),.8,.8);}x-=19;}
        void Badge(string label,bool completed){var t=Text(label,8,Brushes.White,true);var w=t.Width+4;dc.DrawRectangle(completed?CompletedBrush:RawBrush,null,new Rect(x-w+9,y+1,w,11),2,2);dc.DrawText(t,new Point(x-w+11,y+1));x-=w+3;}
        bool psd=e.FileName.EndsWith(".psd",StringComparison.OrdinalIgnoreCase);
        if(e.IsRaw||psd)Badge(psd?"PSD":"RAW",e.IsRaw&&e.IsRawDeveloped);
        if(e.IsPanoramaResult)Badge("PAN",false);if(e.IsPanoramaSource)Badge("PAN",true);
        if(PCasa.App.Services.VideoFormats.IsVideo(e.FileName))
        {
            var b=new Rect(rect.X+7,rect.Y+7,25,23);dc.DrawRectangle(RawBrush,null,b,4,4);
            using(dc.PushTransform(Matrix.CreateTranslation(b.X,b.Y)))dc.DrawGeometry(Brushes.White,null,Geometry.Parse("M9,5 L9,18 L19,11.5 Z"));
        }
    }
    internal double AdjacentRow(double offset,int direction)
    {
        if(_rows.Count==0)return 0;
        int lo=0,hi=_rows.Count;while(lo<hi){int m=(lo+hi)/2;if(_rows[m].Top<=offset+.1)lo=m+1;else hi=m;}
        int next=direction>0?lo:Math.Max(0,lo-2);
        return next>=_rows.Count?Height:_rows[next].Top;
    }
    private void OnPointer(object? sender,PointerPressedEventArgs e)
    {
        if(!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)return;var point=e.GetPosition(this);
        foreach(var (id,rect) in _hit)if(rect.Contains(point)){var row=_index.First(x=>x.ImageId==id);Select(id);Picked?.Invoke(row,e.ClickCount==2);e.Handled=true;break;}
    }
    public void Dispose(){_disposed=true;Cancel();ClearBitmaps();}
}
