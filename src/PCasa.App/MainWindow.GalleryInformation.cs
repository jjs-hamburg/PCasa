using System.Windows;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private CancellationTokenSource? _galleryInformationCancellation;
    private long _galleryInformationRevision;
    private sealed record GalleryTotals(IReadOnlyList<BrowseThumbnailIndexEntry> Index,
        Dictionary<long,(int Count,long Bytes)> Folders,
        Dictionary<long,(long FolderId,long Bytes)> Images);
    private sealed record LiveFolderGalleryTotal(int Count,long Bytes,Dictionary<long,long> ImageBytes);
    private sealed record LiveGalleryCountRequest(IReadOnlyList<BrowseThumbnailIndexEntry> Baseline,
        int FilterVersion,long CountSerial,long[] FolderIds,
        IReadOnlyList<BrowseThumbnailIndexEntry> Entries,IReadOnlyList<PhotoFolderSummary> Folders);
    private sealed record LiveGalleryCounts(IReadOnlyList<BrowseThumbnailIndexEntry> Baseline,int FilterVersion,
        IReadOnlyDictionary<long,LiveFolderGalleryTotal> Folders);

    private GalleryTotals? _galleryTotals;
    private LiveGalleryCounts? _liveGalleryCounts;

    private bool LiveGalleryCountsCurrent => _liveGalleryCounts is { } live &&
        ReferenceEquals(live.Baseline,_displayedBrowseIndex) && live.FilterVersion==_tagSearchVersion;

    private async Task<bool> PublishLiveGalleryCountsAsync(LiveGalleryCountRequest request,
        IReadOnlyList<BrowseThumbnailIndexEntry> matching,CancellationToken token)
    {
        var replacements=await Task.Run(()=>
        {
            // Empty/removed folders must replace their old count with zero.
            var folders=request.FolderIds.ToDictionary(id=>id,_=>new LiveFolderGalleryTotal(0,0,new()));
            foreach(var group in matching.GroupBy(entry=>entry.PhotoFolderId))
            {
                token.ThrowIfCancellationRequested();
                var bytes=group.ToDictionary(entry=>entry.ImageId,entry=>Math.Max(0L,entry.FileSize));
                folders[group.Key]=new(bytes.Count,bytes.Values.Sum(),bytes);
            }
            return folders;
        },token);
        if(_shutdownStarted||request.FilterVersion!=_tagSearchVersion||
            request.CountSerial!=_liveFolderCountSerial||
            !ReferenceEquals(request.Baseline,_displayedBrowseIndex))return false;
        var combined=LiveGalleryCountsCurrent
            ? _liveGalleryCounts!.Folders.ToDictionary(pair=>pair.Key,pair=>pair.Value)
            : new Dictionary<long,LiveFolderGalleryTotal>();
        foreach(var (id,total) in replacements)combined[id]=total;
        _liveGalleryCounts=new(request.Baseline,request.FilterVersion,combined);
        UpdateGalleryInformation();
        return true;
    }

    // One cached aggregate over the displayed filter projection. Only the
    // already-committed changes in affected folders override this aggregate;
    // no second rendered image index, no preview decoding or source access.
    private async void UpdateGalleryInformation()
    {
        if (SelectionText is null || BrowseSurface is null || Dispatcher.HasShutdownStarted) return;
        var revision = ++_galleryInformationRevision;
        _galleryInformationCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _galleryInformationCancellation = cancellation;
        var token = cancellation.Token;
        var index = _displayedBrowseIndex;
        var live=LiveGalleryCountsCurrent?_liveGalleryCounts:null;
        var hidden=live is null?BrowseSurface.HiddenFolderIds:GetEffectiveGalleryHiddenFolderIds();
        int? reviewTotal=_manualFaceReviewImages?.Count;
        var selected = (reviewTotal.HasValue?_manualPhotoSelection:_selectedImageIds).ToHashSet();
        try
        {
            var totals=_galleryTotals;
            var computed = await Task.Run(() =>
            {
                var snapshot=totals;
                if(snapshot is null||!ReferenceEquals(snapshot.Index,index))
                {
                    var folders=new Dictionary<long,(int Count,long Bytes)>();
                    var images=new Dictionary<long,(long FolderId,long Bytes)>(index.Count);
                    foreach(var entry in index)
                    {
                        token.ThrowIfCancellationRequested();
                        var size=Math.Max(0L,entry.FileSize);
                        if(!images.TryAdd(entry.ImageId,(entry.PhotoFolderId,size)))continue;
                        var previous=folders.GetValueOrDefault(entry.PhotoFolderId);
                        folders[entry.PhotoFolderId]=(previous.Count+1,previous.Bytes+size);
                    }
                    snapshot=new GalleryTotals(index,folders,images);
                }
                int visible=0;long visibleBytes=0;
                foreach(var (folder,total) in snapshot.Folders)
                {
                    token.ThrowIfCancellationRequested();
                    if(hidden.Contains(folder)||live?.Folders.ContainsKey(folder)==true)continue;
                    visible+=total.Count;visibleBytes+=total.Bytes;
                }
                if(live is not null)
                    foreach(var (folder,total) in live.Folders)
                    {
                        token.ThrowIfCancellationRequested();
                        if(hidden.Contains(folder))continue;
                        visible+=total.Count;visibleBytes+=total.Bytes;
                    }
                int chosen=0;long chosenBytes=0;
                foreach(var id in selected)
                {
                    token.ThrowIfCancellationRequested();
                    if(!snapshot.Images.TryGetValue(id,out var item)||hidden.Contains(item.FolderId))continue;
                    var size=item.Bytes;
                    if(live is not null&&live.Folders.TryGetValue(item.FolderId,out var latest)&&
                        !latest.ImageBytes.TryGetValue(id,out size))continue;
                    chosen++;chosenBytes+=size;
                }
                return (snapshot,visible,chosen,bytes:chosen>0?chosenBytes:visibleBytes);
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
