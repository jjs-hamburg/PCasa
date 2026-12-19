using System.Windows.Threading;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // Presentation of ONE committed catalog image, not a second catalog,
    // import queue or scheduler. All SQLite reads run inside the SAME
    // scheduler transfer package that committed the file. The WPF thread
    // receives only immutable source/target projection facts.
    private sealed record LiveGalleryCommit(
        int Tier,
        BrowseThumbnailIndexEntry Image,
        long? PreviousFolderId,
        long? ReplacedImageId,
        PhotoFolderSummary? PreviousFolder,
        PhotoFolderSummary TargetFolder,
        int CatalogImageCount,
        long CountSerial,
        bool FromScanner,bool Repaired,
        IReadOnlyList<BrowseThumbnailIndexEntry> DerivationSources);

    // Scanner publishes only a committed identity. The UI decides whether it
    // belongs to the currently selected photo folder; unrelated NAS progress
    // never rebuilds or moves the user's gallery.
    private void OnCatalogImageIndexed(string canonicalPath,long photoFolderId)
        => OnCatalogImageIndexedWithRepair(canonicalPath,photoFolderId,false);

    private void OnCatalogImageIndexedWithRepair(string canonicalPath,long photoFolderId,bool repaired)
    {
        if (Dispatcher.HasShutdownStarted) return;
        // Tree counters MUST update even when a scanner's gallery/index
        // publication is deferred to protect an interior viewport.
        QueueLiveFolderCountUpdate(photoFolderId);
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_browseInitialized || _folderManagerOpen ||
                _folderRemovalPending || _activeBrowseTier is not int tier)
                return;
            // A stable interior viewport never reflows for scanner images.
            // At either live edge, however, EVERY committed folder belongs
            // to the continuous gallery, not just the currently focused one.
            if (!repaired&&DeferScanGalleryPublication(photoFolderId)) return;
            // The focused folder is NOT a filter on scanner publication.
            // Every new committed photo uses the SAME indexed-image path:
            // reading the whole catalog for non-active folders on each scan
            // caused the gallery to remain static through long inventories.
            // Do not build a second publisher or prefetch remote originals.
            _ = InsertIndexedGalleryImageAsync(canonicalPath,photoFolderId,tier,repaired);
        }), DispatcherPriority.Background);
    }

    private async Task InsertIndexedGalleryImageAsync(
        string canonicalPath,long photoFolderId,int tier,bool repaired)
    {
        try
        {
            await _scheduler.RunAsync(
                $"gallery:committed-image:{Guid.NewGuid():N}",
                SchedulerPriority.Interactive,
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    var id = _imageCatalog.GetImageId(canonicalPath);
                    if (id is long imageId &&
                        _imageCatalog.GetImagePhotoFolderId(imageId) == photoFolderId)
                        PublishCommittedGalleryImage(tier, imageId, null,
                            fromScanner:true,repaired:repaired);
                    return true;
                }, workKind: SchedulerWorkKind.CatalogRead);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Gallery.LiveScannerCommit", ex);
        }
    }

    private void PublishCommittedGalleryImage(
        int? activeTier, long imageId, long? previousFolderId,
        long? replacedImageId = null,bool fromScanner=false,bool repaired=false,
        IReadOnlyList<long>? derivationSourceIds=null)
    {
        if (activeTier is not int tier) return;

        try
        {
            var countSerial=System.Threading.Volatile.Read(ref _liveFolderCountSerial);
            var image = _browseCacheRepository?.GetIndexEntry(tier, imageId);
            if (image is null) return; // An uncached file needs final import.

            var target = _imageCatalog.GetPhotoFolderSummary(image.PhotoFolderId);
            if (target is null) return;
            var source = previousFolderId is long previous &&
                previous != image.PhotoFolderId
                ? _imageCatalog.GetPhotoFolderSummary(previous) : null;

            var related=derivationSourceIds is {Count:>0}
                ?derivationSourceIds.Where(id=>id!=imageId).Distinct()
                    .Select(id=>_browseCacheRepository?.GetIndexEntry(tier,id))
                    .OfType<BrowseThumbnailIndexEntry>().ToArray()
                :Array.Empty<BrowseThumbnailIndexEntry>();
            var publication = new LiveGalleryCommit(tier, image,
                previousFolderId, replacedImageId, source, target,
                _imageCatalog.CountAll(),countSerial,fromScanner,repaired,related);
            if (Dispatcher.HasShutdownStarted) return;
            _ = Dispatcher.BeginInvoke(
                new Action(() => _ = ApplyCommittedGalleryImageAsync(publication)),
                DispatcherPriority.Normal);
        }
        catch (Exception ex)
        {
            // A display read cannot invalidate an already committed physical
            // move. The parent package always performs a final catalog refresh.
            PCasaDiagnostics.Write("Gallery.LiveCommit", ex);
        }
    }

    private async Task ApplyCommittedGalleryImageAsync(LiveGalleryCommit change)
    {
        if (!_browseInitialized || _browsePageCache is null ||
            _activeBrowseTier != change.Tier || Dispatcher.HasShutdownStarted)
            return;

        // Repair of an already visible import error is not an insertion.
        // Use the ordinary thumbnail replacement path without reopening
        // the original, preserving the existing ordering/viewport.
        if(change.Repaired&&_dragPublishedImages.TryGetValue(change.Image.ImageId,out var previousEntry)&&
            previousEntry.PhotoFolderId==change.Image.PhotoFolderId&&previousEntry.HasImportError&&
            !change.Image.HasImportError)
        {
            _browseRefreshRequests.Invalidate();
            // The final ordinary refresh owns any structural sort changes.
            _scanGalleryPublicationDeferred=true;
            try
            {
                await ApplyThumbnailReplacementsAsync(change.Tier,
                    new Dictionary<long,BrowseThumbnailIndexEntry>{{change.Image.ImageId,change.Image}},
                    new Dictionary<long,System.Windows.Media.Imaging.BitmapSource>());
            }
            catch(OperationCanceledException){}
            catch(Exception ex){PCasaDiagnostics.Write("Gallery.LiveRepair",ex);}
            return;
        }

        // An indexed image may have been fetched BEFORE scrolling began.
        // Guard the actual UI publication as well as the initial notification.
        // Scanner and progressive folder-copy insertions share the same
        // live-edge admission. Manual destructive moves/replacements still
        // publish immediately: their old images cannot remain actionable.
        if (change.FromScanner &&
            DeferScanGalleryPublication(change.Image.PhotoFolderId)) return;
        var liveEdge = change.FromScanner
            ? CurrentGalleryLiveEdge(change.Image.PhotoFolderId) : null;
        var followFolderStart = liveEdge is { AtStart: true };
        var followFolderEnd = !followFolderStart &&
            liveEdge is { AtEnd: true };
        var navigationVersion = _explicitGalleryNavigationVersion;

        // If a complete catalog refresh was concurrently reading SQLite,
        // its previously sampled folder list must not supersede this newer
        // committed image. The transfer package will perform a final refresh.
        _browseRefreshRequests.Invalidate();

        var updated = _browseIndex.ToList();
        var earlierIndex = updated.FindIndex(item =>
            item.ImageId == change.Image.ImageId);
        if (earlierIndex >= 0) updated.RemoveAt(earlierIndex);
        if (change.ReplacedImageId is long replaced &&
            replaced != change.Image.ImageId)
        {
            updated.RemoveAll(item => item.ImageId == replaced);
            _selectedImageIds.Remove(replaced);
            _dragSelectionPathCache.Remove(replaced);
        }

        // Keep ALL other photo folders and gallery thumbnails. Change only
        // the source/target summaries. An empty photo folder loses its gallery
        // section, not its physical directory or TreeView item.
        var folders = _photoFolders.ToDictionary(folder => folder.Id);
        if (change.PreviousFolderId is long oldId &&
            oldId != change.Image.PhotoFolderId)
        {
            if (change.PreviousFolder is { } previous)
                folders[oldId] = previous;
            else
                folders.Remove(oldId);
        }
        folders[change.TargetFolder.Id] = change.TargetFolder;
        _photoFolders = folders.Values.OrderBy(folder => folder.CanonicalPath,
            StringComparer.OrdinalIgnoreCase).ToArray();
        // A manual P0 transfer has newer source/target counts than any
        // previously queued scanner-only counter read. Do not let its
        // independent tree-only summaries overwrite this committed move.
        if(change.CountSerial==_liveFolderCountSerial)
        {
            _liveFolderCountSummaries.Remove(change.TargetFolder.Id);
            if (change.PreviousFolderId is long updatedSourceId)
                _liveFolderCountSummaries.Remove(updatedSourceId);
            _liveCatalogImageCount = null;
            _lastCatalogImageCount = change.CatalogImageCount;
            _liveFolderCountSerial++;
        }
        // The count-only consumer also sees other commits in these folders
        // which were deliberately not published in the stationary gallery.
        if(!change.FromScanner)
        {
            QueueLiveFolderCountUpdate(change.TargetFolder.Id);
            if(change.PreviousFolderId is long sourceId)
                QueueLiveFolderCountUpdate(sourceId);
        }

        if (!HasCatalogTreeFolder(change.TargetFolder.Id))
            ShowScannedPhotoFolder(new ScanProgress(0, 0, 0, 0, null,
                DiscoveredPhotoFolderId: change.TargetFolder.Id,
                DiscoveredPhotoFolderPath: change.TargetFolder.LocalPath));
        RefreshVisibleFolderCounts();

        // All gallery producers use exactly ONE comparator. A file moved
        // during a Size/Date/Dimensions sort must appear immediately at its
        // right ordinal within the target folder, not be inserted by name.
        // Binary search avoids a linear comparison scan over 500k photos.
        var treeOrder = CaptureGalleryFolderOrder();
        var chosen = CurrentGallerySort;
        if (_publishedGallerySort != chosen)
        {
            // Only needed if the user changed the sort while a file-transfer
            // package was running. Reconcile once, then all subsequent file
            // commits use inexpensive binary insertion.
            updated = GalleryFolderOrdering.Order(updated, treeOrder, chosen)
                .ToList();
            _publishedGallerySort = chosen;
        }
        var comparer = GalleryFolderOrdering.CreateComparer(treeOrder, chosen);
        var insertion = updated.BinarySearch(change.Image, comparer);
        if (insertion < 0) insertion = ~insertion;
        updated.Insert(insertion, change.Image);

        if(change.DerivationSources.Count>0)
        {
            var flags=change.DerivationSources.ToDictionary(entry=>entry.ImageId);
            for(int i=0;i<updated.Count;i++)
            {
                var old=updated[i];
                if(!flags.TryGetValue(old.ImageId,out var latest))continue;
                // Only the provenance flags belong to this receipt; never
                // overwrite a concurrently updated source path or thumbnail.
                var refreshed=old with {IsRawDeveloped=latest.IsRawDeveloped,
                    IsPanoramaSource=latest.IsPanoramaSource,IsPanoramaResult=latest.IsPanoramaResult};
                updated[i]=refreshed;
                _dragPublishedImages[old.ImageId]=refreshed;
            }
        }
        QueueGalleryAnchorRestore();
        _browseIndex = updated;
        _dragPublishedImages[change.Image.ImageId] = change.Image;
        _dragPublishedFolders[change.TargetFolder.Id] =
            change.TargetFolder.LocalPath;
        if (change.ReplacedImageId is long replacedId)
            _dragPublishedImages.Remove(replacedId);
        _dragSelectionPathCache.Remove(change.Image.ImageId);
        try
        {
            // One established presentation path owns all search modes,
            // inversion, surface pages and folder visibility. A transfer
            // must never maintain an independent filtered-gallery state.
            await ApplyTagFilterAsync();
            UpdateGalleryFolderVisibility(preserveGalleryAnchor: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Gallery.LiveProjection", ex);
        }
        finally
        {
            RestorePendingGalleryAnchor();
            if (navigationVersion == _explicitGalleryNavigationVersion &&
                (followFolderStart || followFolderEnd))
                FollowGalleryFolderEdge(change.Image.PhotoFolderId,
                    followFolderStart, followFolderStart
                        ? liveEdge!.Value.StartScreenY
                        : liveEdge!.Value.EndScreenY);
        }
    }
}
