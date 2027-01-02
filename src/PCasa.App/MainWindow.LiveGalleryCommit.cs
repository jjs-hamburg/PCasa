using System.Windows.Threading;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // One targeted publication for committed image identities. The catalog
    // remains authoritative; a missing packed tier is NOT a missing image.
    private readonly SemaphoreSlim _committedGalleryGate=new(1,1);
    private readonly Dictionary<long,long> _galleryCopySources=new();
    private readonly HashSet<long> _progressiveGalleryIds=new();
    private readonly Dictionary<long,long> _progressiveGalleryCopies=new();
    private bool _progressiveGalleryPublishing;

    private void OnCatalogImageIndexed(string canonicalPath,long photoFolderId)
        => OnCatalogImageIndexedWithRepair(canonicalPath,photoFolderId,false);

    private void OnCatalogImageIndexedWithRepair(string canonicalPath,long photoFolderId,bool repaired)
        => QueueLiveFolderCountUpdate(photoFolderId);

    private void PublishCommittedGalleryImage(
        int? activeTier,long imageId,long? previousFolderId,
        long? replacedImageId=null,IReadOnlyList<long>? derivationSourceIds=null,bool onlyFocusedFolder=false,long? copySourceId=null)
    {
        if(activeTier is null||Dispatcher.HasShutdownStarted)return;
        // A progressive operation may update an unrelated folder thousands
        // of times. Its final committed identities are reconciled in bulk.
        long? target=null;
        if(onlyFocusedFolder)
        {
            try{target=_imageCatalog.GetImagePhotoFolderId(imageId);}
            catch(Exception ex){PCasaDiagnostics.Write("Gallery.LiveCommit",ex);return;}
        }
        var ids=new[]{imageId}.Concat(replacedImageId is long replaced?new[]{replaced}:Array.Empty<long>())
            .Concat(derivationSourceIds??Array.Empty<long>()).Distinct().ToArray();
        _=Dispatcher.BeginInvoke(new Action(async () =>
        {
            if(_shutdownStarted)return;
            if(onlyFocusedFolder&&(_activePhotoFolderId is not long active||
                active!=previousFolderId&&active!=target))return;
            _progressiveGalleryIds.UnionWith(ids);
            if(copySourceId is long source)_progressiveGalleryCopies[imageId]=source;
            if(_progressiveGalleryPublishing)return;
            _progressiveGalleryPublishing=true;
            try
            {
                while(_progressiveGalleryIds.Count>0&&!_shutdownStarted)
                {
                    var pending=_progressiveGalleryIds.ToArray();
                    var copies=new Dictionary<long,long>(_progressiveGalleryCopies);
                    _progressiveGalleryIds.Clear();
                    _progressiveGalleryCopies.Clear();
                    await RefreshCommittedGalleryImagesAsync(pending,copies);
                }
            }
            catch(Exception ex){PCasaDiagnostics.Write("Gallery.LiveCommit",ex);}
            finally{_progressiveGalleryPublishing=false;}
        }),DispatcherPriority.Normal);
    }

    private async Task RefreshCommittedGalleryImagesAsync(IEnumerable<long> imageIds,
        IReadOnlyDictionary<long,long>? copySources=null,
        IReadOnlyDictionary<long,long>? verifiedPreviewCopies=null)
    {
        var ids=imageIds.Distinct().ToHashSet();
        if(ids.Count==0||_shutdownStarted||Dispatcher.HasShutdownStarted)return;
        foreach(var id in ids)_viewerOriginalCache.Invalidate(id);
        await _committedGalleryGate.WaitAsync();
        try
        {
            if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
            if(!_browseInitialized||_browseCacheRepository is not { } repository||
                _browsePageCache is null||_activeBrowseTier is not int)
                return; // startup's authoritative publication owns this case
            while(!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
            {
                if(_activeBrowseTier is not int tier)return;
                var countSerial=_liveFolderCountSerial;
                var baseline=_browseIndex;
                var sort=CurrentGallerySort;
                var order=CaptureGalleryFolderOrder();
                var snapshot=await _galleryCatalogReader.ReadAsync(token=>
                {
                    var rows=repository.GetPresentationEntries(tier,ids,token,orderByPath:false);
                    var affected=baseline.Where(image=>ids.Contains(image.ImageId)).Select(image=>image.PhotoFolderId)
                        .Concat(rows.Select(image=>image.PhotoFolderId)).Distinct().ToArray();
                    var folders=affected.ToDictionary(id=>id,id=>_imageCatalog.GetPhotoFolderSummary(id));
                    var merged=GalleryFolderOrdering.MergeCommitted(baseline,ids,rows,order,sort);
                    return (Rows:rows,Folders:folders,Index:merged,Count:_imageCatalog.CountAll());
                });
                if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
                if(_activeBrowseTier!=tier||!ReferenceEquals(baseline,_browseIndex)||sort!=CurrentGallerySort)
                    continue; // a newer projection won; reread only these identities
                var currentOrder=CaptureGalleryFolderOrder();
                if(!CanReuseReadOrdering(order,currentOrder,sort,CurrentGallerySort))continue;
                _browseRefreshRequests.Invalidate();
                QueueGalleryAnchorRestore();
                _browseIndex=snapshot.Index;
                _publishedGallerySort=sort;
                var folders=_photoFolders.ToDictionary(folder=>folder.Id);
                foreach(var (folderId,folder) in snapshot.Folders)
                {
                    if(folder is null)
                    {
                        folders.Remove(folderId);
                        _dragPublishedFolders.Remove(folderId);
                    }
                    else
                    {
                        folders[folderId]=folder;
                        _dragPublishedFolders[folderId]=folder.LocalPath;
                    }
                    _liveFolderCountSummaries.Remove(folderId);
                    // The scanner already owns its count notifications. Do not
                    // enqueue an additional folder projection for this commit.
                }
                _photoFolders=folders.Values.OrderBy(folder=>folder.CanonicalPath,StringComparer.OrdinalIgnoreCase).ToArray();
                if(countSerial==_liveFolderCountSerial)
                {
                    _lastCatalogImageCount=snapshot.Count;
                    _liveCatalogImageCount=null;
                    _liveFolderCountSerial++;
                }
                var present=snapshot.Rows.Select(row=>row.ImageId).ToHashSet();
                foreach(var id in ids)
                {
                    _dragPublishedImages.Remove(id);
                    _dragSelectionPathCache.Remove(id);
                    if(!present.Contains(id))
                    {
                        _selectedImageIds.Remove(id);
                        _galleryCopySources.Remove(id);
                    }
                }
                foreach(var row in snapshot.Rows)_dragPublishedImages[row.ImageId]=row;
                if(copySources is not null)
                    foreach(var (copy,source) in copySources)
                    {
                        if(copy==source||!present.Contains(copy))continue;
                        if(_galleryCopySources.Count>=128&&!_galleryCopySources.ContainsKey(copy))
                            _galleryCopySources.Remove(_galleryCopySources.Keys.First());
                        _galleryCopySources[copy]=source;
                    }
                foreach(var folder in snapshot.Folders.Values.OfType<PhotoFolderSummary>())
                    if(!HasCatalogTreeFolder(folder.Id))
                        ShowScannedPhotoFolder(new ScanProgress(0,0,0,0,null,
                            DiscoveredPhotoFolderId:folder.Id,DiscoveredPhotoFolderPath:folder.LocalPath));
                // Discovery can change tree order. Use the same comparator
                // before making the changed index visible to any filter.
                var finalOrder=CaptureGalleryFolderOrder();
                if(!CanReuseReadOrdering(order,finalOrder,sort,sort))
                {
                    var ordered=GalleryFolderOrdering.Order(_browseIndex,finalOrder,sort);
                    _browseIndex=ordered;
                }
                if(_selectedImageIds.Count==0)_gallerySelection.Reset();
                RefreshVisibleFolderCounts();
                var applied=await ApplyBackgroundTagFilterAsync();
                if(applied&&verifiedPreviewCopies is not null&&_browsePageCache is { } cache)
                    foreach(var (copy,source) in verifiedPreviewCopies)
                        cache.ReuseVerifiedCopyPreview(source,copy);
                UpdateGalleryFolderVisibility(preserveGalleryAnchor:false);
                RestorePendingGalleryAnchor();
                PCasaDiagnostics.WriteMessage("Gallery.CommittedDelta",
                    $"Requested={ids.Count}; Present={snapshot.Rows.Count}; Folders={snapshot.Folders.Count}; Catalog={snapshot.Count}");
                return;
            }
        }
        catch(OperationCanceledException) when(_shutdownStarted||Dispatcher.HasShutdownStarted){}
        catch(Exception ex)
        {
            // Exceptional recovery only. No routine image mutation waits for
            // or requests a global gallery-index read.
            PCasaDiagnostics.Write("Gallery.CommittedDelta",ex);
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
                await RefreshBrowseGalleryAsync(forceIndexReload:true,warmViewport:false);
        }
        finally{_committedGalleryGate.Release();}
    }
}
