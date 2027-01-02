using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    public sealed class GpsFilmstripEntry : INotifyPropertyChanged
    {
        public long Id { get; init; }
        private string _name = "";
        public string Name
        {
            get => _name;
            set
            {
                if (_name == value) return;
                _name = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        }
        // These flags come from the SAME gallery thumbnail index; no second
        // EXIF/tag/GPS reader or independent state interpretation.
        private bool _hasGps;
        private bool _hasTags;
        private bool _isRaw;
        private bool _isPsd;
        private bool _hasRestore;
        private bool _rawDeveloped, _panoramaSource, _panoramaResult;
        public bool RawDeveloped => _rawDeveloped;
        public bool PanoramaSource => _panoramaSource;
        public bool PanoramaResult => _panoramaResult;
        private bool _showIcons = true;
        public bool HasGps => _hasGps;
        public bool HasTags => _hasTags;
        public bool IsRaw => _isRaw;
        public bool IsPsd => _isPsd;
        public bool HasRestore => _hasRestore;
        public bool ShowIcons
        {
            get => _showIcons;
            set
            {
                if (_showIcons == value) return;
                _showIcons = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowIcons)));
            }
        }
        public void UpdateStatus(BrowseThumbnailIndexEntry index, bool showDeveloped = true,
            bool showPanoramaSources = true)
        {
            void Flag(ref bool field, bool value, string name)
            {
                if (field == value) return;
                field = value;
                PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(name));
            }
            Flag(ref _rawDeveloped,index.IsRawDeveloped && showDeveloped,nameof(RawDeveloped));
            Flag(ref _panoramaSource,index.IsPanoramaSource && showPanoramaSources,nameof(PanoramaSource));
            Flag(ref _panoramaResult,index.IsPanoramaResult,nameof(PanoramaResult));
            if (_hasGps != index.HasGps)
            {
                _hasGps = index.HasGps;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasGps)));
            }
            if (_hasTags != index.HasTags)
            {
                _hasTags = index.HasTags;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasTags)));
            }
            if (_isRaw != index.IsRaw)
            {
                _isRaw = index.IsRaw;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRaw)));
            }
            var psd = index.FileName.EndsWith(".psd",
                StringComparison.OrdinalIgnoreCase);
            if (_isPsd != psd)
            {
                _isPsd = psd;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPsd)));
            }
            if (_hasRestore != index.HasRestore)
            {
                _hasRestore = index.HasRestore;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasRestore)));
            }
        }
        private BitmapSource? _bitmap;
        public BitmapSource? Bitmap
        {
            get => _bitmap;
            set
            {
                if (ReferenceEquals(_bitmap, value)) return;
                _bitmap = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Bitmap)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private const int MaximumGpsFilmstripPhotos = 160;
    private long _gpsFilmstripRevision;
    private bool _gpsFilmstripUpdating;
    private List<GpsFilmstripEntry> _gpsFilmstripEntries = [];
    private HashSet<long>? _gpsFilmstripPointIds;
    private readonly Dictionary<long, BrowseThumbnailIndexEntry> _gpsFilmstripIndexes = [];
    private readonly HashSet<long> _gpsFilmstripRequestedIds = [];
    // A pinned strip owns a snapshot of image identities/thumbnails, not a
    // second gallery selection or an additional catalog owner.
    private bool _gpsFilmstripFrozen;
    // Durable UI selection by image ID, not ListBoxItem references. Gallery
    // index refresh/rebinding must never turn Ctrl+A into one selected photo.
    private readonly HashSet<long> _gpsFilmstripSelectedIds = [];
    private bool _gpsFilmstripFocusActive;
    private long? _gpsLastMapSourceFocusId;
    // Confirmed original-file removals temporarily override the last
    // published (possibly stale) browse-index flags. This is UI projection
    // only; the original and committed EXIF catalog remain authoritative.
    private readonly HashSet<long> _gpsConfirmedRemovedIds = [];
    private readonly HashSet<long> _gpsPendingVerifiedRemovals = [];
    private readonly object _gpsRemovalPresentationGate = new();
    private bool _gpsRemovalPresentationQueued;
    private IReadOnlyList<BrowseThumbnailIndexEntry>? _gpsFilmstripStatusIndex;
    private HwndSource? _gpsFilmstripHwnd;
    private int _gpsFilmstripVerticalWheelRemainder;
    private int _gpsFilmstripHorizontalWheelRemainder;
    private const int WmMouseHWheel = 0x020E;

    private void InitializeGpsFilmstrip()
    {
        _gpsFilmstripUpdating = true;
        GpsFilmstripToggle.IsChecked = _appearance.ShowGpsFilmstrip;
        _gpsFilmstripUpdating = false;
        ApplyGpsFilmstripVisibility();
        InitializeGpxUi();
        UpdateGpsFilmstripControls();
        SourceInitialized += GpsFilmstrip_SourceInitialized;
        Closed += GpsFilmstrip_WindowClosed;
    }

    private void GpsFilmstrip_SourceInitialized(object? sender, EventArgs e)
    {
        // Precision touchpads deliver horizontal gestures as WM_MOUSEHWHEEL.
        // Scope the hook to THIS WPF window and only the hovered filmstrip.
        _gpsFilmstripHwnd = PresentationSource.FromVisual(this) as HwndSource;
        _gpsFilmstripHwnd?.AddHook(GpsFilmstrip_NativeWheel);
    }

    private void GpsFilmstrip_WindowClosed(object? sender, EventArgs e)
    {
        _gpsFilmstripHwnd?.RemoveHook(GpsFilmstrip_NativeWheel);
        _gpsFilmstripHwnd = null;
    }

    private IntPtr GpsFilmstrip_NativeWheel(IntPtr hwnd, int message,
        IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmMouseHWheel || !_appearance.ShowGpsFilmstrip ||
            !GpsFilmstripList.IsVisible || !GpsFilmstripList.IsMouseOver)
            return IntPtr.Zero;
        var delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xffff));
        handled = ScrollGpsFilmstripByWheel(delta,
            ref _gpsFilmstripHorizontalWheelRemainder);
        return IntPtr.Zero;
    }

    private void GpsFilmstrip_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // A normal vertical mouse wheel and a two-finger vertical touchpad
        // gesture navigate the HORIZONTAL strip. Do not scroll the gallery.
        if (ScrollGpsFilmstripByWheel(-e.Delta,
            ref _gpsFilmstripVerticalWheelRemainder))
            e.Handled = true;
    }

    private bool ScrollGpsFilmstripByWheel(int delta, ref int remainder)
    {
        if (!_appearance.ShowGpsFilmstrip || !GpsFilmstripList.IsVisible)
            return false;
        var scroller = GpsFilmstripList.Template.FindName(
            "GpsFilmScrollViewer", GpsFilmstripList) as ScrollViewer;
        if (scroller is null || scroller.ScrollableWidth <= 0)
            return false;

        // The virtualized horizontal stack uses ITEM units. Accumulate
        // high-resolution touchpad deltas; one wheel notch moves three
        // frames. Keep scroll within the native ScrollViewer's extent.
        if (delta != 0 && Math.Sign(remainder) != Math.Sign(delta))
            remainder = 0;
        remainder += delta;
        var steps = remainder / 40;
        remainder -= steps * 40;
        if (steps != 0)
            scroller.ScrollToHorizontalOffset(Math.Clamp(
                scroller.HorizontalOffset + steps, 0, scroller.ScrollableWidth));
        return true;
    }

    private void ApplyGpsFilmstripVisibility()
        => GpsFilmstripPanel.Visibility = _appearance.ShowGpsFilmstrip
            ? Visibility.Visible : Visibility.Collapsed;

    private void GpsFilmstripToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_gpsFilmstripUpdating) return;
        _appearance.ShowGpsFilmstrip = GpsFilmstripToggle.IsChecked == true;
        if (_appearance.ShowGpsFilmstrip && _appearance.ShowGpxImport)
        {
            _gpxUiUpdating = true;
            _appearance.ShowGpxImport = false;
            GpsGpxToggle.IsChecked = false;
            _gpxUiUpdating = false;
            ApplyGpsGpxVisibility();
            ClearGpxOverlay();
        }
        ApplyGpsFilmstripVisibility();
        if (_appearance.ShowGpsFilmstrip)
            GpsPhotoPopup.Visibility = Visibility.Collapsed;
        else
        {
            _gpsFilmstripPointIds = null;
            if (!_gpsFilmstripFrozen) _gpsHighlightedImageId = null;
            if (!_gpsFullscreen && GpsFullscreenImageOverlay.Visibility == Visibility.Visible)
                CloseGpsFullscreenImage();
        }
        SaveAppearance();
        if (_sidebarMode == "GPS" && _appearance.ShowGpsFilmstrip)
            UpdateGpsFilmstrip();
    }

    private void UpdateGpsFilmstripControls()
    {
        if (GpsFilmstripFreezeToggle is null) return;
        GpsFilmstripFreezeCaption.Text = _gpsFilmstripFrozen
            ? UiLanguage.T("Quelle fixiert") : UiLanguage.T("Quelle fixieren");
        GpsFilmstripFreezeToggle.ToolTip = _gpsFilmstripFrozen
            ? UiLanguage.T("Fixierung lösen: Filmstrip folgt wieder der Galerieauswahl.")
            : UiLanguage.T("Filmstrip-Auswahl festhalten. Neue Galerieauswahlen verändern dann nur die Karte.");
        GpsFilmstripCountText.Text =
            $"{GpsFilmstripList.SelectedItems.Count:N0}/{_gpsFilmstripEntries.Count:N0}";
        var source = GpsFilmstripList.SelectedItem as GpsFilmstripEntry;
        var selectedSources = GpsFilmstripList.SelectedItems.Count;
        GpsFilmstripToGalleryButton.IsEnabled = source is not null &&
            selectedSources == 1 &&
            _selectedImageIds.Count > 0 &&
            _gpsPoints.Any(p => p.Id == source.Id);
    }

    private void GpsFilmstripFreeze_Changed(object sender, RoutedEventArgs e)
    {
        if (_gpsFilmstripUpdating) return;
        _gpsFilmstripFrozen = GpsFilmstripFreezeToggle.IsChecked == true;
        _gpsFilmstripPointIds = null;
        if (!_gpsFilmstripFrozen)
        {
            _gpsFilmstripFocusActive = false;
            UpdateGpsFilmstrip();
            _ = RefreshGpsMapAsync();
        }
        UpdateGpsFilmstripControls();
    }

    private void GpsFilmstripToGallery_Click(object sender, RoutedEventArgs e)
    {
        if (GpsFilmstripList.SelectedItems.Count != 1 ||
            GpsFilmstripList.SelectedItem is not GpsFilmstripEntry source ||
            _selectedImageIds.Count == 0)
        {
            const string reason = "GPS-Kopie nicht gestartet: Genau eine GPS-Quelle und mindestens ein Galerieziel erforderlich.";
            GpsEditStatus.Text = UiLanguage.T(reason);
            StatusText.Text = UiLanguage.T(reason);
            PCasaDiagnostics.WriteMessage("GPS.Filmstrip.Rejected",
                $"Sources={GpsFilmstripList.SelectedItems.Count}; Targets={_selectedImageIds.Count}");
            return;
        }
        var point = _gpsPoints.FirstOrDefault(p => p.Id == source.Id);
        if (point is null)
        {
            const string reason = "GPS-Kopie nicht gestartet: Quellenkoordinaten sind nicht mehr verfügbar.";
            GpsEditStatus.Text = UiLanguage.T(reason);
            StatusText.Text = UiLanguage.T(reason);
            PCasaDiagnostics.WriteMessage("GPS.Filmstrip.Rejected",
                $"SourceId={source.Id}; Targets={_selectedImageIds.Count}; GPS point not present");
            return;
        }
        var operationKey = "gps:edit:" + Guid.NewGuid().ToString("N");
        PCasaDiagnostics.WriteMessage("GPS.Filmstrip.Requested",
            $"Key={operationKey}; SourceId={source.Id}; Targets={_selectedImageIds.Count}");
        _ = CommitGpsEditAsync(GpsMetadataRepository.EditMode.Replace,
            (point.Lat, point.Lon), operationKey: operationKey);
    }

    private void GpsFilmstrip_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Make standard Explorer Ctrl+A explicit even when the virtualized
        // film has only a small subset of its ListBoxItems realized.
        if (e.Key == Key.A && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            GpsFilmstripList.SelectAll();
            e.Handled = true;
        }
    }

    // A clicked cluster is a temporary VIEW of its photo identities, not a
    // new gallery selection or an additional query/scheduler. Reuse the one
    // existing filmstrip and its packed-thumbnail reader.
    private void ShowGpsPointGroup(HashSet<long> ids, long anchorId)
    {
        if (ids.Count == 0 || !ids.Contains(anchorId)) return;
        if (_gpsFilmstripFrozen)
        {
            // Clicking map clusters never replaces a pinned source set.
            HighlightGpsPointOnMap(anchorId);
            if (ids.Count == 1 && !_gpsFullscreen)
                ShowGpsPhotoPopup(anchorId);
            return;
        }
        _gpsFilmstripPointIds = ids;
        if (!_appearance.ShowGpsFilmstrip)
        {
            _appearance.ShowGpsFilmstrip = true;
            if (_appearance.ShowGpxImport)
            {
                _gpxUiUpdating = true;
                _appearance.ShowGpxImport = false;
                GpsGpxToggle.IsChecked = false;
                _gpxUiUpdating = false;
                ApplyGpsGpxVisibility();
                ClearGpxOverlay();
            }
            _gpsFilmstripUpdating = true;
            GpsFilmstripToggle.IsChecked = true;
            _gpsFilmstripUpdating = false;
            ApplyGpsFilmstripVisibility();
            SaveAppearance();
        }
        FocusGpsPhotoForDisplay(anchorId);
        GpsPhotoPopup.Visibility = Visibility.Collapsed;
        UpdateGpsFilmstrip();
        HighlightGpsPointOnMap(anchorId);
    }

    // A later successful replacement of the same photo must lift the
    // transient removal fence. The next ordinary catalog publication then
    // brings the newly valid GPS source back without inventing a second DB.
    private void QueueVerifiedGpsPresence(long imageId)
    {
        if (Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
            _gpsConfirmedRemovedIds.Remove(imageId)),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    // A completed original-file write may run on the scheduler worker. Queue
    // one coalesced WPF projection of verified IDs, never an extra writer.
    private void QueueVerifiedGpsRemoval(long imageId)
    {
        if (Dispatcher.HasShutdownStarted) return;
        lock (_gpsRemovalPresentationGate)
        {
            _gpsPendingVerifiedRemovals.Add(imageId);
            if (_gpsRemovalPresentationQueued) return;
            _gpsRemovalPresentationQueued = true;
        }
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            HashSet<long> removed;
            lock (_gpsRemovalPresentationGate)
            {
                removed = _gpsPendingVerifiedRemovals.ToHashSet();
                _gpsPendingVerifiedRemovals.Clear();
                _gpsRemovalPresentationQueued = false;
            }
            if (removed.Count == 0 || Dispatcher.HasShutdownStarted) return;
            _gpsConfirmedRemovedIds.UnionWith(removed);

            // The completed, catalog-verified edit removes photos/markers
            // NOW, while the usual final thumbnail-index reload may still
            // be queued behind scans. Failure/parked attempts never call here.
            RemoveGpsFilmstripEntries(removed);
            if (_gpsPoints.Any(point => removed.Contains(point.Id)))
            {
                _gpsPoints = _gpsPoints
                    .Where(point => !removed.Contains(point.Id)).ToList();
                ++_gpsPointRevision;
                ++_gpsQueryRevision; // discard stale in-flight GPS catalog reads
                _gpsPresentedClusters = [];
                _gpsLastMapSourceFocusId = null;
                _ = PublishGpsClustersAsync();
            }
            if (GpsFullscreenImageOverlay.Tag is long displayed &&
                removed.Contains(displayed))
                CloseGpsFullscreenImage();
            UpdateGpsFilmstripControls();
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    // Remove only verified GPS-free sources from the independent filmstrip
    // selection. Called after a committed original-file write, and again
    // when the regular catalog index reports that GPS has disappeared.
    private void RemoveGpsFilmstripEntries(IReadOnlySet<long> removedIds)
    {
        if (removedIds.Count == 0 ||
            !_gpsFilmstripEntries.Any(item => removedIds.Contains(item.Id)))
            return;
        _gpsFilmstripSelectedIds.ExceptWith(removedIds);
        _gpsFilmstripEntries = _gpsFilmstripEntries
            .Where(item => !removedIds.Contains(item.Id)).ToList();
        foreach (var id in removedIds)
        {
            _gpsFilmstripIndexes.Remove(id);
            _gpsFilmstripRequestedIds.Remove(id);
        }
        if (_gpsHighlightedImageId is long highlighted &&
            removedIds.Contains(highlighted))
        {
            _gpsHighlightedImageId = null;
            _gpsFilmstripFocusActive = false;
        }
        _gpsFilmstripUpdating = true;
        try
        {
            GpsFilmstripList.ItemsSource = _gpsFilmstripEntries;
            foreach (var item in _gpsFilmstripEntries.Where(item =>
                         _gpsFilmstripSelectedIds.Contains(item.Id)))
                GpsFilmstripList.SelectedItems.Add(item);
        }
        finally { _gpsFilmstripUpdating = false; }
        UpdateGpsFilmstripControls();
    }

    // Called from the same catalog selection publication as the map markers.
    // Image IDs and their selection are stable across index reloads. Never
    // detach the virtualized ListBox when its member IDs are unchanged.
    private void UpdateGpsFilmstrip()
    {
        // Once a fresh catalog index independently confirms the missing
        // GPS status, the temporary verified-write fence is no longer needed.
        if (_gpsConfirmedRemovedIds.Count > 0 &&
            !ReferenceEquals(_gpsFilmstripStatusIndex, _browseIndex))
            foreach (var indexed in _browseIndex)
                if (!indexed.HasGps)
                    _gpsConfirmedRemovedIds.Remove(indexed.ImageId);

        if (_gpsFilmstripFrozen)
        {
            if (!ReferenceEquals(_gpsFilmstripStatusIndex, _browseIndex) ||
                _gpsConfirmedRemovedIds.Count != 0)
            {
                var visible = _gpsFilmstripEntries.ToDictionary(item => item.Id);
                var removed = _gpsConfirmedRemovedIds.ToHashSet();
                bool changed = false;
                foreach (var index in _browseIndex)
                    if (visible.TryGetValue(index.ImageId, out var item))
                    {
                        item.Name = index.FileName;
                        if (_gpsFilmstripIndexes.TryGetValue(item.Id, out var prior) &&
                            !BrowseThumbnailPageCache.SameThumbnailContent(prior, index))
                        {
                            item.Bitmap = null;
                            changed = true;
                        }
                        _gpsFilmstripIndexes[item.Id] = index;
                        item.UpdateStatus(index,_rawOutputOptions.ShowDeveloped,_rawOutputOptions.ShowPanoramaSources);
                        if (!index.HasGps) removed.Add(item.Id);
                    }
                RemoveGpsFilmstripEntries(removed);
                if (changed)
                {
                    ++_gpsFilmstripRevision;
                    _gpsFilmstripRequestedIds.Clear();
                    var frozenPending = _gpsFilmstripEntries
                        .Where(item => item.Bitmap is null && _gpsFilmstripIndexes.ContainsKey(item.Id))
                        .Take(MaximumGpsFilmstripPhotos)
                        .Select(item => (item, _gpsFilmstripIndexes[item.Id])).ToList();
                    foreach (var (item, _) in frozenPending) _gpsFilmstripRequestedIds.Add(item.Id);
                    if (frozenPending.Count > 0) _ = LoadGpsFilmstripBitmapsAsync(frozenPending, _gpsFilmstripRevision);
                }
                _gpsFilmstripStatusIndex = _browseIndex;
            }
            foreach (var item in _gpsFilmstripEntries)
                item.ShowIcons = _appearance.ShowThumbnailIcons;
            UpdateGpsFilmstripControls();
            return;
        }

        if (_sidebarMode != "GPS" || !_appearance.ShowGpsFilmstrip)
        {
            ++_gpsFilmstripRevision;
            _gpsFilmstripEntries = [];
            _gpsFilmstripSelectedIds.Clear();
            _gpsFilmstripIndexes.Clear();
            _gpsFilmstripRequestedIds.Clear();
            _gpsFilmstripStatusIndex = null;
            _gpsFilmstripUpdating = true;
            try { GpsFilmstripList.ItemsSource = null; }
            finally { _gpsFilmstripUpdating = false; }
            UpdateGpsFilmstripControls();
            return;
        }

        var selected = _gpsFilmstripPointIds ?? _selectedImageIds.ToHashSet();
        var oldEntries = _gpsFilmstripEntries.ToDictionary(item => item.Id);
        bool contentChanged = false;
        var entries = new List<GpsFilmstripEntry>();
        var indexes = new Dictionary<long, BrowseThumbnailIndexEntry>();
        for (var i = 0; i < _browseIndex.Count; i++)
        {
            if (_gpsFilmstripPointIds is null &&
                entries.Count >= MaximumGpsFilmstripPhotos) break;
            var index = _browseIndex[i];
            if (!selected.Contains(index.ImageId) || !index.HasGps ||
                _gpsConfirmedRemovedIds.Contains(index.ImageId))
                continue;
            // Retaining the same object also retains pending decoded bitmap
            // updates and WPF realized item/scroll/selection state.
            if (!oldEntries.TryGetValue(index.ImageId, out var item))
                item = new GpsFilmstripEntry
                {
                    Id = index.ImageId,
                    Name = index.FileName,
                    ShowIcons = _appearance.ShowThumbnailIcons
                };
            item.Name = index.FileName;
            if (_gpsFilmstripIndexes.TryGetValue(item.Id, out var prior) &&
                !BrowseThumbnailPageCache.SameThumbnailContent(prior, index))
            {
                item.Bitmap = null;
                contentChanged = true;
            }
            item.UpdateStatus(index,_rawOutputOptions.ShowDeveloped,_rawOutputOptions.ShowPanoramaSources);
            item.ShowIcons = _appearance.ShowThumbnailIcons;
            entries.Add(item);
            indexes[item.Id] = index;
            if (item.Bitmap is null &&
                _browsePageCache?.TryGetByIdentity(index, out var cached) == true)
                item.Bitmap = cached;
        }

        var unchanged = entries.Count == _gpsFilmstripEntries.Count &&
            entries.Select(item => item.Id)
                .SequenceEqual(_gpsFilmstripEntries.Select(item => item.Id));
        if (contentChanged && unchanged)
        {
            ++_gpsFilmstripRevision;
            _gpsFilmstripRequestedIds.Clear();
        }
        if (!unchanged)
        {
            // A changed source set is a new page/thumbnail generation;
            // unchanged source sets must NOT cancel in-flight page reads.
            ++_gpsFilmstripRevision;
            _gpsFilmstripEntries = entries;
            _gpsFilmstripSelectedIds.IntersectWith(entries.Select(item => item.Id));
            if (_gpsFilmstripSelectedIds.Count == 0)
            {
                var focused = entries.FirstOrDefault(item =>
                    item.Id == _gpsHighlightedImageId)
                    ?? entries.FirstOrDefault(item =>
                        item.Id == _gallerySelection.FocusedId);
                if (focused is not null)
                    _gpsFilmstripSelectedIds.Add(focused.Id);
            }
            _gpsFilmstripRequestedIds.Clear();
            _gpsFilmstripUpdating = true;
            try
            {
                GpsFilmstripList.ItemsSource = entries;
                foreach (var item in entries.Where(item =>
                             _gpsFilmstripSelectedIds.Contains(item.Id)))
                    GpsFilmstripList.SelectedItems.Add(item);
            }
            finally { _gpsFilmstripUpdating = false; }
        }

        _gpsFilmstripIndexes.Clear();
        foreach (var (id, index) in indexes)
            _gpsFilmstripIndexes[id] = index;
        _gpsFilmstripStatusIndex = _browseIndex;
        UpdateGpsFilmstripControls();
        GpsFilmstripToggle.ToolTip = UiLanguage.T("GPS Filmstrip") +
            (_gpsFilmstripPointIds is null ? "" :
                $" · {selected.Count:N0} Fotos am Kartenpunkt") +
            (_gpsFilmstripPointIds is null &&
             selected.Count > MaximumGpsFilmstripPhotos ? " (max. 160)" : "");

        var pending = new List<(GpsFilmstripEntry Item, BrowseThumbnailIndexEntry Index)>();
        for (var i = 0; i < entries.Count; i++)
        {
            var item = entries[i];
            if (item.Bitmap is null &&
                (_gpsFilmstripPointIds is null ||
                 i < MaximumGpsFilmstripPhotos) &&
                _gpsFilmstripRequestedIds.Add(item.Id))
                pending.Add((item, indexes[item.Id]));
        }
        if (pending.Count != 0)
            _ = LoadGpsFilmstripBitmapsAsync(pending, _gpsFilmstripRevision);
    }

    private async Task LoadGpsFilmstripBitmapsAsync(
        List<(GpsFilmstripEntry Item, BrowseThumbnailIndexEntry Index)> pending,
        long revision)
    {
        try
        {
            // Read-only packed thumbnails are part of the foreground
            // presentation and never contend with scheduler P0-P4 work.
            var images = await _galleryCatalogReader.ReadAsync(
                token =>
                {
                    using var reader = new PackedThumbnailReader(_browseCacheRepository);
                    var locations = _browseCacheRepository?.ResolveThumbnailLocations(
                        pending.Select(item => item.Index).ToArray(), token);
                    var result = new List<(GpsFilmstripEntry Item, BitmapSource Bitmap)>();
                    foreach (var (item, index) in pending)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            if (locations is not null && !locations.TryGetValue(index.ImageId, out var resolved))
                                continue;
                            if (reader.Load(locations is null ? index : locations[index.ImageId], token) is { } bitmap)
                                result.Add((item, bitmap));
                        }
                        catch (System.IO.IOException) { /* missing local packed cache */ }
                    }
                    return result;
                },
                () => revision == _gpsFilmstripRevision &&
                    _sidebarMode == "GPS" && _appearance.ShowGpsFilmstrip);
            if (revision != _gpsFilmstripRevision || _sidebarMode != "GPS" ||
                !_appearance.ShowGpsFilmstrip) return;
            foreach (var (item, bitmap) in images)
                item.Bitmap = bitmap;
            // The map-click photo popup and the filmstrip share the same
            // asynchronous packed-thumbnail reader. A click can arrive
            // before the bitmap is decoded; update its preview when ready,
            // even though the filmstrip has been opened for that point.
            if (GpsPhotoPopup.IsVisible &&
                GpsPhotoPopup.Tag is long imageId)
            {
                var popupItem = _gpsFilmstripEntries.FirstOrDefault(i => i.Id == imageId);
                if (popupItem?.Bitmap is { } bmp)
                {
                    GpsPhotoPreview.Source = bmp;
                    GpsPhotoPreview.Visibility = Visibility.Visible;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("GPS.Filmstrip", ex);
        }
    }

    private void GpsFilmstrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_gpsFilmstripUpdating) return;
        foreach (var removedSource in e.RemovedItems.OfType<GpsFilmstripEntry>())
            _gpsFilmstripSelectedIds.Remove(removedSource.Id);
        foreach (var addedSource in e.AddedItems.OfType<GpsFilmstripEntry>())
            _gpsFilmstripSelectedIds.Add(addedSource.Id);
        UpdateGpsFilmstripControls();

        // Explorer multi-selection: added items identify the last explicitly
        // focused source. The selection can contain many independently of
        // the gallery; the MAP still previews only this one source.
        var item = e.AddedItems.OfType<GpsFilmstripEntry>().LastOrDefault()
            ?? GpsFilmstripList.SelectedItem as GpsFilmstripEntry;
        if (item is null)
        {
            _gpsFilmstripFocusActive = false;
            _gpsHighlightedImageId = null;
            _ = RefreshGpsMapAsync();
            return;
        }
        FocusGpsPhotoForDisplay(item.Id);
        // WPF may deliver a deferred SelectionChanged after a map marker
        // rebuilt the filmstrip. Do not dismiss the popup for that SAME
        // marker: it was explicitly opened by the user's map click.
        // A genuinely different filmstrip photo still closes the old popup.
        if (GpsPhotoPopup.Tag is not long popupId || popupId != item.Id)
            GpsPhotoPopup.Visibility = Visibility.Collapsed;
        _gpsFilmstripFocusActive = true;
        _ = RefreshGpsMapAsync();
        // Only an ALREADY OPEN image follows a source click. The normal
        // gallery selection remains intact even with Ctrl/Shift/Ctrl+A.
        if (GpsFullscreenImageOverlay.Visibility == Visibility.Visible &&
            GpsFullscreenImageOverlay.Tag is long shownId && shownId != item.Id)
            ShowGpsFullscreenImage(item.Id);
    }

    private void GpsFilmstrip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // Clicking the already selected source must still refocus its map
        // position after changing the gallery selection.
        if (_gpsFilmstripFocusActive ||
            GpsFilmstripList.SelectedItem is not GpsFilmstripEntry item)
            return;
        FocusGpsPhotoForDisplay(item.Id);
        _gpsFilmstripFocusActive = true;
        _ = RefreshGpsMapAsync();
    }

    private void GpsFilmstrip_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GpsFilmstripList.SelectedItem is not GpsFilmstripEntry item) return;
        // Never route through BrowseSurface_ImageOpened here: its
        // SelectViewerImage deliberately replaces the multiple selection.
        // The one in-place GPS photo display stays open and subsequent
        // single clicks on filmstrip photos replace its image.
        if (GpsFullscreenImageOverlay.Visibility != Visibility.Visible ||
            GpsFullscreenImageOverlay.Tag is not long displayedId ||
            displayedId != item.Id)
            ShowGpsFullscreenImage(item.Id);
    }

    private void GpsFilmstrip_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // The virtualizing WPF strip owns its scroll position; scrolling must
        // never change the gallery selection or map viewport. Load only the
        // newly visible page for point groups, never thousands of bitmaps.
        if ((!_gpsFilmstripFrozen && _gpsFilmstripPointIds is null) ||
            !_appearance.ShowGpsFilmstrip ||
            _gpsFilmstripEntries.Count == 0 || e.HorizontalChange == 0)
            return;
        var first = Math.Clamp((int)Math.Floor(e.HorizontalOffset) - 8,
            0, _gpsFilmstripEntries.Count - 1);
        var count = Math.Clamp((int)Math.Ceiling(e.ViewportWidth) + 16, 40, 96);
        var pending = new List<(GpsFilmstripEntry Item, BrowseThumbnailIndexEntry Index)>();
        for (var i = first; i < Math.Min(_gpsFilmstripEntries.Count, first + count); i++)
        {
            var item = _gpsFilmstripEntries[i];
            if (item.Bitmap is not null ||
                !_gpsFilmstripIndexes.TryGetValue(item.Id, out var index) ||
                !_gpsFilmstripRequestedIds.Add(item.Id))
                continue;
            pending.Add((item, index));
        }
        if (pending.Count > 0)
            _ = LoadGpsFilmstripBitmapsAsync(pending, _gpsFilmstripRevision);
    }
}


