using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PCasa.App.Models;

namespace PCasa.AvaloniaPrototype;

// Only a header intersecting its effective viewport asks for a preview. The
// existing live catalog reader opens the cache read-only; there is no second
// thumbnail store, no original-photo decoding, and no catalog rescan.
internal sealed class FolderPreviewImage : Image, IDisposable
{
    private readonly LiveCatalog _catalog;
    private readonly BrowseThumbnailIndexEntry _entry;
    private CancellationTokenSource? _pending;
    private Bitmap? _bitmap;
    private bool _disposed,_attempted;
    public FolderPreviewImage(LiveCatalog catalog,BrowseThumbnailIndexEntry entry)
    {
        _catalog=catalog;_entry=entry;Width=16;Height=13;Stretch=Stretch.UniformToFill;IsHitTestVisible=false;
        EffectiveViewportChanged+=(_,e)=>
        {
            var visible=IsEffectivelyVisible && e.EffectiveViewport.Intersects(new Rect(Bounds.Size));
            if(visible) Request();
            else if(_pending is not null){_pending.Cancel();_pending=null;}
        };
    }
    private async void Request()
    {
        if(_disposed||_attempted||_pending is not null)return;
        using var ticket=new CancellationTokenSource();_pending=ticket;var token=ticket.Token;
        try
        {
            await _catalog.FolderPreviewGate.WaitAsync(token);
            byte[]? bytes;
            try{bytes=await Task.Run(()=>_catalog.ReadPreviews([_entry],token).GetValueOrDefault(_entry.ImageId),token);}
            finally{_catalog.FolderPreviewGate.Release();}
            if(_disposed||token.IsCancellationRequested||!ReferenceEquals(_pending,ticket))return;
            Apply(bytes);
        }
        catch(OperationCanceledException){}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException){_attempted=true;}
        finally{if(ReferenceEquals(_pending,ticket))_pending=null;}
    }
    private void Apply(byte[]? bytes)
    {
        _attempted=true;if(bytes is null)return;
        using var stream=new MemoryStream(bytes,false);_bitmap?.Dispose();_bitmap=Bitmap.DecodeToWidth(stream,36);Source=_bitmap;
    }
    internal void FillForCapture()
    {
        _pending?.Cancel();_pending=null;Apply(_catalog.ReadPreviews([_entry],CancellationToken.None).GetValueOrDefault(_entry.ImageId));
        if(Source is null)throw new InvalidDataException("Folder representative from packed cache was not displayed.");
    }
    public void Dispose(){_disposed=true;_pending?.Cancel();_pending=null;Source=null;_bitmap?.Dispose();_bitmap=null;}
}
