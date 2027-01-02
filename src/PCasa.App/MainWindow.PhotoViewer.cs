using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Media.Imaging;
using PCasa.App.Controls;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private bool _viewerOpen;
    // GPS filmstrip owns the gallery's selection projection. Entering the
    // ordinary viewer temporarily singles out one picture; restore the
    // original gallery selection upon leaving so the GPS strip never shrinks.
    private long[]? _gpsSelectionBeforeViewer;
    private long[]? _peopleSelectionBeforeViewer;
    private IReadOnlyDictionary<long,FacePersonFilter.Bounds[]>? _viewerFaceReviewBounds;
    private (long ImageId,string Tag)? _viewerPersonFocus;
    private FacePersonFilter.Bounds[] _viewerPersonBounds=[];
    private long _viewerPersonFocusVersion;
    private const string ViewerFaceOverlayTag="face-review-viewer-overlay";

    private int _viewerCurrentIndex = -1;
    private int _viewerNavigationDirection = 1;
    private PhotoSequence? _viewerSequence;
    private readonly PhotoViewerSettings _viewerSettings;
    private double _viewerOpeningScrollOffset;
    // Preserve the IMAGE identities of the pre-viewer gallery position/focus.
    // Background imports may insert rows and make the old pixel offset stale.
    private (long ImageId, double RelativeY, long SectionId)? _viewerOpeningGalleryAnchor;
    private long? _viewerOpeningFocusedImageId;
    private CancellationTokenSource? _viewerDecodeCancellation;
    private int _viewerImageRequest;
    private bool _viewerHasOriginal;
    private long? _viewerPendingOriginalImageId;
    private int _viewerPendingOriginalPixels;
    private Window? _viewerFullscreenWindow;
    private Image? _viewerFullscreenImage;
    private ScrollViewer? _viewerFullscreenScroller;
    private Grid? _viewerFullscreenCanvas;
    private PhotoZoomNavigator? _viewerFullscreenNavigator;
    private UIElement? _viewerPanSurface;
    private Point _viewerPanStart;
    private bool _viewerDragMoved;
    private DispatcherTimer? _viewerSingleClickTimer;
    private double _viewerPanOffsetX;
    private double _viewerPanOffsetY;
    private (double X, double Y)? _viewerPendingImageCenter;
    private long _viewerNavigatorImageId = -1;
    private bool _viewerNavigatorWired;
    private readonly ViewerOriginalCache _viewerOriginalCache = new();
    private readonly ViewerNavigationPace _viewerNavigationPace = new();
    private PhotoViewerImageInfo? _viewerImageInfo;
    private bool _viewerFitToScreen = true;
    private double _viewerZoomPercent = 100;
    private bool _viewerUpdatingZoomControls;
    private long _viewerSuppressMouseUntil;
    private int _viewerZoomLayoutVersion;
    private CancellationTokenSource? _viewerZoomCancellation;

    private void BrowseSurface_ImageOpened(
        object? sender,
        BrowseImageClickedEventArgs e)
    {
        // A slow thumbnail/cache rebuild must not disable double-click
        // opening when the already-published gallery index is available.
        // The viewer uses its independent read lanes and can show thumbnails
        // while background catalog work continues.
        if (_viewerOpen || _displayedBrowseIndex.Count == 0)
            return;

        // Videos share the gallery index but have their own read-only player.
        // Do not enter the photo viewer or activate crop/edit controls.
        var openedSection = IntegratedVirtualGallery ? e.SectionId ?? CurrentVirtualGallerySection : null;
        var openedPosition = GallerySelection.Find(_displayedBrowseIndex, e.ImageId, openedSection);
        var openedEntry = openedPosition >= 0 ? _displayedBrowseIndex[openedPosition] : null;
        if (openedEntry is not null && VideoFormats.IsVideo(openedEntry.FileName))
        {
            var item = new PCasa.App.Data.ImageViewerRepository(_database).Get(e.ImageId);
            if (item is not null)
                new VideoPlayerWindow(item.LocalPath) { Owner = this }.Show();
            return;
        }

        // Capture the SAME gallery projection as on screen, including search,
        // sorting and collapsed-folder visibility. No second tree traversal.
        _viewerSequence = PhotoSequence.Create(_displayedBrowseIndex,
            BrowseSurface.HiddenFolderIds, e.ImageId, FaceReviewActive||_manualFaceReviewImages is not null?PhotoSequenceScope.Gallery:_viewerSettings.SequenceScope,openedSection);
        var index = _viewerSequence.IndexOfImage(e.ImageId);
        if (index < 0)
        {
            _viewerSequence = null;
            return;
        }

        _peopleSelectionBeforeViewer=_peopleWorkspace?_selectedImageIds.ToArray():null;
        if(_peopleWorkspace)
        {
            _peopleRegister?.SuspendForViewer();
            _peopleViewerMembershipRevision=Interlocked.Read(ref _faceMembershipRevision);
            _peopleViewerLeftWidth=FolderSidebarColumn.ActualWidth>=170?FolderSidebarColumn.ActualWidth:null;
        }
        _viewerFaceReviewBounds=FaceReviewActive||_manualFaceReviewImages is not null?BrowseSurface.CaptureReviewBounds():null;
        _gpsSelectionBeforeViewer =
            _sidebarMode == "GPS" && _appearance.ShowGpsFilmstrip
                ? _selectedImageIds.ToArray() : null;
        // Never change the gallery's viewport while the viewer is open.
        _viewerOpeningScrollOffset = BrowseScrollViewer.VerticalOffset;
        _viewerOpeningGalleryAnchor = CaptureGalleryAnchor();
        if (_viewerSequence.At(index).VirtualSectionId is long album &&
            _viewerOpeningGalleryAnchor?.SectionId != album &&
            BrowseSurface.GetImageAnchorOffset(e.ImageId, 0, album) is double albumRow)
            _viewerOpeningGalleryAnchor = (e.ImageId, _viewerOpeningScrollOffset - albumRow, album);
        _viewerOpeningFocusedImageId = _gallerySelection.FocusedId ?? e.ImageId;
        _viewerCurrentIndex = index;
        _viewerNavigationDirection = 1;
        _viewerNavigationPace.Reset();
        _viewerOpen = true;
        _=RefreshPersonViewAsync();
        UpdateEmptyCatalogPanel(false);
        if (!_viewerNavigatorWired)
        {
            PhotoViewerNavigator.CenterRequested += ViewerNavigator_CenterRequested;
            _viewerNavigatorWired = true;
        }

        _viewerNavigatorImageId = -1;
        _viewerFitToScreen = true;
        _viewerZoomPercent = 100;
        FolderTreePanel.Visibility = Visibility.Collapsed;
        ViewerEditingPanel.Visibility = FaceFileOperationsBlocked ? Visibility.Collapsed : Visibility.Visible;
        InitializeCropTools();
        ThumbnailSizeToolbar.Visibility = Visibility.Collapsed;
        ThumbnailSpacingToolbar.Visibility = Visibility.Collapsed;
        BrowseToolbar.Visibility = Visibility.Collapsed;
        ViewerToolbar.Visibility = Visibility.Visible;
        PhotoZoomToolbar.Visibility = Visibility.Visible;
        PhotoViewerPanel.Visibility = Visibility.Visible;
        // The same left-column shell now represents the independently
        // controlled editing pane, not the gallery folder list.
        UpdateWorkspaceLayoutPreservingGallery();
        Keyboard.Focus(PhotoViewerPanel);
        SelectViewerImage(e.ImageId);
        UpdateComparisonButtons();
        ShowViewerImage();
    }

    private void ApplyPhotoSequenceScope(PhotoSequenceScope requested)
    {
        if (_viewerSettings.SequenceScope == requested) return;
        _viewerSettings.SequenceScope = requested;
        _viewerSettings.Save();

        if (!_viewerOpen || _viewerSequence is null||FaceReviewActive||_manualFaceReviewImages is not null) return;
        var current = _viewerSequence.At(_viewerCurrentIndex);
        var currentImageId = current.ImageId;
        var next = PhotoSequence.Create(_displayedBrowseIndex,
            BrowseSurface.HiddenFolderIds, currentImageId, requested,current.VirtualSectionId);
        var position = next.IndexOfImage(currentImageId);
        if (position < 0) return;
        _viewerSequence = next;
        _viewerCurrentIndex = position;
        _viewerNavigationPace.Reset();
        UpdateViewerCacheWindow();
        UpdateViewerSequenceTitle();
        if (_viewerHasOriginal && _viewerDecodeCancellation is { IsCancellationRequested:false } reads)
            _ = PrefetchAdjacentViewerAsync(GetViewerRequiredPixelSize(), _viewerImageRequest, reads.Token);
    }

    // Align the navigation pair with the center of the image workspace,
    // not the window (the editor and information sidebars can differ).
    // The title can trim on narrow windows; never overlap the zoom controls.
    private void ViewerToolbar_LayoutUpdated(object? sender, EventArgs e)
    {
        if (ViewerToolbar is null || PhotoViewerPanel is null ||
            ViewerToolbar.Visibility != Visibility.Visible ||
            PhotoViewerPanel.Visibility != Visibility.Visible || ViewerToolbar.ActualWidth <= 0)
            return;
        if (ViewerNavigationToolbar.Visibility != Visibility.Visible)
        {
            // Comparison retains its original left-aligned controls/title.
            if (ViewerToolbarTitleColumn.Width != GridLength.Auto)
                ViewerToolbarTitleColumn.Width = GridLength.Auto;
            if (Grid.GetColumn(ViewerToolbarImageTitle) != 3)
                Grid.SetColumn(ViewerToolbarImageTitle, 3);
            if (ViewerToolbarComparisonGap.Width.Value!=0)
                ViewerToolbarComparisonGap.Width=new GridLength(0);
            return;
        }
        if (Grid.GetColumn(ViewerToolbarImageTitle) != 1)
            Grid.SetColumn(ViewerToolbarImageTitle, 1);
        var center = PhotoViewerPanel.TranslatePoint(
            new Point(PhotoViewerPanel.ActualWidth / 2, 0), ViewerToolbar).X;
        var backWidth = ViewerBackButton.ActualWidth + ViewerBackButton.Margin.Left + ViewerBackButton.Margin.Right;
        var navWidth = ViewerNavigationToolbar.ActualWidth;
        var compareWidth = ViewerEditComparisonToolbar.ActualWidth;
        var available = Math.Max(0, ViewerToolbar.ActualWidth - backWidth - navWidth -
            PhotoZoomToolbar.ActualWidth - compareWidth);
        var width = Math.Clamp(center - backWidth - navWidth / 2, 0, available);
        // Keep the pair centered first. Right-align comparison controls to
        // the photo workspace whenever the remaining toolbar space permits.
        var right = PhotoViewerPanel.TranslatePoint(
            new Point(PhotoViewerPanel.ActualWidth,0),ViewerToolbar).X;
        // Zoom stays at the original right edge. Its full width is reserved
        // before inserting a gap between the comparison group and zoom.
        var gap = compareWidth > 0
            ? Math.Clamp(Math.Max(10,ViewerToolbar.ActualWidth - PhotoZoomToolbar.ActualWidth - right),
                0,Math.Max(0,available-width))
            : 0;
        if (Math.Abs(ViewerToolbarComparisonGap.Width.Value-gap)>0.5)
            ViewerToolbarComparisonGap.Width=new GridLength(gap);
        if (!ViewerToolbarTitleColumn.Width.IsAbsolute ||
            Math.Abs(ViewerToolbarTitleColumn.Width.Value - width) > 0.5)
            ViewerToolbarTitleColumn.Width = new GridLength(width);
    }

    private void UpdateViewerSequenceTitle()
    {
        UpdateViewerRotationButtons();
        SyncFavoriteToggle();
        if (_viewerSequence is null || _viewerCurrentIndex < 0 ||
            _viewerCurrentIndex >= _viewerSequence.Count) return;
        var title = $"{_viewerCurrentIndex + 1:N0} / {_viewerSequence.Count:N0}";
        ViewerToolbarImageTitle.Text = _viewerImageInfo is { FileName.Length: > 0 } info
            ? $"{title} · {info.FileName}" : title;
    }

    private void SelectViewerImage(long imageId)
    {
        if(_manualFaceReviewImages is not null)return;
        _gallerySelection.SetFocus(imageId);
        _selectedImageIds.Clear();
        _selectedImageIds.Add(imageId);
        BrowseSurface.SetSelection(_selectedImageIds);
        SelectionText.Text = UiLanguage.T("Auswahl: 1");
        UpdateComparisonButtons();
        _ = UpdateSidebarContentAsync();
    }

    private async void ShowViewerImage(bool keepCurrentAsPlaceholder = false, bool forceOriginalReload = false, bool navigation = false)
    {
        if (!_viewerOpen || _viewerSequence is null || _viewerCurrentIndex < 0 ||
            _viewerCurrentIndex >= _viewerSequence.Count)
        {
            return;
        }

        SyncFavoriteToggle();
        // A viewport change, zoom or fullscreen transition during an
        // ongoing original load must NOT cancel and restart that same read.
        // Finish it first; only then request any genuinely larger resolution.
        var wanted = _viewerSequence.At(_viewerCurrentIndex).ImageId;
        if (IsPendingPanoramaPreview(wanted)) return;
        if (_externalEditReview is { SaveAccepted:true, PreviewReady:true } accepted && accepted.ImageId==wanted)return;
        if (_externalEditReview is { Combined: true, PreviewReady: true, ResultPath: not null } external &&
            external.ImageId == wanted && _photoEditSession?.ImageId == wanted)
            return; // Accepted external history, not the original, owns these pixels.
        if (!forceOriginalReload && keepCurrentAsPlaceholder &&
            _viewerPendingOriginalImageId == wanted &&
            _viewerDecodeCancellation is { IsCancellationRequested: false })
            return;

        if (forceOriginalReload)
        {
            _viewerOriginalCache.Invalidate(wanted);
            _browsePageCache?.InvalidateImage(wanted);
        }
        ResetEditComparison();
        StopViewerGif();
        _viewerDecodeCancellation?.Cancel();
        _viewerDecodeCancellation?.Dispose();
        _viewerDecodeCancellation = new CancellationTokenSource();
        var token = _viewerDecodeCancellation.Token;
        var version = ++_viewerImageRequest;
        _viewerHasOriginal = false;
        var entry = _viewerSequence.At(_viewerCurrentIndex);
        UpdateViewerCacheWindow();
        if (VideoFormats.IsVideo(entry.FileName))
        {
            // Navigating from a still photo to a movie must never submit the
            // movie to the image decoder or crop tools.
            var video = new PCasa.App.Data.ImageViewerRepository(_database).Get(entry.ImageId);
            ClosePhotoViewer();
            if (video is not null)
                new VideoPlayerWindow(video.LocalPath) { Owner = this }.Show();
            return;
        }
        // Keep the external editor tool cards in sync with the actual
        // viewer image, including keyboard/filmstrip navigation. No catalog
        // read or remote filesystem access is needed to choose applications.
        RefreshExternalEditorToolButtons(entry.ImageId, entry.FileName);
        if (_cropToolsReady) UpdateEditControls();
        _viewerImageInfo = null;
        _viewerCachedCameraDetails = null;
        // Reserve this image identity before slow catalog metadata can
        // complete, so viewport SizeChanged cannot cancel and restart the
        // same decode repeatedly while an NAS read is already pending.
        _viewerPendingOriginalImageId = entry.ImageId;
        _viewerPendingOriginalPixels = GetViewerRequiredPixelSize();
        UpdateViewerSequenceTitle();
        if (_viewerNavigatorImageId != entry.ImageId)
        {
            _viewerNavigatorImageId = entry.ImageId;
            PhotoViewerNavigator.ShowForNewImage();
            _viewerFullscreenNavigator?.ShowForNewImage();
        }

        // Publish local packed pixels before awaiting SQLite metadata:
        // a busy catalog or slow NAS must not leave a blank viewer.
        if (!keepCurrentAsPlaceholder)
        {
            if (TryGetViewerOriginal(entry.ImageId, 1, out var adjacent) && adjacent is not null)
                SetViewerBitmap(adjacent); // preview only: current original is still verified below
            else if (_viewerSequence.UsesGallery(_displayedBrowseIndex) &&
                _browsePageCache?.TryGet(
                    _viewerSequence.GalleryPositionAt(_viewerCurrentIndex),
                    out var cachedPreview) == true && cachedPreview is not null)
                SetViewerBitmap(cachedPreview);
            else
            {
                SetViewerBitmap(null);
                _ = LoadViewerPackedPreviewAsync(entry, version, token);
            }
        }

        // A blocked SQLite reader must not freeze navigation/zoom on WPF.
        // The request version fences asynchronous metadata from an older photo.
        PhotoViewerImageInfo? resolvedInfo = null;
        string? cameraDetails = null;
        try
        {
            await _galleryCatalogReader.ReadAsync(
                readToken =>
                {
                    readToken.ThrowIfCancellationRequested();
                    resolvedInfo = new PhotoViewerImageRepository(_database).Get(entry.ImageId);
                    try { cameraDetails = ReadCachedViewerCameraDetails(entry.ImageId); }
                    catch (Exception ex) { PCasaDiagnostics.Write("Viewer.CachedCamera", ex); }
                    return Task.CompletedTask;
                }, cancellationToken: token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception) { /* The prepared preview remains usable. */ }
        if (!IsCurrentViewerRequest(version, token)) return;
        _viewerImageInfo = resolvedInfo;
        _viewerCachedCameraDetails = cameraDetails;

        if (_viewerImageInfo is { } infoForTitle)
        {
            UpdateViewerSequenceTitle();
        }

        ApplyViewerImageLayout();
        // An external Save may have cleared its review while the refreshed
        // viewer metadata was still loading. Restore internal edit access
        // against the resolved picture, not the stale review state.
        if (_cropToolsReady) UpdateEditControls();
        var size = GetViewerRequiredPixelSize();
        _viewerPendingOriginalPixels = size;

        if (_viewerImageInfo is { } selected && IsPathKnownOffline(selected.LocalPath))
        {
            _viewerPendingOriginalImageId = null;
            _viewerPendingOriginalPixels = 0;
            // The local pack thumbnail is still useful even when its source NAS
            // is offline. Never attempt repeated synchronous OS network probes.
            SetViewerQualityMessage("Original momentan nicht erreichbar");
            return;
        }

        SetViewerQualityMessage("Verfeinerung …");
        var rapid = navigation && _viewerNavigationPace.Rapid;
        if (rapid)
        {
            _ = PrefetchAdjacentViewerAsync(size, version, token, immediate:true);
            // Display prepared pixels immediately; avoid decoding originals
            // for photos that are passed over during rapid key repetition.
            try { await Task.Delay(150, token); }
            catch (OperationCanceledException) { return; }
            if (!IsCurrentViewerRequest(version, token)) return;
        }
        _ = LoadViewerOriginalAsync(entry.ImageId, size, version, token, rapid);
    }

    private void SetViewerQualityMessage(string? message)
    {
        PhotoViewerQualityText.Text = message ?? string.Empty;
        PhotoViewerQualityBanner.Visibility =
            string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateViewerCacheWindow()
    {
        if (_viewerSequence is { } sequence)
            _viewerOriginalCache.SetWindow(ViewerOriginalCache.Plan(sequence,
                _viewerCurrentIndex, _viewerNavigationDirection, _viewerNavigationPace.Rapid)
                .Select(entry => entry.ImageId));
    }

    private bool IsCurrentViewerImage(long id) =>
        _viewerOpen && _viewerSequence is { } sequence && _viewerCurrentIndex >= 0 &&
        _viewerCurrentIndex < sequence.Count && sequence.At(_viewerCurrentIndex).ImageId == id;

    private bool TryGetViewerOriginal(long id, int requiredSize, out BitmapSource? bitmap)
    {
        bitmap = _pendingEditImageIds.Contains(id) ? null :
            _viewerOriginalCache.Get(id, requiredSize)?.Bitmap;
        return bitmap is not null;
    }

    private void SetViewerBitmap(BitmapSource? bitmap)
    {
        StopViewerGif();
        // The catalog may contain the physical, unrotated dimensions of a
        // JPEG with EXIF Orientation 5-8. An oriented decoder bitmap then has
        // the opposite aspect ratio. Correct the VIEW geometry before assigning
        // it: Stretch.Fill must never squeeze a portrait into a landscape box.
        // Keep the original pixel count for genuine 100% zoom; use only the
        // decoded bitmap's aspect to identify the axis swap.
        if (bitmap is { PixelWidth: > 0, PixelHeight: > 0 } &&
            _photoEditSession is null && !_straightenActive &&
            _viewerImageInfo is { Width: > 0, Height: > 0 } info &&
            ViewerImageGeometry.NeedsAxisSwap(info.Width, info.Height,
                bitmap.PixelWidth, bitmap.PixelHeight))
        {
            _viewerImageInfo = info with { Width = info.Height, Height = info.Width };
            ApplyViewerImageLayout();
        }
        // A full RAW decode can correct an old catalog that only knew the
        // reduced TIFF preview. Keep this local to the viewer; no rescan.
        var rawDimensionsCorrected = false;
        if (_viewerHasOriginal && bitmap is { PixelWidth: > 0, PixelHeight: > 0 } &&
            _viewerImageInfo is { } rawInfo && RawImageSource.IsRawPath(rawInfo.LocalPath) &&
            Math.Max(bitmap.PixelWidth, bitmap.PixelHeight) > Math.Max(rawInfo.Width, rawInfo.Height))
        {
            _viewerImageInfo = rawInfo with { Width = bitmap.PixelWidth, Height = bitmap.PixelHeight };
            rawDimensionsCorrected = true;
        }
        PhotoViewerImage.Source = bitmap;
        if (_viewerFullscreenImage is not null)
            _viewerFullscreenImage.Source = bitmap;
        UpdateViewerPngBackground();
        // A persisted crop may be visible before the background scanner
        // publishes its new dimensions. Correct the geometry after BOTH
        // viewport images received the replacement bitmap.
        if (bitmap is { PixelWidth: > 0, PixelHeight: > 0 } &&
            _photoEditSession is null &&
            _viewerImageInfo is { Width: > 0, Height: > 0 } current &&
            (rawDimensionsCorrected || ViewerImageGeometry.NeedsAspectCorrection(current.Width,
                current.Height, bitmap.PixelWidth, bitmap.PixelHeight)))
            ApplyViewerImageLayout();
        UpdateViewerHistogram(bitmap);
        UpdateViewerNavigator();
    }

    private bool IsCurrentViewerRequest(int version, CancellationToken token)
        => _viewerOpen && !token.IsCancellationRequested &&
           version == _viewerImageRequest;

    private async Task LoadViewerPackedPreviewAsync(
        BrowseThumbnailIndexEntry entry,
        int version,
        CancellationToken token)
    {
        try
        {
            // Packed previews are local read-only UI data. They never wait for
            // durable GPS/Tag writes, scans, or scheduler admission.
            var preview = await _foregroundReadService.ReadPreviewAsync(
                readToken =>
                {
                    using var reader = new PackedThumbnailReader(_browseCacheRepository);
                    return reader.Load(entry, readToken);
                }, token);

            if (IsCurrentViewerRequest(version, token) && !_viewerHasOriginal &&
                _photoEditSession is null && preview is not null)
            {
                SetViewerBitmap(preview);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Originals can be temporarily offline. The prepared preview is optional.
        }
    }

    private async Task LoadViewerOriginalAsync(
        long imageId,
        int requiredSize,
        int version,
        CancellationToken token,
        bool prefetchStarted)
    {
        try
        {
            // A visible original is foreground read-only work. The scheduler
            // must never decide when it may start. Metadata and decode run
            // outside WPF; per-original SourceFileLocks still protects writers.
            var revision = _viewerOriginalCache.Revision(imageId);
            var cached = _pendingEditImageIds.Contains(imageId) ? null :
                _viewerOriginalCache.Get(imageId, requiredSize);
            var info = _viewerImageInfo is { } known && known.Id == imageId ? known :
                await Task.Run(
                    () => new PhotoViewerImageRepository(_database).Get(imageId), token);
            if (info is null)
                throw new FileNotFoundException("Bild ist nicht mehr im Katalog.");
            var loadWatch=System.Diagnostics.Stopwatch.StartNew();
            var verified = await _foregroundReadService.ReadViewerAsync(
                info.LocalPath,
                readToken => PhotoViewerImageLoader.LoadVerified(info, requiredSize, readToken, cached),
                token);
            var bitmap = verified.Bitmap;
            if(loadWatch.ElapsedMilliseconds>=100)
                PCasaDiagnostics.WriteMessage("Viewer.OriginalTiming",
                    $"ReadDecodeMs={loadWatch.ElapsedMilliseconds}; ImageId={imageId}; Size={requiredSize}");
            if (info.ContentFingerprint is null ||
                !info.ContentFingerprint.AsSpan().SequenceEqual(verified.Hash))
            {
                var refreshed = await _foregroundReadService.ReadViewerAsync(info.LocalPath, readToken =>
                {
                    var folder = ResolveMonitoredFolder(info.LocalPath);
                    if (folder is null) return (Info: info, Camera: (string?)null);
                    var scan = _folderScanner.ScanFile(folder, info.LocalPath,
                        cancellationToken: readToken, publishCatalogChange: false, forceContentRefresh: true);
                    if (scan.CatalogChanged)
                    {
                        PublishCommittedGalleryImage(_activeBrowseTier, imageId, null);
                        CatalogChanges.PublishImageCommitted();
                    }
                    if (scan.Failed > 0)
                        return (Info: info, Camera: (string?)null);
                    return (Info: new PhotoViewerImageRepository(_database).Get(imageId) ?? info,
                        Camera: ReadCachedViewerCameraDetails(imageId));
                }, token);
                if (IsCurrentViewerRequest(version, token))
                {
                    _viewerImageInfo = refreshed.Info;
                    _viewerCachedCameraDetails = refreshed.Camera;
                    _viewerOriginalCache.Invalidate(imageId);
                    _browsePageCache?.InvalidateImage(imageId);
                }
            }

            if (IsCurrentViewerRequest(version, token) &&
                _externalEditReview is not { PreviewReady: true, ResultPath: not null })
            {
                _viewerHasOriginal = true;
                if (!_pendingEditImageIds.Contains(imageId))
                    _viewerOriginalCache.Store(imageId, revision, new ViewerCachedOriginal(bitmap,
                        RawImageSource.IsRawPath(info.LocalPath)
                        ? Math.Max(requiredSize, Math.Max(bitmap.PixelWidth, bitmap.PixelHeight))
                        : requiredSize, verified.Hash));
                if (_photoEditSession?.ImageId != imageId)
                    SetViewerBitmap(bitmap);
                SetViewerQualityMessage(null);
                if (_cropToolsReady) UpdateEditControls();
                _=StartViewerGifAsync(info,requiredSize,version,token);
                if (!prefetchStarted) _=PrefetchAdjacentViewerAsync(requiredSize,version,token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Viewer.Original", ex);
            if (IsCurrentViewerRequest(version, token))
            {
                // Never silently leave a soft 192/384px cache image on screen.
                SetViewerQualityMessage("Original nicht verfügbar: " + ex.Message);
            }
        }
        finally
        {
            if (IsCurrentViewerRequest(version, token) &&
                _viewerPendingOriginalImageId == imageId)
            {
                _viewerPendingOriginalImageId = null;
                _viewerPendingOriginalPixels = 0;
                // If the viewport grew during decoding, schedule ONE new
                // higher-resolution pass after the first one has finished.
                if (_viewerHasOriginal &&
                    GetViewerRequiredPixelSize() > requiredSize + 64)
                    ScheduleViewerZoomRefinement();
            }
        }
    }

    // Follow the ordered window; obsolete requests cannot repopulate it.
    // Speculative reads share one lane and never occupy both foreground lanes.
    private async Task PrefetchAdjacentViewerAsync(int size,int version,CancellationToken token,bool immediate=false)
    {
        try
        {
            var sequence = _viewerSequence;
            if (sequence is null || !IsCurrentViewerRequest(version, token)) return;
            var current = sequence.At(_viewerCurrentIndex).ImageId;
            var plan = ViewerOriginalCache.Plan(sequence, _viewerCurrentIndex,
                _viewerNavigationDirection, _viewerNavigationPace.Rapid);
            if (!immediate) await Task.Delay(100, token);
            foreach (var entry in plan)
            {
                if (!IsCurrentViewerRequest(version, token) ||
                    !ReferenceEquals(sequence, _viewerSequence)) return;
                var id = entry.ImageId;
                if (id == current || _pendingEditImageIds.Contains(id) ||
                    _viewerOriginalCache.Get(id,size) is not null) continue;
                var revision = _viewerOriginalCache.Revision(id);
                if (revision is null) continue;
                try
                {
                    var info = await Task.Run(() => new PhotoViewerImageRepository(_database).Get(id), token);
                    if (info is null || IsPathKnownOffline(info.LocalPath) ||
                        info.ContentFingerprint is null) continue;
                    var width = Math.Max(1, info.Width);
                    var height = Math.Max(1, info.Height);
                    var scale = Math.Min(1d, size / (double)Math.Max(width,height));
                    var estimatedBytes = (long)Math.Ceiling(width*scale) *
                        (long)Math.Ceiling(height*scale) * 4;
                    if (!_viewerOriginalCache.CanPrefetch(id, estimatedBytes) ||
                        !IsCurrentViewerRequest(version, token) ||
                        !ReferenceEquals(sequence, _viewerSequence) ||
                        _pendingEditImageIds.Contains(id) ||
                        _viewerOriginalCache.Revision(id) != revision) continue;
                    var verified = await _foregroundReadService.ReadViewerPrefetchAsync(info.LocalPath,
                        ct => PhotoViewerImageLoader.LoadVerified(info,size,ct), token);
                    if (!IsCurrentViewerRequest(version, token) ||
                        !ReferenceEquals(sequence, _viewerSequence)) return;
                    if (!_pendingEditImageIds.Contains(id) &&
                        info.ContentFingerprint.AsSpan().SequenceEqual(verified.Hash))
                        _viewerOriginalCache.Store(id, revision, new ViewerCachedOriginal(verified.Bitmap,
                            RawImageSource.IsRawPath(info.LocalPath)
                            ? Math.Max(size, Math.Max(verified.Bitmap.PixelWidth, verified.Bitmap.PixelHeight))
                            : size, verified.Hash));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    PCasaDiagnostics.Write("Viewer.Prefetch", ex);
                }
            }
        }
        catch (OperationCanceledException) {}
    }

    private ScrollViewer ActiveViewerScroller
        => _viewerFullscreenScroller ?? PhotoViewerScroller;

    private Grid ActiveViewerCanvas
        => _viewerFullscreenCanvas ?? PhotoViewerCanvas;

    private Image ActiveViewerImage
        => _viewerFullscreenImage ?? PhotoViewerImage;

    private FrameworkElement ActiveViewerRoot
        => (FrameworkElement?)_viewerFullscreenWindow ?? PhotoViewerPanel;

    private int GetViewerRequiredPixelSize()
    {
        var info = _viewerImageInfo;
        var (viewportWidth, viewportHeight) = ViewerViewportSize();
        var dpi = VisualTreeHelper.GetDpi(ActiveViewerRoot);
        if (info is not { Width: > 0, Height: > 0 })
        {
            return (int)Math.Clamp(Math.Ceiling(Math.Max(
                viewportWidth * dpi.DpiScaleX,
                viewportHeight * dpi.DpiScaleY)), 1, 32768);
        }

        var longest = Math.Max(info.Width, info.Height);
        var factor = _viewerFitToScreen
            ? Math.Min(
                viewportWidth * dpi.DpiScaleX / info.Width,
                viewportHeight * dpi.DpiScaleY / info.Height)
            : _viewerZoomPercent / 100d;
        // 100% always requests ORIGINAL pixels. Higher zoom only enlarges them.
        return (int)Math.Clamp(Math.Min(longest, Math.Ceiling(longest * factor)),
            1, 32768);
    }

    private (double Width, double Height) ViewerViewportSize()
    {
        var viewer = ActiveViewerScroller;
        var width = viewer.ViewportWidth;
        var height = viewer.ViewportHeight;
        if (width < 30 || height < 30)
        {
            if (_viewerFullscreenWindow is not null)
            {
                width = Math.Max(width, Math.Max(
                    _viewerFullscreenWindow.ActualWidth,
                    SystemParameters.PrimaryScreenWidth));
                height = Math.Max(height, Math.Max(
                    _viewerFullscreenWindow.ActualHeight,
                    SystemParameters.PrimaryScreenHeight));
            }
            else
            {
                width = Math.Max(width, BrowseScrollViewer.ActualWidth);
                height = Math.Max(height, BrowseScrollViewer.ActualHeight);
            }
        }

        return (Math.Max(1, width), Math.Max(1, height));
    }

    private (double X, double Y) CaptureViewerCenter()
    {
        var scroller = ActiveViewerScroller;
        var image = ActiveViewerImage;
        var canvas = ActiveViewerCanvas;
        var (viewportWidth, viewportHeight) = ViewerViewportSize();
        var canvasWidth = Math.Max(1, double.IsNaN(canvas.Width) ? viewportWidth : canvas.Width);
        var canvasHeight = Math.Max(1, double.IsNaN(canvas.Height) ? viewportHeight : canvas.Height);
        var imageWidth = Math.Max(1, double.IsNaN(image.Width) ? viewportWidth : image.Width);
        var imageHeight = Math.Max(1, double.IsNaN(image.Height) ? viewportHeight : image.Height);
        var left = Math.Max(0, (canvasWidth - imageWidth) / 2);
        var top = Math.Max(0, (canvasHeight - imageHeight) / 2);
        return (
            Math.Clamp((scroller.HorizontalOffset + viewportWidth / 2 - left) / imageWidth, 0, 1),
            Math.Clamp((scroller.VerticalOffset + viewportHeight / 2 - top) / imageHeight, 0, 1));
    }

    private (double Width, double Height) GetViewerLogicalImageSize(
        PhotoViewerImageInfo info)
    {
        var rendered = ActiveViewerImage.Source as BitmapSource;
        var previewOriginal = _photoEditSession?.Original;
        if (rendered is null) return (info.Width, info.Height);
        if (previewOriginal is null ||
            previewOriginal.PixelWidth < 1 || previewOriginal.PixelHeight < 1)
            return ViewerImageGeometry.CorrectStaleAspect(info.Width,
                info.Height, rendered.PixelWidth, rendered.PixelHeight);

        // Crop/rotate may change the decoded edit-buffer dimensions.
        // Their physical size changes proportionally, but tonal edits do not.
        var dimensions = ViewerImageGeometry.CorrectStaleAspect(
            info.Width, info.Height,
            previewOriginal.PixelWidth, previewOriginal.PixelHeight);
        return ViewerImageGeometry.LogicalEditPixels(
            (int)Math.Round(dimensions.Width),
            (int)Math.Round(dimensions.Height),
            previewOriginal.PixelWidth, previewOriginal.PixelHeight,
            rendered.PixelWidth, rendered.PixelHeight);
    }

    private double CurrentViewerZoomPercent()
    {
        // Comparison Fit is measured on the comparison panel, not on
        // the hidden single-view ScrollViewer's obsolete viewport.
        if (_editCompareMode != EditCompareMode.Single)
            return _viewerFitToScreen
                ? _editCompareFitPercent : _viewerZoomPercent;
        if (!_viewerFitToScreen)
        {
            return _viewerZoomPercent;
        }

        if (_viewerImageInfo is not { Width: > 0, Height: > 0 } info)
        {
            return 100;
        }

        var (width, height) = ViewerViewportSize();
        var dpi = VisualTreeHelper.GetDpi(ActiveViewerRoot);
        var (logicalWidth, logicalHeight) = GetViewerLogicalImageSize(info);
        return 100d * Math.Min(
            width * dpi.DpiScaleX / logicalWidth,
            height * dpi.DpiScaleY / logicalHeight);
    }

    private void ClearViewerPersonFocus()
    {
        ++_viewerPersonFocusVersion;
        _viewerPersonFocus=null;
        _viewerPersonBounds=[];
    }

    private async Task ToggleViewerPersonFocusAsync(string tag)
    {
        if(!_viewerOpen||_viewerSequence is null||_viewerCurrentIndex<0||_viewerCurrentIndex>=_viewerSequence.Count)return;
        long id=_viewerSequence.At(_viewerCurrentIndex).ImageId;
        if(_viewerPersonFocus is { } current&&current.ImageId==id&&StringComparer.OrdinalIgnoreCase.Equals(current.Tag,tag))
        {ClearViewerPersonFocus();ApplyViewerImageLayout();return;}
        ClearViewerPersonFocus();
        _viewerPersonFocus=(id,tag);
        long version=_viewerPersonFocusVersion;
        try
        {
            var bounds=await _galleryCatalogReader.ReadAsync(token=>new FacePersonFilter(_database).ConfirmedBounds(id,tag,token));
            if(!_viewerOpen||version!=_viewerPersonFocusVersion)return;
            _viewerPersonBounds=bounds;
            ApplyViewerImageLayout();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Viewer.PersonFocus",ex);}
    }

    private void ApplyViewerFaceReviewOverlay(Grid canvas,double width,double height)
    {
        foreach(var old in canvas.Children.OfType<Canvas>().Where(c=>Equals(c.Tag,ViewerFaceOverlayTag)).ToArray())canvas.Children.Remove(old);
        if(_viewerSequence is null||_viewerCurrentIndex<0||_viewerCurrentIndex>=_viewerSequence.Count)return;
        long imageId=_viewerSequence.At(_viewerCurrentIndex).ImageId;
        FacePersonFilter.Bounds[] bounds;
        if(_viewerPersonFocus is { } focus&&focus.ImageId==imageId)
        {
            if(_photoEditSession?.HasChanges==true||_cropActive||_straightenActive)return;
            bounds=_viewerPersonBounds;
        }
        else if((_manualFaceReviewImages is not null&&ManualFaceBoundsToggle.IsChecked!=true)||
            _viewerFaceReviewBounds is null||!_viewerFaceReviewBounds.TryGetValue(imageId,out bounds!))return;
        if(bounds.Length==0)return;
        var overlay=new Canvas{Tag=ViewerFaceOverlayTag,Width=width,Height=height,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,IsHitTestVisible=false,ClipToBounds=true};
        Panel.SetZIndex(overlay,1);
        foreach(var face in bounds)
        {
            var rect=new Rect(face.X*width,face.Y*height,face.Width*width,face.Height*height);rect.Intersect(new Rect(0,0,width,height));
            if(rect.IsEmpty)continue;
            foreach(var (brush,stroke) in new[]{(Brushes.Black,3.0),(Brushes.White,1.3)})
            {
                var outline=new System.Windows.Shapes.Rectangle{Width=rect.Width,Height=rect.Height,Stroke=brush,StrokeThickness=stroke,IsHitTestVisible=false};
                Canvas.SetLeft(outline,rect.X);Canvas.SetTop(outline,rect.Y);overlay.Children.Add(outline);
            }
        }
        canvas.Children.Add(overlay);
    }

    // Background covers the image rectangle, not its surrounding viewport.
    // The same helper handles windowed/fullscreen and live appearance preview.
    private void UpdateViewerPngBackground()
    {
        void Apply(Grid canvas,Image image)
        {
            var backdrop=canvas.Children.OfType<Border>().FirstOrDefault(b=>Equals(b.Tag,"PcasaPngBackground"));
            var enabled=_appearance.PngPattern&&image.Source is not null&&PngTransparency.IsPng(_viewerImageInfo?.FileName);
            if(!enabled)
            {
                if(backdrop is not null)canvas.Children.Remove(backdrop);
                return;
            }
            if(backdrop is null)
            {
                backdrop=new Border{Tag="PcasaPngBackground",Background=PngTransparency.Pattern,
                    HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,IsHitTestVisible=false};
                canvas.Children.Insert(0,backdrop);
            }
            backdrop.Width=image.Width;
            backdrop.Height=image.Height;
        }
        Apply(PhotoViewerCanvas,PhotoViewerImage);
        if(_viewerFullscreenCanvas is { } canvas&&_viewerFullscreenImage is { } image)Apply(canvas,image);
    }

    private void ApplyViewerImageLayout()
    {
        if (!_viewerOpen)
        {
            return;
        }

        var info = _viewerImageInfo;
        if (info is not { Width: > 0, Height: > 0 })
        {
            UpdateViewerZoomControls(_viewerZoomPercent);
            return;
        }

        var scroller = ActiveViewerScroller;
        var canvas = ActiveViewerCanvas;
        var image = ActiveViewerImage;
        // The edit session works on a decoded SCREEN-SIZED preview.
        // Zoom is expressed in full-resolution image pixels, not preview pixels.
        // Never reinterpret e.g. a 1600px preview as a 1600px original when
        // an edit slider replaces the bitmap. Keep existing pan and 100% zoom.
        var (sourceWidth, sourceHeight) = GetViewerLogicalImageSize(info);
        var (viewportWidth, viewportHeight) = ViewerViewportSize();
        var dpi = VisualTreeHelper.GetDpi(ActiveViewerRoot);
        var scale = _viewerFitToScreen
            ? Math.Min(viewportWidth / (double)sourceWidth,
                viewportHeight / (double)sourceHeight)
            : _viewerZoomPercent / (100d * dpi.DpiScaleX);

        var imageWidth = _viewerFitToScreen
            ? Math.Max(1, sourceWidth * scale)
            : Math.Max(1, sourceWidth * _viewerZoomPercent / (100d * dpi.DpiScaleX));
        var imageHeight = _viewerFitToScreen
            ? Math.Max(1, sourceHeight * scale)
            : Math.Max(1, sourceHeight * _viewerZoomPercent / (100d * dpi.DpiScaleY));

        var center = _viewerPendingImageCenter ?? CaptureViewerCenter();
        _viewerPendingImageCenter = null;
        var canvasWidth = Math.Max(viewportWidth, imageWidth);
        var canvasHeight = Math.Max(viewportHeight, imageHeight);
        image.Width = imageWidth;
        image.Height = imageHeight;
        UpdateViewerPngBackground();
        canvas.Width = canvasWidth;
        canvas.Height = canvasHeight;
        ApplyViewerFaceReviewOverlay(canvas,imageWidth,imageHeight);

        UpdateViewerZoomControls(CurrentViewerZoomPercent());
        var version = ++_viewerZoomLayoutVersion;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_viewerOpen || version != _viewerZoomLayoutVersion ||
                !ReferenceEquals(scroller, ActiveViewerScroller))
            {
                return;
            }

            var (width, height) = ViewerViewportSize();
            var left = Math.Max(0, (canvasWidth - imageWidth) / 2);
            var top = Math.Max(0, (canvasHeight - imageHeight) / 2);
            scroller.ScrollToHorizontalOffset(Math.Max(0,
                left + center.X * imageWidth - width / 2));
            scroller.ScrollToVerticalOffset(Math.Max(0,
                top + center.Y * imageHeight - height / 2));
            UpdateViewerNavigator();
        }, System.Windows.Threading.DispatcherPriority.Loaded);

        UpdateViewerNavigator();
    }

    private void UpdateViewerNavigator()
    {
        if (!_viewerOpen)
        {
            PhotoViewerNavigator.Visibility = Visibility.Collapsed;
            if (_viewerFullscreenNavigator is not null)
            {
                _viewerFullscreenNavigator.Visibility = Visibility.Collapsed;
            }
            return;
        }

        var info = _viewerImageInfo;
        var scroller = ActiveViewerScroller;
        var image = ActiveViewerImage;
        var canvas = ActiveViewerCanvas;
        var navigator = _viewerFullscreenNavigator ?? PhotoViewerNavigator;
        var other = _viewerFullscreenNavigator is not null ? PhotoViewerNavigator : null;
        if (other is not null)
        {
            other.Visibility = Visibility.Collapsed;
        }

        var bitmap = image.Source as BitmapSource;
        if (info is not { Width: > 0, Height: > 0 } ||
            bitmap is null || double.IsNaN(image.Width) || double.IsNaN(image.Height))
        {
            navigator.Visibility = Visibility.Collapsed;
            return;
        }

        var (viewportWidth, viewportHeight) = ViewerViewportSize();
        var (logicalWidth, logicalHeight) = GetViewerLogicalImageSize(info);
        navigator.Update(
            bitmap, CurrentViewerZoomPercent(),
            (int)Math.Round(logicalWidth), (int)Math.Round(logicalHeight),
            image.Width, image.Height,
            viewportWidth, viewportHeight,
            Math.Max(viewportWidth, canvas.Width),
            Math.Max(viewportHeight, canvas.Height),
            scroller.HorizontalOffset, scroller.VerticalOffset);
    }

    private void ViewerNavigator_CenterRequested(
        object? sender, PhotoNavigatorCenterEventArgs e)
    {
        if (!_viewerOpen)
        {
            return;
        }

        var scroller = ActiveViewerScroller;
        var image = ActiveViewerImage;
        var canvas = ActiveViewerCanvas;
        var (width, height) = ViewerViewportSize();
        var imageLeft = Math.Max(0, (canvas.Width - image.Width) / 2);
        var imageTop = Math.Max(0, (canvas.Height - image.Height) / 2);
        scroller.ScrollToHorizontalOffset(Math.Max(0,
            imageLeft + image.Width * e.X - width / 2));
        scroller.ScrollToVerticalOffset(Math.Max(0,
            imageTop + image.Height * e.Y - height / 2));
        UpdateViewerNavigator();
    }

    private void PhotoViewerScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        UpdateViewerNavigator();
        // ScrollViewer.ViewportWidth/Height can change after SizeChanged,
        // especially when scrollbars appear/disappear. The viewport is the
        // actual Fit constraint, not the surrounding grid's old width.
        if (Math.Abs(e.ViewportWidthChange) > 0.01 ||
            Math.Abs(e.ViewportHeightChange) > 0.01)
            ScheduleViewerViewportRelayout();
    }

    private void ViewerFullscreenScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
        => UpdateViewerNavigator();

    // Logarithmic 1–400 % mapping: low zoom values have usable travel and
    // dragging toward the right always zooms in, not back to a hard 10% floor.
    private const double ViewerZoomMin = 1;
    private const double ViewerZoomMax = 400;

    private static double ZoomToTrack(double percent)
        => 100d * Math.Log(Math.Clamp(percent, ViewerZoomMin, ViewerZoomMax) /
            ViewerZoomMin) / Math.Log(ViewerZoomMax / ViewerZoomMin);

    private static double TrackToZoom(double track)
        => ViewerZoomMin * Math.Pow(ViewerZoomMax / ViewerZoomMin,
            Math.Clamp(track, 0d, 100d) / 100d);

    private void UpdateViewerZoomControls(double displayedZoom)
    {
        _viewerUpdatingZoomControls = true;
        try
        {
            PhotoZoomSlider.Value = ZoomToTrack(displayedZoom);
            PhotoZoomLabel.Text = _viewerFitToScreen
                ? $"Fit {displayedZoom:0.#} %"
                : $"{_viewerZoomPercent:0.#} %";
        }
        finally
        {
            _viewerUpdatingZoomControls = false;
        }
    }

    private void PhotoViewerBack_Click(object sender, RoutedEventArgs e)
        => ClosePhotoViewer();

    private void PhotoViewerPrev_Click(object sender, RoutedEventArgs e)
        => ViewerNavigate(-1);

    private void PhotoViewerNext_Click(object sender, RoutedEventArgs e)
        => ViewerNavigate(1);

    private void PhotoViewer_ManipulationStarting(
        object sender, ManipulationStartingEventArgs e)
    {
        if (!_viewerOpen) return;
        e.ManipulationContainer = _editCompareMode == EditCompareMode.Single
            ? ActiveViewerScroller : EditComparePanel;
        e.Mode = ManipulationModes.Scale;
        e.Handled = true;
    }

    private void PhotoViewer_ManipulationDelta(
        object sender, ManipulationDeltaEventArgs e)
    {
        if (!_viewerOpen || e.Manipulators.Count() < 2)
        {
            return;
        }

        var horizontal = e.DeltaManipulation.Scale.X;
        var vertical = e.DeltaManipulation.Scale.Y;
        if (!double.IsFinite(horizontal) || !double.IsFinite(vertical))
        {
            return;
        }

        var ratio = Math.Sqrt(Math.Abs(horizontal * vertical));
        if (Math.Abs(ratio - 1) < 0.002)
        {
            e.Handled = true;
            return;
        }

        _viewerSuppressMouseUntil = Environment.TickCount64 + 750;
        CancelViewerPendingClose();
        ReleaseViewerPan();

        // The gesture manipulates the same zoom state as Fit/100%/slider.
        var current = CurrentViewerZoomPercent();
        _viewerFitToScreen = false;
        _viewerZoomPercent = Math.Clamp(current * Math.Clamp(ratio, 0.75, 1.3),
            ViewerZoomMin, ViewerZoomMax);
        ApplyActiveViewerZoom();
        e.Handled = true;
    }

    private void PhotoViewer_ManipulationCompleted(
        object sender, ManipulationCompletedEventArgs e)
    {
        _viewerSuppressMouseUntil = Environment.TickCount64 + 750;
        e.Handled = true;
    }

    // One zoom state, separate renderer per view. Do NOT resize or
    // refine the hidden ScrollViewer while before/after is visible.
    private void ApplyActiveViewerZoom()
    {
        if (_editCompareMode != EditCompareMode.Single)
            UpdateEditComparisonZoom();
        else
        {
            ApplyViewerImageLayout();
            ScheduleViewerZoomRefinement();
        }
    }

    private void PhotoViewerFit_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewerOpen) return;
        _viewerFitToScreen = true;
        ApplyActiveViewerZoom();
        Keyboard.Focus(PhotoViewerPanel);
    }

    private void PhotoViewerActualSize_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewerOpen) return;
        _viewerFitToScreen = false;
        _viewerZoomPercent = 100;
        ApplyActiveViewerZoom();
        Keyboard.Focus(PhotoViewerPanel);
    }

    private void PhotoViewerZoom_ValueChanged(
        object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_viewerOpen || _viewerUpdatingZoomControls) return;
        _viewerFitToScreen = false;
        _viewerZoomPercent = TrackToZoom(e.NewValue);
        ApplyActiveViewerZoom();
    }

    private void PhotoViewerViewport_SizeChanged(object sender, SizeChangedEventArgs e)
        => ScheduleViewerViewportRelayout();

    private bool _viewerViewportRelayoutQueued;

    private void ScheduleViewerViewportRelayout()
    {
        // All layout changes (sidebar, GPS expansion, splitter, window size
        // and scrollbar viewport changes) converge on this ONE Fit/zoom path.
        // SizeChanged can fire while WPF is still measuring the old viewport.
        // Coalesce and recalculate only after the new columns have been laid out.
        if (!_viewerOpen || _viewerFullscreenWindow is not null ||
            _viewerViewportRelayoutQueued || Dispatcher.HasShutdownStarted)
            return;

        _viewerViewportRelayoutQueued = true;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            _viewerViewportRelayoutQueued = false;
            if (!_viewerOpen || _viewerFullscreenWindow is not null) return;
            if (_editCompareMode != EditCompareMode.Single)
            {
                UpdateEditComparisonZoom();
                return;
            }
            ApplyViewerImageLayout();
            // A changed Fit viewport may need a larger decoded original,
            // while a manually chosen percentage must remain untouched.
            if (_viewerFitToScreen) ScheduleViewerZoomRefinement();
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void ScheduleViewerZoomRefinement()
    {
        if (_editCompareMode != EditCompareMode.Single)
            return;
        _viewerZoomCancellation?.Cancel();
        _viewerZoomCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _viewerZoomCancellation = cancellation;
        _ = RefineViewerZoomAfterDelayAsync(cancellation.Token);
    }

    private async Task RefineViewerZoomAfterDelayAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(180, token);
            if (token.IsCancellationRequested || !_viewerOpen ||
                _viewerFullscreenWindow is not null ||
                _editCompareMode != EditCompareMode.Single)
            {
                return;
            }

            var required = GetViewerRequiredPixelSize();
            if (_viewerSequence is null || _viewerCurrentIndex < 0 ||
                _viewerCurrentIndex >= _viewerSequence.Count)
                return;

            var id = _viewerSequence.At(_viewerCurrentIndex).ImageId;
            // A zoom-quality refinement may ONLY replace gallery-original
            // pixels. While a live edit or external Topaz result is visible,
            // that original must never overwrite the edited preview (the
            // source of the long-press Before/After zoom regression).
            if (IsPendingPanoramaPreview(id) || (_photoEditSession is { } edit && edit.ImageId == id &&
                    (edit.HasChanges || _cropActive || _straightenActive ||
                     GetPendingLiveEditStep() is not null)) ||
                (_externalEditReview is { Ready: true, ResultPath: not null } external &&
                    external.ImageId == id))
                return;
            if (_viewerHasOriginal && TryGetViewerOriginal(id, required, out var bitmap) && bitmap is not null)
            {
                SetViewerBitmap(bitmap);
                SetViewerQualityMessage(null);
                return;
            }

            // The same or a larger decode is already in flight; do not
            // restart it on every DPI/size notification, locally or via NAS.
            if (_viewerPendingOriginalImageId == id &&
                _viewerPendingOriginalPixels >= required)
                return;
            // Leave the currently displayed image on screen until the requested
            // higher-quality decode is ready.
            ShowViewerImage(keepCurrentAsPlaceholder: true);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ViewerNavigate(int direction)
    {
        if (!ConfirmCropExit()) return;
        CancelViewerPendingClose();
        ReleaseViewerPan();
        if (!_viewerOpen || direction == 0)
        {
            return;
        }

        var sequence = _viewerSequence;
        if (sequence is null || sequence.Count < 2) return;
        var next = sequence.Move(_viewerCurrentIndex, direction);
        if (next == _viewerCurrentIndex) return;

        _viewerNavigationDirection=direction;
        _viewerNavigationPace.Observe(System.Diagnostics.Stopwatch.GetTimestamp());
        ClearViewerPersonFocus();
        _viewerCurrentIndex = next;
        SelectViewerImage(sequence.At(next).ImageId);
        ShowViewerImage(navigation: true);
    }

    private void ViewerToggleFullscreen()
    {
        CancelViewerPendingClose();
        if (!_viewerOpen)
        {
            return;
        }

        if (_viewerFullscreenWindow is not null)
        {
            LeaveViewerFullscreen();
            return;
        }

        // Fullscreen changes only the available viewport, never the selected
        // zoom mode or explicit zoom percentage. Fit stays Fit, and a manual
        // percentage remains the same in both windows.
        _viewerPendingImageCenter = CaptureViewerCenter();
        var fullscreenImage = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Source = PhotoViewerImage.Source
        };
        RenderOptions.SetBitmapScalingMode(fullscreenImage, BitmapScalingMode.HighQuality);
        var canvas = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = BrowseScrollViewer.Background
        };
        canvas.Children.Add(fullscreenImage);
        var scroller = new ScrollViewer
        {
            Background = BrowseScrollViewer.Background,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            CanContentScroll = false,
            Content = canvas
        };
        scroller.ScrollChanged += ViewerFullscreenScroller_ScrollChanged;

        var navigator = new PhotoZoomNavigator();
        navigator.CenterRequested += ViewerNavigator_CenterRequested;
        navigator.ShowForNewImage();

        var surface = new Grid { Background = BrowseScrollViewer.Background, IsManipulationEnabled = true };
        surface.ManipulationStarting += PhotoViewer_ManipulationStarting;
        surface.ManipulationDelta += PhotoViewer_ManipulationDelta;
        surface.ManipulationCompleted += PhotoViewer_ManipulationCompleted;
        surface.Children.Add(scroller);
        surface.Children.Add(navigator);
        surface.PreviewMouseLeftButtonDown += PhotoViewerPanel_MouseLeftButtonDown;
        surface.PreviewMouseLeftButtonUp += PhotoViewerPan_MouseLeftButtonUp;
        surface.PreviewMouseMove += PhotoViewerPan_MouseMove;
        surface.MouseRightButtonDown += (_, e) =>
        {
            e.Handled = true;
            LeaveViewerFullscreen();
        };

        var window = new Window
        {
            Owner = this,
            Title = UiLanguage.T("PCasa – Vollbild"),
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowState = WindowState.Maximized,
            ShowInTaskbar = false,
            Topmost = true,
            Background = BrowseScrollViewer.Background,
            Content = surface
        };
        window.PreviewKeyDown += ViewerFullscreen_PreviewKeyDown;
        scroller.PreviewMouseWheel += PhotoViewerPanel_PreviewMouseWheel;
        window.Closed += ViewerFullscreen_Closed;
        scroller.SizeChanged += (_, _) =>
        {
            if (_viewerOpen && ReferenceEquals(window, _viewerFullscreenWindow))
            {
                ApplyViewerImageLayout();
            }
        };

        _viewerFullscreenWindow = window;
        _viewerFullscreenImage = fullscreenImage;
        _viewerFullscreenCanvas = canvas;
        _viewerFullscreenScroller = scroller;
        _viewerFullscreenNavigator = navigator;
        window.Show();
        window.Activate();
        Keyboard.Focus(window);
        ApplyViewerImageLayout();
        ShowViewerImage(keepCurrentAsPlaceholder: true);
    }

    private void ReleaseViewerPan()
    {
        var surface = _viewerPanSurface;
        _viewerPanSurface = null;
        _viewerDragMoved = false;
        if (surface?.IsMouseCaptured == true)
        {
            surface.ReleaseMouseCapture();
        }
    }

    private void LeaveViewerFullscreen()
    {
        CancelViewerPendingClose();
        var window = _viewerFullscreenWindow;
        if (window is null)
        {
            return;
        }

        _viewerPendingImageCenter = CaptureViewerCenter();

        ReleaseViewerPan();
        _viewerFullscreenWindow = null;
        _viewerFullscreenImage = null;
        _viewerFullscreenCanvas = null;
        _viewerFullscreenScroller = null;
        _viewerFullscreenNavigator = null;
        window.Close();

        if (_viewerOpen && !Dispatcher.HasShutdownStarted)
        {
            Activate();
            Keyboard.Focus(PhotoViewerPanel);
            ApplyViewerImageLayout();
            ShowViewerImage(keepCurrentAsPlaceholder: true);
        }
    }

    private void ViewerFullscreen_Closed(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _viewerFullscreenWindow))
        {
            return;
        }

        // Also handle Alt+F4, not just the application's right-click command.
        _viewerPendingImageCenter = CaptureViewerCenter();
        ReleaseViewerPan();
        _viewerFullscreenWindow = null;
        _viewerFullscreenImage = null;
        _viewerFullscreenCanvas = null;
        _viewerFullscreenScroller = null;
        _viewerFullscreenNavigator = null;
        if (_viewerOpen && !Dispatcher.HasShutdownStarted)
        {
            Activate();
            Keyboard.Focus(PhotoViewerPanel);
            ApplyViewerImageLayout();
            ShowViewerImage(keepCurrentAsPlaceholder: true);
        }
    }

    // A click returns to thumbnails; a drag pans; a double-click zooms to Fit.
    // WPF's preview events are used because ScrollViewer can handle bubbling
    // mouse events before they reach the outer image surface.
    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private bool ViewerMouseIsChrome(DependencyObject? original, object sender)
    {
        for (var ancestor = original; ancestor is not null;)
        {
            if (ancestor is ScrollBar or Thumb or ButtonBase or PhotoZoomNavigator ||
                ReferenceEquals(ancestor, ViewerOnImageToolsBar))
            {
                // The floating Picasa-style crop/straighten controls do not
                // belong to the photo pan/close gesture even in empty space.
                return true;
            }

            if (ReferenceEquals(ancestor, sender))
            {
                return false;
            }

            ancestor = ancestor is Visual or Visual3D
                ? VisualTreeHelper.GetParent(ancestor)
                : LogicalTreeHelper.GetParent(ancestor);
        }

        return false;
    }

    private void CancelViewerPendingClose()
    {
        if (_viewerSingleClickTimer is not null)
        {
            _viewerSingleClickTimer.Stop();
            _viewerSingleClickTimer.Tick -= ViewerSingleClickTimer_Tick;
            _viewerSingleClickTimer = null;
        }
    }

    private void ViewerSingleClickTimer_Tick(object? sender, EventArgs e)
    {
        CancelViewerPendingClose();
        if (_viewerOpen && _viewerPanSurface is null)
        {
            ClosePhotoViewer();
        }
    }

    private void ClosePhotoViewerAfterDoubleClickWindow()
    {
        CancelViewerPendingClose();
        // Previously we waited for the entire Windows double-click interval
        // (often 500 ms), which made returning to thumbnails feel sluggish.
        // Keep a short double-click grace period only in zoomed mode.
        var milliseconds = Math.Clamp((int)GetDoubleClickTime() / 2, 200, 270);
        _viewerSingleClickTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(milliseconds),
            DispatcherPriority.Normal,
            ViewerSingleClickTimer_Tick,
            Dispatcher);
        _viewerSingleClickTimer.Start();
    }

    private void PhotoViewerPanel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // While cropping, the crop overlay owns mouse capture; the ordinary
        // viewer pan must not intercept PreviewMouseLeftButtonDown.
        if (_cropActive && ViewerCropOverlay.IsVisible) return;
        if (_comparisonActive) { e.Handled = true; return; }
        if (!_viewerOpen || Environment.TickCount64 < _viewerSuppressMouseUntil ||
            ViewerMouseIsChrome(e.OriginalSource as DependencyObject, sender))
        {
            return;
        }
        if (_editCompareMode != EditCompareMode.Single)
        {
            TryBeginEditComparisonPan(e);
            return;
        }
        if (_manualFaceReviewImages is not null&&e.ClickCount==1&&TrySelectManualFaceInViewer(e))return;
        if (TryBeginEditOriginalHold(e)) return;

        CancelViewerPendingClose();
        if (e.ClickCount >= 2)
        {
            // A double-click must win over the first click's deferred close.
            ReleaseViewerPan();
            if (!_viewerFitToScreen)
            {
                _viewerFitToScreen = true;
                ApplyViewerImageLayout();
                ScheduleViewerZoomRefinement();
            }

            e.Handled = true;
            return;
        }

        if (sender is not UIElement surface)
        {
            return;
        }

        ReleaseViewerPan();
        _viewerPanSurface = surface;
        _viewerPanStart = e.GetPosition(surface);
        _viewerDragMoved = false;
        _viewerPanOffsetX = ActiveViewerScroller.HorizontalOffset;
        _viewerPanOffsetY = ActiveViewerScroller.VerticalOffset;
        surface.CaptureMouse();
        e.Handled = true;
    }

    private void PhotoViewerPan_MouseMove(object sender, MouseEventArgs e)
    {
        if (MoveEditComparisonPan(e)) return;
        if (_viewerPanSurface is not UIElement surface ||
            !ReferenceEquals(sender, surface))
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            ReleaseViewerPan();
            return;
        }

        var pos = e.GetPosition(surface);
        var dx = pos.X - _viewerPanStart.X;
        var dy = pos.Y - _viewerPanStart.Y;
        if (!_viewerDragMoved &&
            Math.Abs(dx) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(dy) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _viewerDragMoved = true;
        CancelPendingOriginalHold();
        var scroller = ActiveViewerScroller;
        scroller.ScrollToHorizontalOffset(_viewerPanOffsetX - dx);
        scroller.ScrollToVerticalOffset(_viewerPanOffsetY - dy);
        e.Handled = true;
    }

    private void PhotoViewerPan_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (EndEditComparisonPan(e) || EndEditOriginalHold(e)) return;
        if (!ReferenceEquals(sender, _viewerPanSurface))
        {
            return;
        }

        var wasDrag = _viewerDragMoved;
        ReleaseViewerPan();
        e.Handled = true;
        if (wasDrag || !_viewerOpen)
        {
            return;
        }

        // A click in free image space dismisses the temporary person-tag
        // overlay first. Panning and manual face-review frames are unchanged.
        if(_viewerPersonFocus is not null)
        {
            var overlay=ActiveViewerCanvas.Children.OfType<Canvas>().FirstOrDefault(c=>Equals(c.Tag,ViewerFaceOverlayTag));
            if(overlay is null||!_viewerPersonBounds.Any(face=>new Rect(face.X*overlay.Width,face.Y*overlay.Height,
                face.Width*overlay.Width,face.Height*overlay.Height).Contains(e.GetPosition(overlay))))
            {
                ClearViewerPersonFocus();
                ApplyViewerImageLayout();
                return;
            }
        }

        // A Fit-mode double-click must do NOTHING, not leave the viewer:
        // defer the first click's gallery return until we know it was not
        // followed by the second click. The double-click handler cancels it.
        // The same rule applies in zoomed mode, where double-click means Fit.
        ClosePhotoViewerAfterDoubleClickWindow();
    }

    private void PhotoViewerPanel_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_comparisonActive) { e.Handled = true; return; }
        CancelViewerPendingClose();
        ReleaseViewerPan();
        e.Handled = true;
        ViewerToggleFullscreen();
    }

    private void PhotoViewerPanel_PreviewKeyDown(object sender, KeyEventArgs e)
        => HandleViewerKey(e, fullscreen: false);

    private int _viewerWheelNavigationDelta;
    private void PhotoViewerPanel_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_viewerOpen || e.Handled || e.Delta == 0) return;
        if((_viewerSettings.WheelNavigates^Keyboard.Modifiers.HasFlag(ModifierKeys.Control))&&!_comparisonActive)
        {
            e.Handled=true;
            _viewerWheelNavigationDelta+=e.Delta;
            if(Math.Abs(_viewerWheelNavigationDelta)>=120)
            {
                int direction=_viewerWheelNavigationDelta>0?-1:1;
                _viewerWheelNavigationDelta=0;
                ViewerNavigate(direction);
            }
            return;
        }
        _viewerWheelNavigationDelta=0;
        // Trackpad and wheel use the existing toolbar's image zoom state.
        // Preserve center and propagate every change to comparison views.
        var currentPercent = CurrentViewerZoomPercent();
        _viewerFitToScreen = false;
        _viewerZoomPercent = Math.Clamp(currentPercent *
            Math.Pow(1.15, e.Delta / 120.0), ViewerZoomMin, ViewerZoomMax);
        ApplyActiveViewerZoom();
        e.Handled = true;
    }

    private void PhotoViewerWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if(TryHandleFolderInlineRenameKey(e))return;
        if(_sidebarMode=="GPS"&&GpsPlaceSearchBox.IsKeyboardFocusWithin&&e.Key==Key.Enter)
        {GpsPlaceSearch_KeyDown(GpsPlaceSearchBox,e);return;}
        if (!_viewerOpen && _sidebarMode == "GPS" && e.Key == Key.Escape &&
            (GpsFullscreenImageOverlay.Visibility == Visibility.Visible || _gpsFullscreen))
        {
            if (GpsFullscreenImageOverlay.Visibility == Visibility.Visible)
                CloseGpsFullscreenImage();
            else
            {
                _gpsFullscreen = false;
                UpdateWorkspaceLayoutPreservingGallery();
            }
            e.Handled = true;
            return;
        }
        // Arrow navigation must also work after clicking a zoom button or
        // moving its slider, when focus is outside PhotoViewerPanel.
        if (_viewerOpen && _viewerFullscreenWindow is null)
        {
            HandleViewerKey(e, fullscreen: false);
        }
        else if (!_viewerOpen)
        {
            GalleryWindow_PreviewKeyDown(sender, e);
        }
    }

    private void ViewerFullscreen_PreviewKeyDown(object sender, KeyEventArgs e)
        => HandleViewerKey(e, fullscreen: true);

    private void HandleViewerKey(KeyEventArgs e, bool fullscreen)
    {
        if (!_viewerOpen || e.Handled || _inlineImageRenamePopup?.IsOpen==true)
            return;
        // Inline information tools (including tab, checkbox, calendar and
        // preview focus) own their keys; Space must not toggle favorites,
        // and Delete/arrow keys must not act on the viewed original.
        if(!fullscreen&&InfoBatchSidebarHost.IsKeyboardFocusWithin)return;
        // Text controls own all caret movement, editing and shortcuts.
        if (Keyboard.FocusedElement is DependencyObject focused &&
            (FindAncestor<System.Windows.Controls.Primitives.TextBoxBase>(focused) is not null ||
             FindAncestor<ComboBox>(focused) is not null)) return;

        if(e.Key==Key.Space&&
           !(Keyboard.FocusedElement is DependencyObject menuFocus&&
             (FindAncestor<Menu>(menuFocus) is not null||FindAncestor<MenuItem>(menuFocus) is not null))&&
           TryViewerFavoriteShortcut(e.Key,Keyboard.Modifiers,e.IsRepeat))
        {
            e.Handled=true;
            return;
        }

        // A single save command for every photo editing tool, regardless of
        // keyboard focus in the viewer or in its separate fullscreen window.
        // Do not write untouched JPEGs or create a second save/backup path.
        if (e.Key == Key.S &&
            (Keyboard.Modifiers == ModifierKeys.Control ||
             Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)))
        {
            e.Handled = true;
            if (!_comparisonActive && !_cropSavePending &&
                (_cropActive || _straightenActive ||
                 (_advancedToneActive && BuildToneDraft() is not null) ||
                 _pendingAutomaticEdit is not null ||
                 _photoEditSession?.HasChanges == true ||
                 _externalBatchReview is { PreviewReady: true, Busy: false, Followup: null }))
                SaveEdits(asCopy:
                    (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
            return;
        }

        if (e.Key==Key.F2 && Keyboard.Modifiers==ModifierKeys.None)
        {
            e.Handled=true;
            if (e.IsRepeat || _comparisonActive || ReviewGalleryReadOnly ||
                FaceFileOperationsBlocked || _externalEditReview is not null ||
                HasInteractiveExternalBatch || _cropSavePending ||
                _photoEditSession?.HasChanges==true || _cropActive || _straightenActive ||
                _advancedToneActive || _pendingAutomaticEdit is not null ||
                !_viewerHasOriginal || _viewerImageInfo is not { } renameImage)
                return;
            _=RenameImageAsync(renameImage.Id);
            return;
        }

        if (e.Key == Key.Delete && !_comparisonActive &&
            e.OriginalSource is not TextBox &&
            _viewerSequence is { } sequence &&
            _viewerCurrentIndex >= 0 && _viewerCurrentIndex < sequence.Count)
        {
            e.Handled = true;
            if(e.IsRepeat||_infoSidebarBusy)return;
            if(ReviewGalleryReadOnly)
            {
                _=RemoveReviewPhotosAsync(new[]{sequence.At(_viewerCurrentIndex).ImageId});
                return;
            }
            if(RejectFaceFileOperation("ViewerDelete"))return;
            if (_externalEditReview is not null || HasInteractiveExternalBatch ||
                _cropSavePending || _photoEditSession?.HasChanges == true ||
                _cropActive || _straightenActive ||
                _advancedToneActive || _pendingAutomaticEdit is not null)
            {
                PcasaDialog.Show(this, UiLanguage.T(
                    "Bitte die laufende Bildbearbeitung zuerst speichern oder abbrechen."),
                    UiLanguage.T("Bilder löschen"), MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }
            _ = DeleteSelectedImagesAsync("ViewerDeleteKey",[sequence.At(_viewerCurrentIndex).ImageId]);
            return;
        }

        if (_comparisonActive && (e.Key == Key.Left || e.Key == Key.Right)) { e.Handled = true; return; }

        if (_cropActive)
        {
            if (e.Key == Key.Escape)
            {
                EndCrop();
                e.Handled = true;
                return;
            }
            if (e.Key is Key.Left or Key.Right)
            {
                // Arrow keys should not silently abandon a crop session.
                e.Handled = true;
                return;
            }
        }
        switch (e.Key)
        {
            case Key.Left:
                ViewerNavigate(-1);
                e.Handled = true;
                break;
            case Key.Right:
                ViewerNavigate(+1);
                e.Handled = true;
                break;
            case Key.Escape:
                if (fullscreen)
                {
                    LeaveViewerFullscreen();
                }
                else
                {
                    ClosePhotoViewer();
                }
                e.Handled = true;
                break;
            case Key.F11:
                ViewerToggleFullscreen();
                e.Handled = true;
                break;
        }
    }

    private void ClosePhotoViewer()
    {
        if (_cropSavePending && !HasInteractiveExternalBatch)
        {
            _returnToGalleryAfterEditAdmission = true;
            return;
        }
        if (_externalEditReview is { SaveAccepted: true } accepted)
            DetachAcceptedExternalReview(accepted);
        if (!ConfirmCropExit()) return;
        var comparisonSelection = _comparisonActive ? _comparisonReturnSelection.ToArray() : null;
        HideComparison();
        ResetEditComparison();
        CancelViewerPendingClose();
        if (!_viewerOpen)
        {
            return;
        }

        var lastEntry = _viewerSequence is not null && _viewerCurrentIndex >= 0 &&
            _viewerCurrentIndex < _viewerSequence.Count
            ? _viewerSequence.At(_viewerCurrentIndex) : null;
        var lastImageId = lastEntry?.ImageId;
        var lastGalleryIndex = lastEntry is not null
            ? GallerySelection.Find(_displayedBrowseIndex, lastEntry.ImageId, lastEntry.GallerySectionId) : -1;
        var settings = PhotoViewerSettings.Load();
        var returnToCurrent = comparisonSelection is null&&!_peopleWorkspace&&settings.ReturnPosition == ViewerReturnPosition.CurrentImage;
        var returnAnchor = returnToCurrent && lastEntry is not null
            ? ((long ImageId, double RelativeY, long SectionId)?)(lastEntry.ImageId, 0, lastEntry.GallerySectionId)
            : _viewerOpeningGalleryAnchor;
        var returnFocusId = returnToCurrent
            ? lastImageId : _viewerOpeningFocusedImageId;
        var fallbackOffset = _viewerOpeningScrollOffset;
        var navigationVersion = _explicitGalleryNavigationVersion;
        _viewerOpen = false;
        StopViewerGif();
        ClearViewerPersonFocus();
        _viewerFaceReviewBounds=null;
        if(_manualFaceReviewImages is not null)_=RefreshManualFaceReviewAsync();
        foreach(var old in PhotoViewerCanvas.Children.OfType<Canvas>().Where(c=>Equals(c.Tag,ViewerFaceOverlayTag)).ToArray())PhotoViewerCanvas.Children.Remove(old);
        _viewerCurrentIndex = -1;
        _viewerSequence = null;
        _viewerDecodeCancellation?.Cancel();
        _viewerDecodeCancellation?.Dispose();
        _viewerDecodeCancellation = null;
        _viewerZoomCancellation?.Cancel();
        _viewerZoomCancellation?.Dispose();
        _viewerZoomCancellation = null;
        _viewerImageInfo = null;
        _viewerOriginalCache.Clear();
        _viewerNavigationPace.Reset();
        ++_viewerImageRequest;

        ReleaseViewerPan();
        var window = _viewerFullscreenWindow;
        _viewerFullscreenWindow = null;
        _viewerFullscreenImage = null;
        _viewerFullscreenCanvas = null;
        _viewerFullscreenScroller = null;
        _viewerFullscreenNavigator = null;
        window?.Close();

        PhotoViewerPanel.Visibility = Visibility.Collapsed;
        ViewerToolbar.Visibility = Visibility.Collapsed;
        BrowseToolbar.Visibility = Visibility.Visible;
        ViewerEditingPanel.Visibility = Visibility.Collapsed;
        FolderTreePanel.Visibility = Visibility.Visible;
        PhotoZoomToolbar.Visibility = Visibility.Collapsed;
        ThumbnailSizeToolbar.Visibility = Visibility.Visible;
        ThumbnailSpacingToolbar.Visibility = Visibility.Visible;
        // Restore the gallery's own persisted folder-pane preference.
        if(_peopleViewerLeftWidth is double savedWidth)_appearance.FolderSidebarWidth=savedWidth;
        _peopleViewerLeftWidth=null;
        UpdateWorkspaceLayoutPreservingGallery();
        if(_peopleWorkspace)_peopleRegister?.RestoreFromViewer();
        UpdateComparisonButtons();
        SetViewerBitmap(null);
        SetViewerQualityMessage(null);
        if (returnToCurrent &&
            lastGalleryIndex >= 0 && lastImageId is long lastId)
        {
            SelectViewerImage(lastId);
        }

        if (comparisonSelection is { Length: > 0 })
        {
            _selectedImageIds.Clear();
            foreach (var imageId in comparisonSelection) _selectedImageIds.Add(imageId);
            BrowseSurface.SetSelection(_selectedImageIds);
            SelectionText.Text = UiLanguage.Format("Auswahl: {0:N0}", _selectedImageIds.Count);
            UpdateComparisonButtons();
        }
        if (comparisonSelection is null&&_gpsSelectionBeforeViewer is { Length: > 0 } gpsSelection &&
            _sidebarMode == "GPS" && _appearance.ShowGpsFilmstrip)
        {
            _selectedImageIds.Clear();
            foreach (var imageId in gpsSelection) _selectedImageIds.Add(imageId);
            BrowseSurface.SetSelection(_selectedImageIds);
            SelectionText.Text = UiLanguage.Format("Auswahl: {0:N0}", _selectedImageIds.Count);
            UpdateComparisonButtons();
            _ = UpdateSidebarContentAsync();
        }
        _gpsSelectionBeforeViewer = null;
        SyncFavoriteToggle();
        // Do not intersect the opening selection with an intermediate,
        // possibly empty projection. The same task fences subsequent
        // review actions, including a context menu opened immediately.
        if(_peopleSelectionBeforeViewer is { } peopleSelection&&_peopleWorkspace)
            _peopleSelectionTask=RestorePeopleViewerSelectionAsync(peopleSelection);
        _peopleSelectionBeforeViewer=null;
        if(!_peopleWorkspace)_=RefreshPersonViewAsync();
        else if(_peopleRegister is not null)_=RestorePersonTabsAfterViewerAsync(_peopleSelectionTask,_peopleSelectionVersion);
        UpdateEmptyCatalogPanel(_displayedBrowseIndex.Count==0);

        // The return location and focus belong to IMAGE IDs, not to the
        // ordinal/pixel position they had before new scan results arrived.
        if (returnFocusId is long focus)
            _gallerySelection.SetFocus(focus);
        _viewerOpeningGalleryAnchor = null;
        _viewerOpeningFocusedImageId = null;
        _pendingGalleryAnchor = returnAnchor;
        if (returnAnchor is not null) _restoringGalleryLayoutAnchor = true;

        // Restore after the viewer overlay has been removed. Resolve the
        // image's CURRENT gallery position only after WPF has measured the
        // latest catalog projection, and do not override later user navigation.
        _ = Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (Dispatcher.HasShutdownStarted ||
                navigationVersion != _explicitGalleryNavigationVersion)
                return;
            if(_peopleWorkspace&&_peopleRegister is not null)
            {
                await _peopleSelectionTask;
                if(_viewerOpen||navigationVersion!=_explicitGalleryNavigationVersion)return;
            }
            BrowseScrollViewer.UpdateLayout();
            double? target = null;
            if (returnToCurrent && lastImageId is long currentId)
            {
                var currentIndex = GallerySelection.Find(_displayedBrowseIndex, currentId, lastEntry?.GallerySectionId);
                if (currentIndex >= 0)
                    target = BrowseSurface.GetImageOffset(currentIndex);
                if (target is double centered && lastEntry?.VirtualSectionId is long section &&
                    BrowseSurface.GetFolderOffset(section) is double sectionTop)
                    target = Math.Max(centered, sectionTop);
            }
            else if (returnAnchor is { } image)
            {
                target = BrowseSurface.GetImageAnchorOffset(image.ImageId, image.RelativeY, image.SectionId);
            }
            // The chosen album may no longer contain the photo. Fall back
            // only to its own header, never another occurrence of the image.
            if (target is null && returnAnchor is { SectionId: < 0 } missing)
                target = BrowseSurface.GetFolderOffset(missing.SectionId);
            var revision = ++_galleryLayoutRestoreRevision;
            _restoringGalleryLayoutAnchor = true;
            _pendingGalleryAnchor = null;
            BrowseScrollViewer.ScrollToVerticalOffset(
                Math.Max(0, target ?? fallbackOffset));
            BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,
                Math.Max(1, BrowseScrollViewer.ViewportHeight));
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (revision == _galleryLayoutRestoreRevision)
                    _restoringGalleryLayoutAnchor = false;
            }, DispatcherPriority.ContextIdle);
            Keyboard.Focus(BrowseSurface);
        }), DispatcherPriority.Loaded);
    }

    private double? _peopleViewerLeftWidth;
    private long _peopleViewerMembershipRevision;
    private async Task RestorePersonTabsAfterViewerAsync(Task selection,long version)
    {
        try
        {
            await selection;
            if(!_viewerOpen&&_peopleWorkspace&&version==_peopleSelectionVersion&&!FaceReviewActive)
            {
                _loadingPersonViewId=null;
                await RefreshPersonViewAsync();
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Gallery.PeopleViewerTabs",ex);}
    }
    private async Task RestorePeopleViewerSelectionAsync(long[] selection)
    {
        try
        {
            if(!_peopleWorkspace||_peopleRegister is null)return;
            bool projected=_publishedPeopleSelectionVersion==_peopleSelectionVersion;
            var version=++_peopleSelectionVersion;
            var current=_peopleRegister.Selection.ToArray();
            if(!projected||!_personFilterIds.SetEquals(current)||_peopleViewerMembershipRevision!=Interlocked.Read(ref _faceMembershipRevision))
            {
                _personFilterIds.Clear();_personFilterIds.UnionWith(current);
                projected=await ApplyTagFilterAsync(preserveFaceAnchor:true);
            }
            if(_viewerOpen||!_peopleWorkspace||version!=_peopleSelectionVersion)return;
            if(projected)_publishedPeopleSelectionVersion=version;
            var valid=_displayedBrowseIndex.Select(x=>x.ImageId).ToHashSet();
            _selectedImageIds.Clear();_selectedImageIds.UnionWith(selection.Where(valid.Contains));
            ApplyGallerySelection();
            UpdateEmptyCatalogPanel(_displayedBrowseIndex.Count==0);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Gallery.PeopleViewerReturn",ex);}
    }

}


