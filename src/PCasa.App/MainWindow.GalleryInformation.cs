using System.Windows;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private CancellationTokenSource? _galleryInformationCancellation;
    private long _galleryInformationRevision;
    private sealed record GalleryTotals(IReadOnlyList<PCasa.App.Models.BrowseThumbnailIndexEntry> Index,
        IReadOnlySet<long> Hidden,int Count,long Bytes,Dictionary<long,long> VisibleBytes);
    private GalleryTotals? _galleryTotals;

    // Same immutable index and actual renderer mask as the gallery. No
    // SQL, filesystem reads, or thumbnail decoding to count visible images.
    private async void UpdateGalleryInformation()
    {
        if (SelectionText is null || BrowseSurface is null || Dispatcher.HasShutdownStarted) return;
        var revision = ++_galleryInformationRevision;
        _galleryInformationCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _galleryInformationCancellation = cancellation;
        var token = cancellation.Token;
        var index = _displayedBrowseIndex;
        var hidden = BrowseSurface.HiddenFolderIds;
        int? reviewTotal=_manualFaceReviewImages?.Count;
        var selected = (reviewTotal.HasValue?_manualPhotoSelection:_selectedImageIds).ToHashSet();
        try
        {
            var totals=_galleryTotals;
            var computed = await Task.Run(() =>
            {
                // One total per immutable projection and visibility mask.
                // Repeated clicks cost O(selected), not O(whole catalog).
                var snapshot=totals;
                if(snapshot is null||!ReferenceEquals(snapshot.Index,index)||!ReferenceEquals(snapshot.Hidden,hidden))
                {
                    long bytes=0;
                    var visibleBytes=new Dictionary<long,long>(index.Count);
                    foreach(var entry in index)
                    {
                        token.ThrowIfCancellationRequested();
                        if(hidden.Contains(entry.PhotoFolderId))continue;
                        var size=Math.Max(0L,entry.FileSize);
                        visibleBytes[entry.ImageId]=size;bytes+=size;
                    }
                    snapshot=new GalleryTotals(index,hidden,visibleBytes.Count,bytes,visibleBytes);
                }
                int chosen=0;long chosenBytes=0;
                foreach(var id in selected)
                {
                    token.ThrowIfCancellationRequested();
                    if(snapshot.VisibleBytes.TryGetValue(id,out var size)){chosen++;chosenBytes+=size;}
                }
                return (snapshot,visible:snapshot.Count,chosen,bytes:chosen>0?chosenBytes:snapshot.Bytes);
            },token);
            if (revision != _galleryInformationRevision || Dispatcher.HasShutdownStarted) return;
            _galleryTotals=computed.snapshot;
            var result=computed;
            SelectionText.Text = reviewTotal is int total
                ?UiLanguage.Format("{0:N0} von {1:N0} Bildern | {2:N0} ausgewählt | {3}",
                    result.visible,total,result.chosen,GalleryInformationSize(result.bytes))
                :UiLanguage.Format("{0:N0} Bilder | {1:N0} ausgewählt | {2}",
                    result.visible, result.chosen, GalleryInformationSize(result.bytes));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Gallery.Information", ex); }
        finally
        {
            if (ReferenceEquals(_galleryInformationCancellation, cancellation))
                _galleryInformationCancellation = null;
            cancellation.Dispose();
        }
    }

    private static string GalleryInformationSize(long bytes)
    {
        double value = bytes;
        var units = new[] { "B", "KB", "MB", "GB", "TB" };
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return value.ToString(unit == 0 ? "N0" : "N1", System.Globalization.CultureInfo.CurrentCulture)
            + " " + units[unit];
    }
}
