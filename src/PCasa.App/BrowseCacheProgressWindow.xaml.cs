using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PCasa.App.Services;

namespace PCasa.App;

public partial class BrowseCacheProgressWindow : Window
{
    private readonly ThumbnailImageLoader _loader = new();
    private readonly CancellationTokenSource _previewLifetime = new();
    private DateTime _lastPreviewUpdate = DateTime.MinValue;
    private bool _previewBusy;
    private long _previewRevision;
    private string? _displayedPreviewImagePath;
    private string? _pendingLocalPreviewPath;
    private string? _pendingOriginalPreviewPath;
    private bool _finished;
    public event EventHandler? ProgressPresentationChanged;
    // MainWindow owns this preference beyond any presenter lifetime.
    public event Action<bool>? UserHiddenChanged;
    public void SetUserHidden(bool hidden)
    {
        _hiddenByUser = hidden;
        if (hidden && IsVisible) Hide();
    }
    public bool IsManualPresentationActive => _manualPresentationActive;
    public string ProgressStatusText =>
        PhaseText.Text + (string.IsNullOrWhiteSpace(CountText.Text)
            ? string.Empty : " · " + CountText.Text) +
        (TransferOutcomeText.Visibility==Visibility.Visible?" · "+TransferOutcomeText.Text:"");

    private void SetTransferOutcome(string? text)
    {
        bool show=!string.IsNullOrEmpty(text);
        TransferOutcomeText.Text=text??string.Empty;
        TransferOutcomeText.ToolTip=text;
        var visibility=show?Visibility.Visible:Visibility.Collapsed;
        if(TransferOutcomeText.Visibility==visibility)return;
        TransferOutcomeText.Visibility=visibility;
        // Only transfer jobs need the extra row. Other progress surfaces
        // retain their original compact height and monitor anchoring.
        if(show){MaxHeight=92;MinHeight=92;Height=92;}
        else{MinHeight=76;MaxHeight=76;Height=76;}
        if(IsLoaded&&Owner is not null)PositionOnOwnerMonitor();
    }

    private void PublishProgressStatus()
        => ProgressPresentationChanged?.Invoke(this, EventArgs.Empty);

    private bool _manualPresentationActive;
    // Backup is a manual P0 task. When the worker really reports progress,
    // its progress is shown ahead of a queued/interrupted NAS scan.
    // The user's Hide preference is respected.
    private object? _databaseBackupOwner;
    private DatabaseBackupProgress? _databaseBackupProgress;
    private bool _databaseBackupRunning;
    // Presentation-only: actual NAS work may replace a waiting manual caption.
    private bool _showingScanDuringManualWait;
    public bool ShowingScanDuringManualWait => _showingScanDuringManualWait;
    private string? _manualCurrentImagePath;
    // Preserve the latest authoritative manual scheduler snapshot while a
    // database backup temporarily owns the shared progress presenter.
    private SchedulerJobSnapshot? _lastManualSnapshot;
    private string? _lastManualTitle;
    private string? _lastManualDirectory;
    private int _lastManualConfirmedProcessed;
    private bool _finishRequestedWhileManual;

    // Background projection only; PCasaScheduler remains sole job owner.
    // A queued cache phase MUST NOT displace a running scan. A completed
    // scan MUST NOT be restored from a stale progress snapshot after P0 work.
    private bool _scanPhaseActive;
    private object? _activeScanOwner;
    private readonly HashSet<object> _cachePhaseOwners = new();
    private object? _cacheProgressOwner;
    private ScanProgress? _lastScanProgress;
    private string? _scanPhaseOverride;
    private BrowseCacheBuildProgress? _lastCacheProgress;
    // Owned borderless WPF windows can lose their rendered composition when
    // the taskbar minimizes/restores the owner. Restore only an intentionally
    // visible progress window; a user-hidden background window must stay hidden.
    private bool _hiddenByUser;
    private bool _ownerWasMinimized;
    private bool _restoreAfterOwnerMinimize;
    private bool _hasScreenPlacement;
    private bool _placingWindow;
    private bool _anchorScheduled;
    private bool _verticalDragActive;
    private bool _verticalPositionAdjusted;
    private double _dragStartPointerY;
    private double _dragStartTop;
    private double _workTop;
    private double _workBottom;
    private FrameworkElement? _galleryScrollbar;
    private FrameworkElement? _workspace;
    private FrameworkElement? _rightSidebar;
    private Rect _lastScrollbarBounds = Rect.Empty;
    private Rect _lastWorkspaceBounds = Rect.Empty;
    private bool _lastSidebarVisible;
    private const double WindowRightGap = 12;
    private const double ScrollbarGap = 4;

    public BrowseCacheProgressWindow()
    {
        InitializeComponent();
        Loaded += ProgressWindow_Loaded;
    }

    private void ProgressWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (Owner is null) return;
        Loaded -= ProgressWindow_Loaded;
        _galleryScrollbar = Owner.FindName("PicasaGalleryScrollBar") as FrameworkElement;
        _workspace = Owner.FindName("BrowseWorkspaceGrid") as FrameworkElement;
        _rightSidebar = Owner.FindName("InfoSidebarPanel") as FrameworkElement;
        PositionOnOwnerMonitor();
        Owner.LocationChanged += Owner_LocationChanged;
        Owner.SizeChanged += Owner_SizeChanged;
        Owner.StateChanged += Owner_StateChanged;
        Owner.LayoutUpdated += Owner_LayoutUpdated;
    }

    private void PositionOnOwnerMonitor()
    {
        if (Owner is null || !IsLoaded || Owner.WindowState == WindowState.Minimized) return;
        var bounds = GetOwnerBounds(_workspace);
        if (bounds.IsEmpty) return; // wait for the first measured workspace
        var toDip = PresentationSource.FromVisual(Owner)?
            .CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var topLeft = toDip.Transform(Owner.PointToScreen(bounds.TopLeft));
        var bottomRight = toDip.Transform(Owner.PointToScreen(bounds.BottomRight));

        var previousVerticalOffset = Top - _workTop;
        var retainManualTop = _hasScreenPlacement && _verticalPositionAdjusted;
        _workTop = topLeft.Y;
        _workBottom = bottomRight.Y;
        Top = Math.Clamp(retainManualTop ? _workTop + previousVerticalOffset
                : _workTop + 0.75 * Math.Max(0, _workBottom - _workTop - Height),
            _workTop, Math.Max(_workTop, _workBottom - Height));

        var bar = GetOwnerBounds(_galleryScrollbar);
        var sidebarVisible = _rightSidebar?.IsVisible == true;
        var right = bottomRight.X - WindowRightGap;
        if (!sidebarVisible && !bar.IsEmpty)
            right = Math.Min(right, toDip.Transform(Owner.PointToScreen(bar.TopLeft)).X - ScrollbarGap);
        Left = Math.Max(topLeft.X, right - Width);

        _lastWorkspaceBounds = bounds;
        _lastScrollbarBounds = bar;
        _lastSidebarVisible = sidebarVisible;
        _hasScreenPlacement = true;
    }

    private Rect GetOwnerBounds(FrameworkElement? element)
    {
        if (Owner is null || element is not { IsLoaded: true, IsVisible: true } ||
            element.ActualWidth <= 0 || element.ActualHeight <= 0 || !element.IsDescendantOf(Owner))
            return Rect.Empty;
        return element.TransformToAncestor(Owner).TransformBounds(
            new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    }

    private void Owner_LayoutUpdated(object? sender, EventArgs e)
    {
        if (_placingWindow || _verticalDragActive || _finished ||
            Owner?.WindowState == WindowState.Minimized) return;
        if (!_lastWorkspaceBounds.Equals(GetOwnerBounds(_workspace)) ||
            !_lastScrollbarBounds.Equals(GetOwnerBounds(_galleryScrollbar)) ||
            _lastSidebarVisible != (_rightSidebar?.IsVisible == true))
            ScheduleOwnerReanchor();
    }

    private void Owner_LocationChanged(object? sender, EventArgs e)
        => ScheduleOwnerReanchor();

    private void Owner_SizeChanged(object sender, SizeChangedEventArgs e)
        => ScheduleOwnerReanchor();

    private void Owner_StateChanged(object? sender, EventArgs e)
    {
        if (_finished || Owner is null) return;
        if (Owner.WindowState == WindowState.Minimized)
        {
            _ownerWasMinimized = true;
            _restoreAfterOwnerMinimize = !_hiddenByUser;
            // WPF may already have hidden an owned window by this point.
            // Explicitly hiding here makes the state transition deterministic.
            if (_restoreAfterOwnerMinimize && IsVisible) Hide();
            return;
        }

        if (!_ownerWasMinimized)
        {
            ScheduleOwnerReanchor();
            return;
        }

        _ownerWasMinimized = false;
        var restore = _restoreAfterOwnerMinimize && !_hiddenByUser;
        _restoreAfterOwnerMinimize = false;
        if (!restore)
        {
            ScheduleOwnerReanchor();
            return;
        }

        // Wait until Windows has restored the owner's HWND and WPF has
        // processed its StateChanged/SizeChanged events. Re-show the SAME
        // progress window, preserving scan text, thumbnail and job identity.
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_finished || Owner is null ||
                Owner.WindowState == WindowState.Minimized || _hiddenByUser)
                return;
            if (IsVisible) Hide();
            Show();
            PositionOnOwnerMonitor();
            InvalidateMeasure();
            InvalidateVisual();
            UpdateLayout();
        }), DispatcherPriority.ContextIdle);
    }

    private void ScheduleOwnerReanchor()
    {
        if (_anchorScheduled || _placingWindow || _verticalDragActive ||
            _finished || Owner is null)
            return;
        _anchorScheduled = true;
        // WPF SizeChanged can precede final maximized-window layout. Re-anchor
        // at Loaded priority after the owner's new bounds become available.
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            _anchorScheduled = false;
            if (_finished || Owner is null || !IsLoaded) return;
            _placingWindow = true;
            try { PositionOnOwnerMonitor(); }
            finally { _placingWindow = false; }
        }), DispatcherPriority.Loaded);
    }

    // Manual work overrides the presentation of any preempted scan, using
    // the scheduler's own job state and progress. Underlying scanner status
    // remains in the scheduler and resumes without a competing UI model.
    public void BeginDatabaseBackup(object owner)
    {
        if (_finished || Dispatcher.HasShutdownStarted) return;
        _databaseBackupOwner = owner;
        _databaseBackupRunning = false;
        _databaseBackupProgress = new DatabaseBackupProgress(
            "Sicherung wartet auf Scheduler", 0, 0);
        ShowDatabaseBackupIfIdle();
    }

    public void UpdateDatabaseBackup(object owner, DatabaseBackupProgress value)
    {
        if (!ReferenceEquals(_databaseBackupOwner, owner) ||
            _finished || Dispatcher.HasShutdownStarted) return;
        _databaseBackupProgress = value;
        _databaseBackupRunning = true;
        ShowDatabaseBackupIfIdle();
    }

    public void EndDatabaseBackup(object owner)
    {
        if (!ReferenceEquals(_databaseBackupOwner, owner)) return;
        _databaseBackupOwner = null;
        _databaseBackupProgress = null;
        _databaseBackupRunning = false;
        if (_scanPhaseActive && _lastScanProgress is { } scan)
        {
            ShowScanProgress(scan);
            RevealActiveProgress();
        }
        else if (_manualPresentationActive && _lastManualSnapshot is { } manual)
        {
            // The backup had hidden manual updates, not stopped their owner.
            // Re-render its latest genuine scheduler state immediately.
            UpdateManualOperationWithContext(manual, _lastManualTitle,
                _lastManualDirectory, _lastManualConfirmedProcessed);
            RevealActiveProgress();
        }
        else if (_cachePhaseOwners.Count > 0 && _lastCacheProgress is { } cache)
        {
            ShowCacheProgress(cache);
            PublishProgressStatus();
            RevealActiveProgress();
        }
        else if (!_manualPresentationActive)
            ClearInactivePresentation();
    }

    private void ShowDatabaseBackupIfIdle()
    {
        if (_databaseBackupProgress is not { } progress) return;
        // A QUEUED backup must not hide existing progress. A RUNNING backup
        // must be visible, even when a preempted scan retains its waiting UI.
        if (!_databaseBackupRunning &&
            (_manualPresentationActive || _scanPhaseActive ||
             (_cachePhaseOwners.Count > 0 && _lastCacheProgress is not null)))
            return;
        SetTransferOutcome(null);
        PhaseText.Text = UiLanguage.T(progress.Phase);
        Progress.IsIndeterminate = progress.TotalBytes <= 0;
        if (progress.TotalBytes > 0)
        {
            Progress.Maximum = 100;
            Progress.Value = 100.0 *
                Math.Clamp(progress.ProcessedBytes, 0, progress.TotalBytes) /
                progress.TotalBytes;
            CountText.Text = UiLanguage.Format(
                "{0:N1} / {1:N1} MB · {2:N0} / {3:N0} Dateien",
                progress.ProcessedBytes / 1048576.0,
                progress.TotalBytes / 1048576.0,
                progress.ProcessedFiles, progress.TotalFiles);
        }
        else
            CountText.Text = UiLanguage.T("Vorbereitung");
        CountText.ToolTip = UiLanguage.T(
            "Gesamtgröße der unkomprimierten Datenbank und Vorschaudateien");
        CurrentFileText.Text = progress.CurrentFile is null
            ? UiLanguage.T("Datenbank und Vorschaudaten")
            : Path.GetFileName(progress.CurrentFile);
        CurrentFileText.ToolTip = progress.CurrentFile;
        FolderPathText.Text = progress.CurrentFile is null ? string.Empty :
            Path.GetDirectoryName(progress.CurrentFile) ?? string.Empty;
        FolderPathText.ToolTip = progress.CurrentFile;
        InvalidateProgressPreview();
        PublishProgressStatus();
        RevealActiveProgress();
    }

    private Action? _manualCancellation;
    public void SetManualCancellation(Action? cancel)
    {
        _manualCancellation=cancel;
        ManualCancelButton.Visibility=cancel is null?Visibility.Collapsed:Visibility.Visible;
        ManualCancelButton.IsEnabled=true;
    }
    private void ManualCancel_Click(object sender,RoutedEventArgs e)
    {
        ManualCancelButton.IsEnabled=false;
        _manualCancellation?.Invoke();
    }

    public void BeginManualOperation(string name, int total)
    {
        if (_finished || Dispatcher.HasShutdownStarted) return;
        _manualPresentationActive = true;
        _showingScanDuringManualWait = false;
        _lastManualSnapshot = null;
        _lastManualTitle = null;
        _lastManualDirectory = null;
        _lastManualConfirmedProcessed = 0;
        if (_databaseBackupRunning) return;
        // A new manual action is NOT permission to undo the user's Hide.
        SetTransferOutcome(null);
        PhaseText.Text = UiLanguage.T(name) + " · " + UiLanguage.T("wartet");
        Progress.IsIndeterminate = true;
        CountText.Text = $"0 / {total:N0}";
        CurrentFileText.Text = UiLanguage.T("Warte auf Scheduler");
        CurrentFileText.ToolTip = null;
        FolderPathText.Text = string.Empty;
        FolderPathText.ToolTip = null;
        _manualCurrentImagePath = null;
        InvalidateProgressPreview();
        RevealActiveProgress();
        PublishProgressStatus();
    }

    // Preserve the existing simple API; the directory-aware projection
    // is used only by the common MainWindow progress owner.
    public void UpdateManualOperation(SchedulerJobSnapshot progress)
        => UpdateManualOperationWithContext(progress);

    public void UpdateManualOperationWithContext(SchedulerJobSnapshot progress,
        string? title = null, string? directory = null, int confirmedProcessed = 0)
    {
        if (_finished || !_manualPresentationActive ||
            Dispatcher.HasShutdownStarted) return;
        _lastManualSnapshot = progress;
        _lastManualTitle = title;
        _lastManualDirectory = directory;
        _lastManualConfirmedProcessed = confirmedProcessed;
        if (_showingScanDuringManualWait || _databaseBackupRunning) return;

        SetTransferOutcome(progress.TransferOutcome is { } outcome
            ?MainWindow.FormatGalleryTransferOutcome(outcome,title=="Bilder verschieben"||title==UiLanguage.T("Bilder verschieben")):null);
        // YieldRequested and Queued are the SAME waiting condition once a
        // worker releases its lane. The taskmanager also calls it "Wartet".
        // Do not mislabel a restored, nonrunning scan as "paused" work.
        var waiting = progress.State == SchedulerJobState.Queued ||
            (progress.State == SchedulerJobState.YieldRequested && !progress.SessionWrite);
        var phase = UiLanguage.T(waiting
            ? title ?? progress.Phase ?? "Dateioperation läuft"
            : progress.Phase ?? title ?? "Dateioperation läuft");
        PhaseText.Text = waiting
            ? phase + " · " + UiLanguage.T("wartet")
            : phase;

        // Snapshot counters are volatile after restart. The SAME durable
        // per-job scan receipt used by the taskmanager supplies the minimum
        // confirmed count until the scanner publishes its first callback.
        // Directory receipts count compared names, not processed images.
        // For a refresh the live difference processor is authoritative.
        var processed = progress.Phase == "Ordner aktualisieren" ||
            (progress.Phase is null && title == "Ordner aktualisieren")
            ? progress.Processed : Math.Max(progress.Processed, confirmedProcessed);
        Progress.IsIndeterminate = progress.Total == 0;
        if (progress.Total > 0)
        {
            Progress.Maximum = progress.Total;
            Progress.Value = Math.Min(progress.Total, processed);
            CountText.Text = $"{processed:N0} / {progress.Total:N0}";
        }
        else
            CountText.Text = UiLanguage.Format(progress.Phase is "Bilder einlesen" or "Ordner aktualisieren"
                ? "{0:N0} eingelesen" : "{0:N0} geprüft", processed);

        // A yielded scan still has a last filename, but it is no longer
        // processing that file. Waiting views show the immutable recipe's
        // directory and never claim an old thumbnail is currently active.
        if (waiting || progress.CurrentPath is not { Length: > 0 })
        {
            _manualCurrentImagePath = null;
            CurrentThumbnail.Source = null;
            CurrentFileText.ToolTip = null;
            FolderPathText.ToolTip = directory;
            if (waiting && !string.IsNullOrWhiteSpace(directory))
            {
                var trimmed = Path.TrimEndingDirectorySeparator(directory);
                CurrentFileText.Text = Path.GetFileName(trimmed);
                if (string.IsNullOrWhiteSpace(CurrentFileText.Text))
                    CurrentFileText.Text = trimmed;
                FolderPathText.Text = Path.GetDirectoryName(trimmed) ?? trimmed;
            }
            else
            {
                CurrentFileText.Text = progress.State switch
                {
                    SchedulerJobState.Running => UiLanguage.T("Auftrag wird bearbeitet"),
                    SchedulerJobState.Failed => progress.Error ?? UiLanguage.T("Auftrag fehlgeschlagen"),
                    _ => UiLanguage.T("Warte auf Scheduler")
                };
                FolderPathText.Text = directory ?? string.Empty;
            }
            PublishProgressStatus();
            return;
        }

        if (!string.Equals(_manualCurrentImagePath, progress.CurrentPath,
                StringComparison.OrdinalIgnoreCase))
        {
            _manualCurrentImagePath = progress.CurrentPath;
            CurrentThumbnail.Source = null;
        }
        CurrentFileText.Text = Path.GetFileName(progress.CurrentPath);
        CurrentFileText.ToolTip = progress.CurrentPath;
        FolderPathText.Text = Path.GetDirectoryName(progress.CurrentPath)
            ?? string.Empty;
        FolderPathText.ToolTip = progress.CurrentPath;
        PublishProgressStatus();
    }

    // A thumbnail from PCasa's local browse-cache may arrive after the
    // original has advanced. Never display a preview for a different file.
    public void ShowManualThumbnail(string originalPath,
        System.Windows.Media.Imaging.BitmapSource? thumbnail)
    {
        if (!_manualPresentationActive || _finished || _databaseBackupRunning ||
            _showingScanDuringManualWait ||
            !string.Equals(_manualCurrentImagePath, originalPath,
                StringComparison.OrdinalIgnoreCase)) return;
        CurrentThumbnail.Source = thumbnail;
    }

    // Tag writers often submit many separate durable packages. Show the
    // entire currently active tag-writing series, not just the most recently
    // scheduled package. This changes presentation only; the scheduler still
    // owns every job and its persisted position.
    public void UpdateTagAggregateProgress(int processed, int total)
    {
        if (_finished || !_manualPresentationActive ||
            Dispatcher.HasShutdownStarted || _showingScanDuringManualWait ||
            _databaseBackupRunning) return;
        total = Math.Max(0, total);
        processed = Math.Clamp(processed, 0, total);
        Progress.IsIndeterminate = total == 0;
        if (total > 0)
        {
            Progress.Maximum = total;
            Progress.Value = processed;
        }
        CountText.Text = $"{processed:N0} / {total:N0}";
        CountText.ToolTip =
            UiLanguage.T("Gesamtfortschritt aller Tag-Pakete dieser Arbeitsserie");
        PublishProgressStatus();
    }

    public void EndManualOperation()
    {
        if (!_manualPresentationActive) return;
        SetManualCancellation(null);
        _manualPresentationActive = false;
        _showingScanDuringManualWait = false;
        _lastManualSnapshot = null;
        _lastManualTitle = null;
        _lastManualDirectory = null;
        _lastManualConfirmedProcessed = 0;
        if (_databaseBackupRunning)
        {
            ShowDatabaseBackupIfIdle();
            return;
        }
        _manualCurrentImagePath = null;
        if (_finishRequestedWhileManual)
        {
            _finishRequestedWhileManual = false;
            Finish();
            return;
        }

        // Restore ACTUALLY active work, never the last finished operation.
        // Manual P0 has ended, so the underlying scan has first priority
        // over cache building. A queued cache job does not hide live scans.
        if (_scanPhaseActive && _lastScanProgress is { } scan)
        {
            ShowScanProgress(scan);
            RevealActiveProgress();
        }
        else if (_cachePhaseOwners.Count > 0 && _lastCacheProgress is { } cache)
        {
            ShowCacheProgress(cache);
            PublishProgressStatus();
            RevealActiveProgress();
        }
        else
        {
            ClearInactivePresentation();
        }
    }

    private void RevealActiveProgress()
    {
        if (_hiddenByUser || IsVisible || _finished ||
            Owner?.WindowState == WindowState.Minimized)
            return;
        Show();
    }

    private void ClearInactivePresentation()
    {
        SetTransferOutcome(null);
        // A cache/scan completing during a backup restores the still-live
        // backup rather than hiding the one progress presenter.
        if (_databaseBackupProgress is not null)
        {
            ShowDatabaseBackupIfIdle();
            return;
        }
        PhaseText.Text = string.Empty;
        CountText.Text = string.Empty;
        CountText.ToolTip = null;
        Progress.IsIndeterminate = false;
        Progress.Value = 0;
        CurrentFileText.Text = string.Empty;
        CurrentFileText.ToolTip = null;
        FolderPathText.Text = string.Empty;
        FolderPathText.ToolTip = null;
        InvalidateProgressPreview();
        // No status notification: the completed manual job already set its
        // result caption. Publishing an empty progress label erases it.
        if (IsVisible) Hide();
    }

    // Only worker progress, not a queued scheduler request, activates a scan.
    // The source token prevents a completed scan from hiding a newer one.
    public void UpdateScan(ScanProgress progress,
        bool showWhileManualWaiting = false, object? scanOwner = null,
        string? phaseOverride = null)
    {
        if (_finished || Dispatcher.HasShutdownStarted) return;
        _scanPhaseActive = true;
        _activeScanOwner = scanOwner;
        _lastScanProgress = progress;
        _scanPhaseOverride = phaseOverride;
        if (_databaseBackupRunning) return;
        if (_manualPresentationActive && !showWhileManualWaiting) return;
        if (_manualPresentationActive)
            _showingScanDuringManualWait = true;
        ShowScanProgress(progress);
        RevealActiveProgress();
    }

    // True only when this caller actually retired its own scan phase.
    // Other work (including passive inventory checks) must not restore a
    // waiting manual overlay on top of a different producer's live preview.
    public bool EndScanPhase(object? scanOwner = null)
    {
        if (!_scanPhaseActive ||
            !ReferenceEquals(_activeScanOwner, scanOwner)) return false;
        _scanPhaseActive = false;
        _activeScanOwner = null;
        _lastScanProgress = null;
        _scanPhaseOverride = null;
        if (_showingScanDuringManualWait)
            InvalidateProgressPreview();
        if (_databaseBackupRunning)
        {
            ShowDatabaseBackupIfIdle();
            return true;
        }
        if (_manualPresentationActive) return true;
        if (_cachePhaseOwners.Count > 0 && _lastCacheProgress is { } cache)
        {
            ShowCacheProgress(cache);
            PublishProgressStatus();
            RevealActiveProgress();
        }
        else
            ClearInactivePresentation();
        return true;
    }

    private void ShowScanProgress(ScanProgress progress)
    {
        SetTransferOutcome(null);
        // A continued initial import is not a generic file verification.
        // The scan owner supplies its real purpose, not a guessed counter.
        PhaseText.Text = _scanPhaseOverride is { Length: > 0 } phase
            ? UiLanguage.T(phase)
            : progress.ReadingNew switch
            {
                true => UiLanguage.T("Bild einlesen"),
                false => UiLanguage.T("Datei überprüfen"),
                null => UiLanguage.T("Dateien überprüfen")
            };
        Progress.IsIndeterminate = true;
        var processed = progress.Updated + progress.Unchanged + progress.Failed;
        CountText.Text = (progress.CatalogIndexed is int indexed
            ? UiLanguage.Format("{0:N0} eingelesen", indexed)
            : UiLanguage.Format("Neu: {0:N0} · geprüft: {1:N0}", progress.Added, processed)) +
            (progress.Failed > 0 ? UiLanguage.Format(" · Fehler: {0:N0}", progress.Failed) : string.Empty);
        CountText.ToolTip = UiLanguage.Format("{0:N0} gefunden · {1:N0} unverändert · {2:N0} geändert · {3:N0} Cache-Reparaturen", progress.ImageFilesSeen, progress.Unchanged, progress.Changed, progress.CacheRepaired);
        // The scanner has already committed this local thumbnail.
        // An original on S:\\ over VPN is not a valid preview source.
        if (progress.CurrentFile is { Length: > 0 } file)
            UpdateCurrentImage(file, progress.CurrentThumbnailPath);
        else if (progress.VerifiedDirectoryPath is { Length: > 0 } directory)
            UpdateCurrentImage(directory, null);
        else
            ClearDisplayedProgressImage();
        PublishProgressStatus();
    }

    public void BeginCachePhase(object? cacheOwner = null)
    {
        if (_finished || Dispatcher.HasShutdownStarted) return;
        cacheOwner ??= this;
        if (!_cachePhaseOwners.Add(cacheOwner)) return;
        // A newly QUEUED cache request cannot erase existing progress from
        // another active cache producer, much less an active NAS scan.
        if (_cachePhaseOwners.Count != 1 ||
            _manualPresentationActive || _scanPhaseActive ||
            _databaseBackupRunning) return;
        _lastCacheProgress = null;
        _cacheProgressOwner = null;
        ClearInactivePresentation();
    }

    public void EndCachePhase(object? cacheOwner = null)
    {
        cacheOwner ??= this;
        if (!_cachePhaseOwners.Remove(cacheOwner)) return;
        if (ReferenceEquals(_cacheProgressOwner, cacheOwner))
        {
            _lastCacheProgress = null;
            _cacheProgressOwner = null;
        }
        if (_manualPresentationActive || _scanPhaseActive ||
            _databaseBackupRunning) return;
        if (_cachePhaseOwners.Count > 0 && _lastCacheProgress is { } remaining)
        {
            ShowCacheProgress(remaining);
            PublishProgressStatus();
            RevealActiveProgress();
        }
        else
            ClearInactivePresentation();
    }

    public void Update(BrowseCacheBuildProgress progress,
        object? cacheOwner = null)
    {
        cacheOwner ??= this;
        if (_finished || Dispatcher.HasShutdownStarted ||
            !_cachePhaseOwners.Contains(cacheOwner)) return;
        _lastCacheProgress = progress;
        _cacheProgressOwner = cacheOwner;
        if (_manualPresentationActive || _scanPhaseActive ||
            _databaseBackupRunning) return;
        if (progress.TotalImages == 0 && progress.ProcessedImages == 0)
            return;
        ShowCacheProgress(progress);
        PublishProgressStatus();
        RevealActiveProgress();
    }

    private void ShowCacheProgress(BrowseCacheBuildProgress progress)
    {
        SetTransferOutcome(null);
        PhaseText.Text = UiLanguage.T("Vorschaudaten erstellen");
        CountText.ToolTip = null;
        Progress.IsIndeterminate = false;
        Progress.Maximum = Math.Max(1, progress.TotalImages);
        Progress.Value = Math.Min(Progress.Maximum, progress.ProcessedImages);
        CountText.Text = $"{progress.ProcessedImages:N0} / {progress.TotalImages:N0}" +
            (progress.FailedImages > 0
                ? UiLanguage.Format(" · {0:N0} Fehler", progress.FailedImages) : string.Empty);
        if (progress.CurrentPath is { Length: > 0 } path)
            UpdateCurrentImage(path, progress.CurrentThumbnailPath);
        else
            ClearDisplayedProgressImage();
    }

    private void ClearDisplayedProgressImage()
    {
        // Scan and cache may share this presenter in sequence. Never show
        // a filename or preview from the former operation after ownership
        // changes or the next progress packet has no current source.
        InvalidateProgressPreview();
        CurrentFileText.Text = string.Empty;
        CurrentFileText.ToolTip = null;
        FolderPathText.Text = string.Empty;
        FolderPathText.ToolTip = null;
        CurrentThumbnail.Source = null;
    }

    private void InvalidateProgressPreview()
    {
        _previewRevision++;
        _displayedPreviewImagePath = null;
        _pendingLocalPreviewPath = null;
        _pendingOriginalPreviewPath = null;
        CurrentThumbnail.Source = null;
    }

    private void UpdateCurrentImage(string? currentPath, string? localThumb)
    {
        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            if (!string.Equals(_displayedPreviewImagePath, currentPath,
                    StringComparison.OrdinalIgnoreCase))
            {
                // Do not show the previous photo under the next filename.
                InvalidateProgressPreview();
                _displayedPreviewImagePath = currentPath;
            }
            CurrentFileText.Text = Path.GetFileName(currentPath);
            CurrentFileText.ToolTip = currentPath;
            FolderPathText.Text = Path.GetDirectoryName(currentPath) ?? string.Empty;
            FolderPathText.ToolTip = currentPath;
        }

        if (!string.IsNullOrWhiteSpace(localThumb) &&
            !string.IsNullOrWhiteSpace(currentPath))
        {
            // Latest-image-only UI preview: cache filenames come from a
            // successful scanner commit. Never read originals via NAS/VPN.
            // Coalesce rapid progress updates while a previous preview loads;
            // otherwise the last reported image could remain blank.
            _pendingOriginalPreviewPath = currentPath;
            _pendingLocalPreviewPath = localThumb;
            if (!_previewBusy)
                _ = LoadPreviewAsync(_previewLifetime.Token);
        }
    }

    private async Task LoadPreviewAsync(CancellationToken cancellation)
    {
        _previewBusy = true;
        try
        {
            while (!_finished && !cancellation.IsCancellationRequested &&
                   _pendingLocalPreviewPath is not null)
            {
                var remaining = TimeSpan.FromMilliseconds(550) -
                    (DateTime.UtcNow - _lastPreviewUpdate);
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, cancellation);
                // Pick the MOST RECENT image after any delay. Stale requests
                // never force their pixels onto a newer filename.
                var path = _pendingLocalPreviewPath;
                var original = _pendingOriginalPreviewPath;
                _pendingLocalPreviewPath = null;
                _pendingOriginalPreviewPath = null;
                if (path is null) continue;
                _lastPreviewUpdate = DateTime.UtcNow;
                var revision = _previewRevision;
                try
                {
                    var bitmap = await Task.Run(() =>
                        _loader.Load(path, 92, cancellation), cancellation);
                    if (!_finished && !cancellation.IsCancellationRequested &&
                        revision == _previewRevision &&
                        !_databaseBackupRunning &&
                        (!_manualPresentationActive || _showingScanDuringManualWait) &&
                        string.Equals(_displayedPreviewImagePath, original,
                            StringComparison.OrdinalIgnoreCase))
                        CurrentThumbnail.Source = bitmap;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // A missing old cache file must not discard a newer
                    // pending request that arrived during the failed read.
                    PCasaDiagnostics.Write("Progress.LocalPreview", ex);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            // A missing local thumbnail does not interrupt catalog scanning.
        }
        finally
        {
            _previewBusy = false;
        }
    }

    // Pointer capture moves only Top; Left never follows pointer X.
    // Buttons retain their normal click behavior, including child content.
    private void DialogDrag_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not UIElement surface)
            return;

        var source = e.OriginalSource as DependencyObject;
        while (source is not null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase)
                return;
            if (ReferenceEquals(source, surface))
                break;
            source = VisualTreeHelper.GetParent(source);
        }

        _dragStartTop = Top;
        _dragStartPointerY = ScreenPointerY(e);
        _verticalDragActive = surface.CaptureMouse();
        if (_verticalDragActive) e.Handled = true;
    }

    private void DialogDrag_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_verticalDragActive) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndVerticalDrag(sender);
            return;
        }

        ApplyVerticalDrag(ScreenPointerY(e));
        e.Handled = true;
    }

    private void DialogDrag_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_verticalDragActive) return;
        EndVerticalDrag(sender);
        e.Handled = true;
    }

    private void DialogDrag_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _verticalDragActive = false;
        ScheduleOwnerReanchor();
    }

    private void EndVerticalDrag(object sender)
    {
        _verticalDragActive = false;
        if (sender is UIElement element && element.IsMouseCaptured)
            element.ReleaseMouseCapture();
        ScheduleOwnerReanchor();
    }

    private double ScreenPointerY(MouseEventArgs e)
    {
        var screenPixels = PointToScreen(e.GetPosition(this));
        var toDip = PresentationSource.FromVisual(this)?
            .CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        return toDip.Transform(screenPixels).Y;
    }

    private void ApplyVerticalDrag(double pointerY)
    {
        Top = Math.Clamp(_dragStartTop + pointerY - _dragStartPointerY,
            _workTop, Math.Max(_workTop, _workBottom - Height));
        _verticalPositionAdjusted = true;
    }

    public void ShowFromStatus()
    {
        if (_finished || Dispatcher.HasShutdownStarted ||
            !(_manualPresentationActive || _scanPhaseActive ||
              (_cachePhaseOwners.Count > 0 && _lastCacheProgress is not null) ||
              _databaseBackupProgress is not null))
            return;
        _hiddenByUser = false;
        UserHiddenChanged?.Invoke(false);
        if (Owner?.WindowState != WindowState.Minimized)
        {
            if (!IsVisible) Show();
            Activate();
        }
    }

    private void Hide_Click(object sender, RoutedEventArgs e)
    {
        _hiddenByUser = true;
        UserHiddenChanged?.Invoke(true);
        Hide();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_finished)
        {
            e.Cancel = true;
            _hiddenByUser = true;
            UserHiddenChanged?.Invoke(true);
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    public void Finish()
    {
        if (_finished) return;
        if (_manualPresentationActive)
        {
            _finishRequestedWhileManual = true;
            return;
        }
        if (Owner is not null)
        {
            Owner.LocationChanged -= Owner_LocationChanged;
            Owner.SizeChanged -= Owner_SizeChanged;
            Owner.StateChanged -= Owner_StateChanged;
            Owner.LayoutUpdated -= Owner_LayoutUpdated;
        }

        _finished = true;
        _previewLifetime.Cancel();
        _previewLifetime.Dispose();
        Close();
    }
}
