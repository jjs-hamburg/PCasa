using System.Collections.Concurrent;
using System.Windows.Threading;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // Catalog COUNTS are a tiny, independent read-only projection. A scanner
    // may defer the 500k-photo gallery index to preserve the user's viewport;
    // that must never freeze the numbers shown beside the folder names.
    private readonly HashSet<long> _pendingFolderCountIds = new();
    private readonly ConcurrentDictionary<long, byte> _incomingFolderCountIds = new();
    private int _folderCountDispatchQueued;
    private readonly Dictionary<long, PhotoFolderSummary?> _liveFolderCountSummaries = new();
    private DispatcherTimer? _folderCountRefreshTimer;
    private bool _folderCountRefreshRunning;
    private int? _liveCatalogImageCount;
    // A full gallery read can span a scanner count publication. Its earlier
    // snapshot must not erase newer tree counters when it finally completes.
    private long _liveFolderCountSerial;

    // Only the IDs of folders changed since the last complete projection.
    // Coalesce counter-only work with the existing count timer.
    private readonly HashSet<long> _liveGalleryDirtyFolders = new();
    private bool _liveGalleryCountRefreshRequested;

    private IReadOnlyList<PhotoFolderSummary> CurrentCountFolders()
    {
        if(_liveFolderCountSummaries.Count==0)return _photoFolders;
        var folders=_photoFolders.ToDictionary(folder=>folder.Id);
        foreach(var (id,latest) in _liveFolderCountSummaries)
            if(latest is null)folders.Remove(id);else folders[id]=latest;
        return folders.Values.ToArray();
    }

    private void RequestLiveGalleryCountRefresh()
    {
        if(_liveGalleryDirtyFolders.Count==0||_shutdownStarted||IsDuplicateAttribute(CurrentAttributeFilter))return;
        _liveGalleryCountRefreshRequested=true;
        _folderCountRefreshTimer??=CreateFolderCountRefreshTimer();
        if(!_folderCountRefreshTimer.IsEnabled)_folderCountRefreshTimer.Start();
    }

    private void ResetLiveGalleryCounts()
    {
        _liveGalleryDirtyFolders.Clear();
        _liveGalleryCountRefreshRequested=false;
        _liveGalleryCounts=null;
    }

    private async Task RefreshLiveGalleryInformationAsync(IReadOnlyCollection<long> changed)
    {
        if(IsDuplicateAttribute(CurrentAttributeFilter)||_liveGalleryDirtyFolders.Count==0||_activeBrowseTier is not int tier||
            _browseCacheRepository is not { } repository)return;
        var ids=LiveGalleryCountsCurrent && changed.Count>0
            ? changed.Where(_liveGalleryDirtyFolders.Contains).Distinct().ToArray()
            : _liveGalleryDirtyFolders.ToArray();
        if(ids.Length==0)return;
        var baseline=_displayedBrowseIndex;
        var filterVersion=_tagSearchVersion;
        var serial=_liveFolderCountSerial;
        var folders=CurrentCountFolders();
        var entries=await _galleryCatalogReader.ReadAsync(token=>
            repository.GetGalleryProjectionForFolders(tier,ids,token));
        if(_shutdownStarted)return;
        var request=new LiveGalleryCountRequest(baseline,filterVersion,serial,ids,entries,folders);
        if(!await ApplyTagFilterCoreAsync(false,default,false,null,request))
            RequestLiveGalleryCountRefresh();
    }

    private void QueueLiveFolderCountUpdate(long photoFolderId)
    {
        if (photoFolderId <= 0 || Dispatcher.HasShutdownStarted) return;
        _incomingFolderCountIds[photoFolderId] = 0;
        // One dispatcher callback per notification BURST, not per image.
        // A 500k-photo scan must not inject 500k extra WPF UI callbacks.
        if (System.Threading.Interlocked.Exchange(
                ref _folderCountDispatchQueued, 1) != 0) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            System.Threading.Volatile.Write(ref _folderCountDispatchQueued, 0);
            if (!_browseInitialized || _shutdownStarted) return;
            foreach (var id in _incomingFolderCountIds.Keys)
                if (_incomingFolderCountIds.TryRemove(id, out _))
                {
                    _pendingFolderCountIds.Add(id);
                    _scanGalleryDirtyFolders.Add(id);
                    _scanGalleryPublicationDeferred=true;
                }
            PublishDeferredScanGallery();
            if (_pendingFolderCountIds.Count == 0) return;
            _folderCountRefreshTimer ??= CreateFolderCountRefreshTimer();
            if (!_folderCountRefreshTimer.IsEnabled)
                _folderCountRefreshTimer.Start();
        }), DispatcherPriority.Background);
    }

    private DispatcherTimer CreateFolderCountRefreshTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        timer.Tick += FolderCountRefreshTimer_Tick;
        return timer;
    }

    private async void FolderCountRefreshTimer_Tick(object? sender, EventArgs e)
    {
        _folderCountRefreshTimer?.Stop();
        if (_folderCountRefreshRunning || (_pendingFolderCountIds.Count == 0&&!_liveGalleryCountRefreshRequested))
        {
            if (_pendingFolderCountIds.Count != 0||_liveGalleryCountRefreshRequested)
                _folderCountRefreshTimer?.Start();
            return;
        }
        var ids = _pendingFolderCountIds.ToArray();
        _pendingFolderCountIds.Clear();
        _liveGalleryCountRefreshRequested=false;
        _folderCountRefreshRunning = true;
        try
        {
            // The same bounded foreground catalog reader as the gallery.
            // The read never opens NAS photos or waits on P3/P4 scanning.
            if(ids.Length>0)
            {
                var serial=_liveFolderCountSerial;
                var result = await _galleryCatalogReader.ReadAsync(token =>
                {
                    var counts = new Dictionary<long, PhotoFolderSummary?>(ids.Length);
                    foreach (var id in ids)
                    {
                        token.ThrowIfCancellationRequested();
                        counts[id] = _imageCatalog.GetPhotoFolderSummary(id);
                    }
                    token.ThrowIfCancellationRequested();
                    return (Folders: counts, Total: _imageCatalog.CountAll());
                });
                if (Dispatcher.HasShutdownStarted || _shutdownStarted) return;
                if(serial!=_liveFolderCountSerial)
                {
                    foreach(var id in ids)_pendingFolderCountIds.Add(id);
                    return;
                }
                _liveGalleryDirtyFolders.UnionWith(ids);
                ApplyLiveFolderCounts(result.Folders, result.Total);
                _=RefreshVirtualCountsAsync();
                // The count snapshot establishes whether a dirty ID is a new section.
                PublishDeferredScanGallery();
            }
            await RefreshLiveGalleryInformationAsync(ids);
        }
        catch (OperationCanceledException)
        {
            foreach(var id in ids)_pendingFolderCountIds.Add(id);
            RequestLiveGalleryCountRefresh();
        }
        catch (Exception ex)
        {
            // Do not lose a committed folder notification on a busy database
            // or a transient foreground read failure.
            foreach (var id in ids) _pendingFolderCountIds.Add(id);
            RequestLiveGalleryCountRefresh();
            PCasaDiagnostics.Write("Gallery.LiveFolderCounts", ex);
        }
        finally
        {
            _folderCountRefreshRunning = false;
            if ((_pendingFolderCountIds.Count > 0||_liveGalleryCountRefreshRequested) &&
                !Dispatcher.HasShutdownStarted && !_shutdownStarted)
                _folderCountRefreshTimer?.Start();
        }
    }
}
