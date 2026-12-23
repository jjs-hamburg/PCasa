using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PCasa.App.Controls;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private const int StartupViewportLimit = 1024;
    private sealed record StartupViewportReference(long ImageId, long FolderId,
        string FolderPath, string FileName);
    private sealed record StartupViewportData(IReadOnlyList<BrowseThumbnailIndexEntry> Rows,
        IReadOnlyList<PhotoFolderSummary> Folders);
    private ScrollViewer? _startupViewportScroller;
    private BrowseThumbnailPageCache? _startupViewportPages;

    private bool CanPresentStartupViewport(long navigationVersion, bool explicitFolder) =>
        !_shutdownStarted && !Dispatcher.HasShutdownStarted && !_startupGalleryPublished &&
        _explicitGalleryNavigationVersion == navigationVersion &&
        (explicitFolder || _appearance.RestoreGalleryPosition) && CurrentGallerySearch.Length == 0 &&
        !DateFilterActive && !AttributeFilterActive && !_peopleWorkspace &&
        _manualFaceReviewImages is null && _virtualFavoriteFolder is null;

    private void SaveStartupViewportReferences()
    {
        // Filtered views are not necessarily restored on the next launch.
        // Never show their membership as if it were the ordinary gallery.
        _appearance.StartupViewport = [];
        if (CurrentGallerySearch.Length != 0 || DateFilterActive || AttributeFilterActive ||
            _peopleWorkspace || _manualFaceReviewImages is not null ||
            _virtualFavoriteFolder is not null || _gpsAreaFilterIds is not null)
            return;
        var rows = BrowseSurface.CaptureStartupViewport(StartupViewportLimit);
        if (_appearance.LastVisibleImageId is not long anchor ||
            !rows.Any(row => row.ImageId == anchor)) return;
        var folders = _photoFolders.ToDictionary(folder => folder.Id);
        if (rows.Any(row => !folders.ContainsKey(row.PhotoFolderId))) return;
        _appearance.StartupViewport = rows.Select(row => new StartupViewportReference(
            row.ImageId, row.PhotoFolderId, folders[row.PhotoFolderId].CanonicalPath,
            row.FileName)).ToArray();
    }

    private async Task PresentStartupViewportAsync(long? folderId = null, long navigationVersion = 0)
    {
        bool explicitFolder = folderId.HasValue;
        bool Current() => CanPresentStartupViewport(navigationVersion, explicitFolder);
        if (!Current() || (!explicitFolder && _appearance.LastVisibleImageId is null) ||
            _browseCacheRepository is not { } repository ||
            _browseProfileRepository is not { } profile) return;
        long anchor = _appearance.LastVisibleImageId ?? 0;
        var references = _appearance.StartupViewport;
        if (!explicitFolder && (references is { Length: 0 } ||
            references is { Length: > StartupViewportLimit })) return;
        var relativeY = explicitFolder ? 0 : _appearance.LastVisibleImageRelativeY;
        var anchorPath = _appearance.LastFolderCanonicalPath;
        try
        {
            var tier = profile.Get().LargestTier;
            var sort = CurrentGallerySort;
            var selected = !explicitFolder && _appearance.LastFocusedImageWasSoleSelection
                ? _appearance.LastFocusedImageId : null;
            // Foreground read slot, independent of the persistent scheduler
            // and of network availability. Re-read only current local catalog
            // records; never trust an old cached pack offset or a recycled ID.
            var data = await _galleryCatalogReader.ReadAsync(token =>
            {
                if (folderId is long requested)
                {
                    if (_imageCatalog.GetPhotoFolderSummary(requested) is not { } folder)
                        return (StartupViewportData?)null;
                    var orderedFolder = GalleryFolderOrdering.Order(
                        repository.GetGalleryProjectionForFolders(tier,new[]{requested},token),
                        new Dictionary<long,int>{{requested,0}},sort);
                    return new StartupViewportData(orderedFolder.Take(StartupViewportLimit)
                        .ToArray(),new[]{folder});
                }
                if (references is not null)
                {
                    if (references.Select(item => item.ImageId).Distinct().Count() != references.Length)
                        return (StartupViewportData?)null;
                    var byId = repository.GetPresentationEntries(tier,
                        references.Select(item => item.ImageId).ToArray(), token, orderByPath: false)
                        .ToDictionary(item => item.ImageId);
                    var folders = references.Select(item => item.FolderId).Distinct()
                        .Select(id => _imageCatalog.GetPhotoFolderSummary(id))
                        .OfType<PhotoFolderSummary>().ToDictionary(folder => folder.Id);
                    foreach (var item in references)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!byId.TryGetValue(item.ImageId, out var row) ||
                            row.PhotoFolderId != item.FolderId || row.FileName != item.FileName ||
                            !folders.TryGetValue(item.FolderId, out var folder) ||
                            !string.Equals(folder.CanonicalPath, item.FolderPath,
                                StringComparison.OrdinalIgnoreCase)) return null;
                    }
                    return new StartupViewportData(references.Select(item => byId[item.ImageId])
                        .ToArray(), folders.Values.ToArray());
                }

                // Upgrade from an older version: the saved image anchor is
                // already available. Use a single folder, never a global scan.
                var entry = repository.GetPresentationEntries(tier, new[] { anchor }, token, orderByPath: false)
                    .FirstOrDefault();
                if (entry is null || _imageCatalog.GetPhotoFolderSummary(entry.PhotoFolderId)
                    is not { } anchorFolder || string.IsNullOrEmpty(anchorPath) ||
                    !string.Equals(anchorFolder.CanonicalPath, anchorPath,
                        StringComparison.OrdinalIgnoreCase)) return null;
                // Unusually large folders must not compete with the full
                // startup projection merely to create an upgrade preview.
                if (anchorFolder.ImageCount > 8192) return null;
                var ordered = GalleryFolderOrdering.Order(
                    repository.GetGalleryProjectionForFolders(tier,
                        new[] { anchorFolder.Id }, token),
                    new Dictionary<long, int> { [anchorFolder.Id] = 0 }, sort);
                var index = GallerySelection.Find(ordered, anchor);
                if (index < 0) return null;
                return new StartupViewportData(ordered.Skip(index).Take(StartupViewportLimit)
                    .ToArray(), new[] { anchorFolder });
            }, isCurrent: () => Interlocked.Read(ref _explicitGalleryNavigationVersion) == navigationVersion, cancellationToken: _startupIndexCancellation.Token);
            if (data is null || !Current() || data.Rows.Count == 0 ||
                (!explicitFolder && !data.Rows.Any(row => row.ImageId == anchor)) ||
                BrowseScrollViewer.Parent is not Grid parent) return;

            // A short-lived VIEW of existing packed thumbnails, not a second
            // disk cache. The normal gallery remains untouched and invisible
            // until the full projection has restored its actual anchor.
            RemoveStartupViewport();
            var surface = BrowseSurface.CreateStartupPreview();
            surface.SetThumbnailWidth(_appearance.ThumbnailWidth);
            surface.DeferViewportPageRequests(true);
            var pages = new BrowseThumbnailPageCache(locations: repository);
            _startupViewportPages = pages;
            pages.SetIndex(data.Rows);
            surface.SetData(data.Rows, data.Folders, pages);
            if (selected is long selectedId) surface.SetSelection(new HashSet<long> { selectedId });
            var scroller = new ScrollViewer
            {
                Content = surface,
                Background = BrowseScrollViewer.Background,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                CanContentScroll = false, IsHitTestVisible = false, Focusable = false,
                Opacity = 0
            };
            scroller.ScrollChanged += (_, _) => surface.SetViewport(scroller.VerticalOffset,
                Math.Max(1, scroller.ViewportHeight));
            _startupViewportScroller = scroller;
            Grid.SetRow(scroller, Grid.GetRow(BrowseScrollViewer));
            Grid.SetColumn(scroller, Grid.GetColumn(BrowseScrollViewer));
            Panel.SetZIndex(scroller, 1);
            parent.Children.Add(scroller);
            scroller.UpdateLayout();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            if (!Current() || surface.ActualWidth <= 0 ||
                scroller.ViewportHeight <= 0) return;
            double? target = explicitFolder ? 0d : surface.GetImageAnchorOffset(anchor, relativeY);
            if (target is not double offset) return;
            // A bounded tail may end before the real catalog does. Keep the
            // exact anchor rather than letting ScrollViewer clamp it upward.
            surface.MinHeight = Math.Max(0, offset) + scroller.ViewportHeight;
            scroller.ScrollToVerticalOffset(Math.Max(0, offset));
            scroller.UpdateLayout();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            if (!Current()) return;
            surface.SetViewport(scroller.VerticalOffset, Math.Max(1, scroller.ViewportHeight));
            // No full-index wait. The very same page reader decodes local
            // visible packs, and continues painting if the warm is slow.
            var warm = surface.WarmVisibleAsync(_startupIndexCancellation.Token);
            try { await warm.WaitAsync(TimeSpan.FromMilliseconds(350)); }
            catch (TimeoutException) { }
            if (!Current()) return;
            surface.RefreshDecodedRows();
            scroller.Opacity = 1;
            surface.DeferViewportPageRequests(false);
            LogStartupStage(explicitFolder ? $"clicked-folder-preview-ready: {folderId}" : "cached-viewport-preview-ready");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Gallery.StartupViewport", ex); }
        finally
        {
            if (_explicitGalleryNavigationVersion == navigationVersion &&
                (_startupViewportScroller is not { Opacity: 1 } || !Current()))
                RemoveStartupViewport();
        }
    }

    private void RemoveStartupViewport()
    {
        var scroller = _startupViewportScroller;
        _startupViewportScroller = null;
        if (scroller?.Parent is Panel parent) parent.Children.Remove(scroller);
        _startupViewportPages?.Dispose();
        _startupViewportPages = null;
    }
}

