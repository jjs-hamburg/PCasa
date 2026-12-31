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
    private readonly Dictionary<long,Bitmap?> _bitmaps=[];
    private readonly Dictionary<long,Rect> _hit=[];
    private LiveCatalog? _catalog;
    private double _width=1000,_top,_viewport=700,_size=190,_gap=10;
    private int _columns=1;
    private CancellationTokenSource? _request;
    private bool _disposed;
    private long? _selected;
    private readonly Typeface _regular=new(new FontFamily("avares://PCasa.Avalonia/Assets/Fonts#Readex Pro"));
    private readonly Typeface _semibold=new(new FontFamily("avares://PCasa.Avalonia/Assets/Fonts#Readex Pro"),FontStyle.Normal,FontWeight.SemiBold);
    public event Action<BrowseThumbnailIndexEntry,bool>? Picked;
    public event Action<string>? PreviewError;
    public BrowseThumbnailIndexEntry? Selected => _index.FirstOrDefault(e=>e.ImageId==_selected);
    public int Count => _index.Count;
    public GallerySurface(){ClipToBounds=true;Focusable=true;PointerPressed+=OnPointer;}
    public void SetData(LiveCatalog? catalog,IReadOnlyList<BrowseThumbnailIndexEntry> index,IReadOnlyList<PhotoFolderSummary> folders)
    {
        Cancel();ClearBitmaps();_catalog=catalog;_index=index;_folders=folders.ToDictionary(f=>f.Id);_selected=null;
        Rebuild();
    }
    public void SetViewport(double width,double offset,double height)
    {
        if(_disposed||width<=0||height<=0)return;
        _top=Math.Max(0,offset);_viewport=height;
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
                _rows.Add(new Row(i,count,folder,y,h));y+=h+18+Math.Max(0,_gap-2);i+=count;
            }
            y+=8;
        }
        Height=Math.Max(1,y);InvalidateVisual();QueueVisible();
    }
    private IEnumerable<Row> VisibleRows(double prefetch=0)
    {
        double start=Math.Max(0,_top-prefetch),end=_top+_viewport+prefetch;
        int lo=0,hi=_rows.Count;while(lo<hi){int m=(lo+hi)/2;if(_rows[m].Top+_rows[m].Height+18+_gap<start)lo=m+1;else hi=m;}
        for(int i=lo;i<_rows.Count&&_rows[i].Top<=end;i++)yield return _rows[i];
    }
    private BrowseThumbnailIndexEntry[] Wanted()=>VisibleRows(Math.Min(_viewport,500)).Where(r=>r.Count>0)
        .SelectMany(r=>Enumerable.Range(r.Start,r.Count).Select(i=>_index[i])).ToArray();
    private void Cancel(){_request?.Cancel();_request?.Dispose();_request=null;}
    private void ClearBitmaps(){foreach(var b in _bitmaps.Values)b?.Dispose();_bitmaps.Clear();}
    private async void QueueVisible()
    {
        if(_disposed||_catalog is null)return;
        var wanted=Wanted();var ids=wanted.Select(e=>e.ImageId).ToHashSet();
        foreach(var id in _bitmaps.Keys.Where(k=>!ids.Contains(k)).ToArray()){_bitmaps[id]?.Dispose();_bitmaps.Remove(id);}
        var missing=wanted.Where(e=>!_bitmaps.ContainsKey(e.ImageId)).ToArray();
        if(missing.Length==0){Cancel();return;}
        Cancel();_request=new CancellationTokenSource();var ticket=_request;var token=ticket.Token;var catalog=_catalog;
        try
        {
            // Bounded batches publish as they arrive, so first tiles are not
            // held back by the rest of the viewport. No database handle lives
            // longer than an individual repository read.
            foreach(var batch in missing.Chunk(24))
            {
                var bytes=await Task.Run(()=>catalog.ReadPreviews(batch,token),token);
                if(_disposed||ticket!=_request||token.IsCancellationRequested)return;
                ApplyBytes(bytes);InvalidateVisual();
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!_disposed&&ticket==_request)PreviewError?.Invoke(ex.Message);}
    }
    private void ApplyBytes(Dictionary<long,byte[]?> bytes)
    {
        foreach(var (id,data) in bytes)
        {
            if(_bitmaps.ContainsKey(id))continue;
            Bitmap? bitmap=null;
            if(data is not null)try{using var ms=new MemoryStream(data,false);bitmap=new Bitmap(ms);}catch(ArgumentException){}catch(InvalidOperationException){}
            _bitmaps[id]=bitmap;
        }
    }
    // Same location/read/decode path for deterministic headless capture.
    internal void FillForCapture()
    {
        if(_catalog is null)return;Cancel();ApplyBytes(_catalog.ReadPreviews(Wanted(),CancellationToken.None));
        if(_bitmaps.Count==0||_bitmaps.Values.All(x=>x is null))throw new InvalidDataException("No real cached thumbnail was rendered.");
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
                _hit[entry.ImageId]=new Rect(x,row.Top,_size,row.Height+18);
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(95,0,0,0)),null,new Rect(rect.X+2,rect.Y+2,rect.Width,rect.Height));
                if(_bitmaps.TryGetValue(entry.ImageId,out var bitmap)&&bitmap is not null)
                    dc.DrawImage(bitmap,new Rect(bitmap.Size),rect);
                else dc.DrawRectangle(Ui.B("Panel"),null,rect);
                if(entry.ImageId==_selected)dc.DrawRectangle(null,new Pen(Ui.B("Accent"),2),rect.Deflate(1));
                var caption=Text(entry.FileName,10,Ui.B("Text"));caption.MaxTextWidth=_size;caption.Trimming=TextTrimming.CharacterEllipsis;
                dc.DrawText(caption,new Point(x+Math.Max(0,(_size-caption.Width)/2),rect.Bottom+4));
                var status=new List<(string,IBrush)>();
                if(_catalog?.Favorites.Contains(entry.ImageId)==true)status.Add(("★",Brushes.Gold));
                if(entry.HasGps)status.Add(("●",Brushes.IndianRed));if(entry.HasTags)status.Add(("◆",Ui.B("Accent")));
                if(entry.IsRaw)status.Add(("RAW",Brushes.White));if(entry.IsPanoramaResult)status.Add(("P",Brushes.White));
                double iconX=rect.X+2;foreach(var (glyph,color) in status){var t=Text(glyph,10,color,true);dc.DrawRectangle(Brushes.Black,null,new Rect(iconX,rect.Bottom-14,t.Width+2,13));dc.DrawText(t,new Point(iconX+1,rect.Bottom-14));iconX+=t.Width+4;}
            }
        }
    }
    private void OnPointer(object? sender,PointerPressedEventArgs e)
    {
        if(!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)return;var point=e.GetPosition(this);
        foreach(var (id,rect) in _hit)if(rect.Contains(point)){var row=_index.First(x=>x.ImageId==id);Select(id);Picked?.Invoke(row,e.ClickCount==2);e.Handled=true;break;}
    }
    public void Dispose(){_disposed=true;Cancel();ClearBitmaps();}
}
