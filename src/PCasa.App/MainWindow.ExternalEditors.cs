using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using System.Windows.Threading;
using System.ComponentModel;

using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;
using PCasa.App.Services.Ai;

namespace PCasa.App;

public partial class MainWindow
{
    private ExternalEditorSettings _externalEditors = ExternalEditorSettings.Load();
    private readonly Dictionary<string, ImageSource> _externalEditorIconCache =
        new(StringComparer.OrdinalIgnoreCase);
    private long _externalEditorDisplayedImageId = -1;
    private string? _externalEditorDisplayedFileName;

    // The cards match the exact geometry of Crop / Straighten tool buttons.
    // Only applications configured for this image format are shown.
    private void RefreshExternalEditorToolButtons(long imageId, string fileName)
    {
        _externalEditorDisplayedImageId = imageId;
        _externalEditorDisplayedFileName = fileName;
        if (!_cropToolsReady) return;
        ExternalEditorToolsList.Children.Clear();

        foreach (var configured in _externalEditors.ForFile(fileName))
        {
            var editor = configured; // Capture immutable program per card.
            var button = new Button
            {
                Width = 64,
                Height = 43,
                Padding = new Thickness(2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                ToolTip = editor.Name,
                Content = CreateExternalEditorIcon(editor.ExecutablePath)
            };
            button.Click += (_, _) => _ = StartExternalEditorAsync(imageId, editor);
            var caption = new TextBlock
            {
                Text = editor.Name,
                Width = 76,
                Height = 26,
                FontSize = 10,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 3, 0, 0),
                ToolTip = editor.Name
            };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "PcasaTextBrush");
            var card = new StackPanel
            {
                Width = 80,
                Margin = new Thickness(1, 1, 1, 2)
            };
            card.Children.Add(button);
            card.Children.Add(caption);
            ExternalEditorToolsList.Children.Add(card);
        }
        ExternalEditorsEmpty.Visibility=_externalEditors.Programs.Count==0?Visibility.Visible:Visibility.Collapsed;
        ExternalEditorsSection.Visibility=ExternalEditorToolsList.Children.Count>0||_externalEditors.Programs.Count==0?Visibility.Visible:Visibility.Collapsed;
    }

    private UIElement CreateExternalEditorIcon(string executable)
    {
        // Every editor icon is captured at configuration (or once during
        // migration for an existing profile). Viewer navigation must NEVER
        // touch the executable; only a locally cached PNG from PCasa's user profile.
        if (!_externalEditorIconCache.TryGetValue(executable, out var image))
        {
            image = ExternalEditorIconStore.Load(executable)!;
            if (image is not null)
                _externalEditorIconCache[executable] = image;
        }
        if (image is not null)
            return new Image { Source = image, Width = 39, Height = 39,
                Stretch = Stretch.Uniform, IsHitTestVisible = false };
        var fallback = new TextBlock {
            Text = "↗", FontSize = 24,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        fallback.SetResourceReference(TextBlock.ForegroundProperty, "PcasaTextBrush");
        return fallback;
    }

    private async Task WarmExternalEditorIconsAsync()
    {
        // One-time migration of programs configured before Alpha.42.
        // Runs off the UI thread, never at every image/Editor dialog opening.
        var entries = _externalEditors.Programs.Select(p => p.ExecutablePath)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        await Task.Run(() =>
        {
            foreach (var executable in entries)
            {
                try { ExternalEditorIconStore.EnsureCaptured(executable); }
                catch (Exception ex)
                { PCasaDiagnostics.Write("ExternalEditor.IconMigration", ex); }
            }
        });
        if (Dispatcher.HasShutdownStarted) return;
        _externalEditorIconCache.Clear();
        if (_viewerOpen && _externalEditorDisplayedImageId > 0 &&
            _externalEditorDisplayedFileName is { } file)
            RefreshExternalEditorToolButtons(_externalEditorDisplayedImageId, file);
    }

    private string? CachedExternalEditorSource(long id)
    {
        if (_dragPublishedImages.TryGetValue(id, out var entry))
        {
            if (_dragPublishedFolders.TryGetValue(entry.PhotoFolderId, out var folder))
                return Path.Combine(folder, entry.FileName);
            return entry.FileName; // Extension is enough to filter programs.
        }
        return _dragSelectionPathCache.TryGetValue(id, out var path)
            ? path : null;
    }

    // Works for a nested gallery context menu AND for the viewer dropdown.
    // No SQLite or SMB calls when opening the menu.
    private void PopulateExternalEditorMenu(ItemsControl menu, long id,
        string? sourceName)
    {
        if (sourceName is null) return;
        IReadOnlyList<ExternalEditorProgram> programs = sourceName is null
            ? [] : _externalEditors.ForFile(sourceName);
        foreach (var program in programs)
        {
            var current = program;
            var item = new MenuItem { Header = current.Name };
            item.Click += (_, _) => _ = StartExternalEditorAsync(id, current);
            menu.Items.Add(item);
        }
        // Configuring arbitrary shell associations under Windows Open With
        // has no reliably trackable exit. It cannot support PCasa's 3-button
        // rollback decision. Offer only explicitly configured executables;
        // application configuration lives under Options.
    }

    private void ExternalEditorsOptions_Click(object sender, RoutedEventArgs e)
        => ConfigureExternalEditors();

    private void ConfigureExternalEditors()
    {
        var dialog = new ExternalEditorsWindow(_externalEditors) { Owner = this };
        dialog.ShowDialog();
        // Apply is durable immediately, including when a later Cancel
        // discards other unsaved changes in this same dialog.
        if (dialog.SavedSettings is { } saved)
        {
            foreach (var window in WorkspaceWindows)
            {
                window._externalEditors = saved;
                window._externalEditorIconCache.Clear();
                if (window._externalEditorDisplayedImageId > 0 &&
                    window._externalEditorDisplayedFileName is { } fileName)
                    window.RefreshExternalEditorToolButtons(window._externalEditorDisplayedImageId,fileName);
            }
        }
    }

    private sealed class ExternalEditReview(ExternalEditSnapshot snapshot,
        long imageId, string name, bool video)
    {
        public ExternalEditSnapshot Snapshot { get; } = snapshot;
        public long ImageId { get; } = imageId;
        public string Name { get; } = name;
        public bool IsVideo { get; } = video;
        public AiReviewInfo? Ai {get;set;}
        public string? ResultPath { get; set; }
        public DateTime ResultWriteUtc { get; set; }
        public long ResultSize { get; set; }
        public string? ResultFingerprint { get; set; }
        public bool Ready { get; set; }
        public bool Busy { get; set; }
        public bool SaveAccepted { get; set; }
        public bool ViewerDetached { get; set; }
        // True ONLY after the actual external-result pixels are displayed.
        // A failed preview must never make tools edit the old source image.
        public bool PreviewReady { get; set; }
        // Still-image sessions have one cursor spanning external and internal steps.
        public bool Combined { get; set; }
        public bool AwaitingReturn { get; set; }
        // The shared full-resolution writer stages these steps only ONCE.
        // Retrying a failed outer file commit must not crop twice.
        public bool InternalEditsStaged { get; set; }
        public string? InternalResultPath { get; set; }
    }

    private ExternalEditReview? _externalEditReview;

    private bool CanEditPendingExternalResult(long imageId)
        => _externalEditReview is
            { Ready: true, Busy: false, PreviewReady: true,
              InternalEditsStaged: false, ResultPath: string path } review &&
           review.ImageId == imageId &&
           EditableImageFormats.Supports(path) ||
           _externalEditReview is { Combined: true, Ready: true, Busy: false,
               PreviewReady: true, AwaitingReturn: false } combined && combined.ImageId == imageId &&
           EditableImageFormats.Supports(_photoEditSession?.LatestExternalPath ?? combined.Snapshot.OriginalPath);
    private IDisposable? _externalEditSchedulerLease;
    private bool _externalEditLaunchPending;

    private void SuspendSchedulerForExternalEdit()
    {
        if (_externalEditSchedulerLease is not null) return;
        _externalEditSchedulerLease = _scheduler.BeginExternalEditInteraction();
        PauseBackgroundForExternalEdit();
    }

    private void ResumeSchedulerAfterExternalEdit()
    {
        var lease = _externalEditSchedulerLease;
        _externalEditSchedulerLease = null;
        lease?.Dispose();
        ResumeBackgroundAfterExternalEdit();
    }

    // Call at startup before the background monitor is allowed to enqueue
    // more ingestion work. A persisted single session owns the same lease
    // after a crash; it must never be accidentally overwritten.
    private void RecoverExternalEditSchedulerLease()
    {
        try
        {
            if (ExternalEditTransaction.FindPending() is not null)
                SuspendSchedulerForExternalEdit();
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("ExternalEdit.Recovery", ex);
            // Treat an unreadable manifest as busy, never overwrite/delete.
            SuspendSchedulerForExternalEdit();
        }
    }

    // One review is the sole authoritative UI session. Its lifetime is NOT
    // inferred from Process.Exited, since launchers can hand off to another
    // process or to an already-running instance.
    private bool _externalReviewActivationHooked;
    private ExternalEditReview? _externalReviewRefreshOwner;
    private bool _externalReviewRefreshing => _externalReviewRefreshOwner is not null &&
        ReferenceEquals(_externalReviewRefreshOwner, _externalEditReview);

    private void ReleaseExternalReviewRefresh(ExternalEditReview review)
    {
        if (ReferenceEquals(_externalReviewRefreshOwner, review))
            _externalReviewRefreshOwner = null;
    }
    private DispatcherTimer? _externalResultRetryTimer;
    private ExternalVideoReviewWindow? _externalVideoReviewDialog;

    private void EnsureExternalReviewActivationHook()
    {
        if (_externalReviewActivationHooked) return;
        _externalReviewActivationHooked = true;
        _externalResultRetryTimer = new DispatcherTimer(DispatcherPriority.Background)
        { Interval = TimeSpan.FromSeconds(2) };
        _externalResultRetryTimer.Tick += async (_, _) =>
        {
            if (_panoramaSession is { } batch && (IsActive || RawDevelopment.IsSession(batch)))
            {
                if (_rawStopSessionId == batch.Id)
                    await TryStopRawSessionAsync(batch.Id);
                else await CheckExternalBatchReturnAsync(activation: false);
            }
            else if (IsActive && _externalEditReview is { Ready: true, Busy: false, IsVideo: false } review &&
                !_externalEditLaunchPending && !_externalReviewRefreshing &&
                GetPendingLiveEditStep() is null)
                await PresentExternalResultAsync(review);
        };
        _externalResultRetryTimer.Start();
        Closed += (_, _) => _externalResultRetryTimer.Stop();
        Activated += async (_, _) =>
        {
            if (_panoramaSession is not null)
                await CheckExternalBatchReturnAsync(activation: true);
            else if (_externalEditReview is { Ready: true, Busy: false } review)
            {
                try { await PresentExternalResultAsync(review); }
                catch (Exception ex)
                {
                    // Never let an async-void focus callback crash PCasa.
                    PCasaDiagnostics.Write("ExternalEdit.Activation", ex);
                    StatusText.Text = UiLanguage.T("Externe Bearbeitung: ") + ex.Message;
                }
            }
        };
    }

    // Common actual launch boundary, never called while saving settings.
    private static Process LaunchConfiguredExternalEditor(ProcessStartInfo launch)
    {
        if(PackagedExternalProgram.Normalize(launch.FileName) is not null)return PackagedExternalProgram.Launch(launch);
        if (!File.Exists(launch.FileName))
            throw new FileNotFoundException(UiLanguage.T(
                "Programmdatei nicht gefunden: ") + launch.FileName,launch.FileName);
        return Process.Start(launch) ?? throw new IOException(UiLanguage.T(
            "Das externe Programm konnte nicht gestartet werden."));
    }

    private async Task StartExternalEditorAsync(long id, ExternalEditorProgram? editor)
    {
        if (ExternalOwnedByOtherWorkspace) return;
        if(RejectFaceFileOperation("ExternalEditor",id.ToString()))return;
        if (_externalEditLaunchPending || _panoramaLaunchPending || _stoppingExternalSession || _discardingExternalSession) return;
        if (HasInteractiveExternalBatch)
        {
            if (editor is not null && CanStartPanoramaFollowup(id))
                await StartPanoramaFollowupAsync(id, editor);
            return;
        }
        _externalEditLaunchPending = true;
        try
        {
            if (!await FinishRawSessionBeforeLaunchAsync())
                throw new InvalidOperationException(UiLanguage.T(
                    "Bitte die laufende externe Bearbeitung zuerst abschließen."));
            var previous = _externalEditReview;
            if (previous is { Ready: true, Busy: false, ResultPath: null })
            {
                // An export that arrived since activation belongs to the
                // existing cursor. Present it before allowing another launch.
                var output = await Task.Run(() =>
                    ExternalEditTransaction.DetectResult(previous.Snapshot));
                if (output is not null)
                {
                    await PresentExternalResultAsync(previous);
                    return;
                }
                if (!previous.Combined)
                {
                    throw new InvalidOperationException(UiLanguage.T("Bitte die laufende externe Bearbeitung zuerst abschließen."));
                }
            }
            if ((previous is not null && (!previous.Combined || previous.ImageId != id ||
                    previous.Busy || !previous.PreviewReady || previous.AwaitingReturn)) ||
                _externalReviewRefreshing || _panoramaSession is not null || HasPendingExternalWrites())
                throw new InvalidOperationException(UiLanguage.T(
                    "Bitte die laufende externe Bearbeitung zuerst abschließen."));
            var source = previous?.Snapshot.OriginalPath ??
                (_viewerOpen && _viewerImageInfo is { } visible && visible.Id == id
                    ? visible.LocalPath : (await SelectedGalleryPathsAsync([id])).FirstOrDefault());
            if (string.IsNullOrWhiteSpace(source)) return;
            var edit = _photoEditSession?.ImageId == id ? _photoEditSession : null;
            if (_viewerOpen && (!_viewerHasOriginal || _viewerImageInfo?.Id != id)) return;
            // Only accepted steps are handed off. The user can Apply or
            // Cancel the active adjustment before choosing another editor.
            if (GetPendingLiveEditStep() is not null) return;
            if (editor is null || !editor.Matches(edit?.LatestExternalPath ?? source))
                throw new InvalidOperationException(UiLanguage.T(
                    "Dieses Programm ist für das Dateiformat nicht konfiguriert."));
            if (_cropSavePending || _pendingEditImageIds.Contains(id) ||
                await HasUnfinishedImageEditAsync(id))
                throw new InvalidOperationException(UiLanguage.T(
                    "Für dieses Bild ist ein Speicherauftrag noch nicht abgeschlossen. Bitte im Taskmanager prüfen."));
            if (previous is null && RawImageSource.IsRawPath(source))
            {
                _externalEditLaunchPending = false;
                await StartPanoramaAsync([id], editor, isPanorama: false);
                return;
            }
            if (_cropActive) EndCrop();
            if (_straightenActive) LeaveStraighten();
            if (_advancedToneActive) LeaveAdvancedTone();
            var steps = edit?.AppliedSteps.ToArray() ?? [];
            // Freeze tools while the immutable input is prepared and launched.
            if (previous is not null) previous.Busy = true;
            UpdateEditControls();
            EnsureExternalReviewActivationHook();
            StatusText.Text = UiLanguage.T(
                "Externe Bearbeitung: automatische Einlesevorgänge anhalten …");
            SuspendSchedulerForExternalEdit();
            var pending = await Task.Run(() => ExternalEditTransaction.FindPending(source));
            if (pending is not null && previous is null)
            {
                var old = new ExternalEditReview(pending, id, editor.Name,
                    VideoFormats.IsVideo(source)) { Ready = true, Combined = !VideoFormats.IsVideo(source) };
                _externalEditReview = old;
                await PresentExternalResultAsync(old);
                return;
            }

            var stageKey = "external:stage:" + Guid.NewGuid().ToString("N");
            var stageClock = Stopwatch.StartNew();
            long stageStarted = 0;
            BeginVisibleManualOperation(stageKey,
                UiLanguage.T("Lokale Arbeitskopie erstellen …"), 100);
            ExternalEditSnapshot snapshot;
            try
            {
                snapshot = await _scheduler.RunAsync(stageKey,
                    SchedulerPriority.ManualAction,
                    token =>
                    {
                        stageStarted = stageClock.ElapsedMilliseconds;
                        return previous is not null
                        ? ExternalEditTransaction.PrepareNextInput(previous.Snapshot, steps,
                            editor.ExchangeDirectory, token)
                        : ExternalEditTransaction.Begin(source, token,
                        (completed, total) => _scheduler.ReportProgress(stageKey,
                            UiLanguage.T("Lokale Arbeitskopie erstellen …"),
                            total <= 0 ? 100 : (int)(completed * 100 / total),
                            100, source), editor.ExchangeDirectory, steps);
                    }, workKind: SchedulerWorkKind.ExternalStaging);
            }
            finally { EndVisibleManualOperation(stageKey); }
            if (stageClock.ElapsedMilliseconds >= 1000)
                PCasaDiagnostics.WriteMessage("ExternalEditor.Timing", $"queue={stageStarted}ms, prepare={stageClock.ElapsedMilliseconds - stageStarted}ms");
            if (Dispatcher.HasShutdownStarted) return; // Manifest survives crash.

            var review = new ExternalEditReview(snapshot, id, editor.Name,
                VideoFormats.IsVideo(source)) { Ready = true,
                    Combined = !VideoFormats.IsVideo(source), AwaitingReturn = true };
            // A fresh external session always supersedes the earlier session's
            // before/after comparison for this viewer identity.
            if (_latestExternalComparison?.ImageId == id)
                _latestExternalComparison = null;
            if (_externalComparisonUnavailableImageId == id)
                _externalComparisonUnavailableImageId = null;
            _externalEditReview = review;
            UpdateEditControls();

            try
            {
                // The EXE receives ONLY the local fixed working image.
                // Never use the gallery folder as a process work directory.
                var launch = new ProcessStartInfo
                {
                    FileName = editor.ExecutablePath,
                    WorkingDirectory = snapshot.DirectoryPath,
                    UseShellExecute = false
                };
                launch.ArgumentList.Add(snapshot.BackupPath);
                await Task.Run(() =>
                {
                    using var launched = LaunchConfiguredExternalEditor(launch);
                    // Deliberately NO WaitForExit: Topaz may use a launcher,
                    // a secondary process or a pre-existing instance.
                });
                if (Dispatcher.HasShutdownStarted) return;
                StatusText.Text = UiLanguage.T("Externe Bearbeitung: warte auf Ergebnis oder Entscheidung · ") +
                    Path.GetFileName(source);
                // The application's main process may keep running or be a
                // launcher. PCasa makes NO exit-time assumption. Returning
                // focus to PCasa will refresh the locally exported result.
                UpdateEditControls();
            }
            catch
            {
                // No external process was successfully launched: Cancel
                // removes only the local work directory; source is untouched.
                if (ReferenceEquals(_externalEditReview, review))
                {
                    if (previous is not null || steps.Length > 0)
                    {
                        // A failed launch may not discard earlier accepted edits.
                        review.AwaitingReturn = false;
                        review.PreviewReady = true;
                    }
                    else
                    {
                        await Task.Run(() => ExternalEditTransaction.Commit(
                            snapshot, null, ExternalEditDecision.Cancel));
                        _externalEditReview = null;
                        ResumeSchedulerAfterExternalEdit();
                    }
                    UpdateEditControls();
                }
                throw;
            }
        }
        catch (Exception ex)
        {
            // No persisted transaction => no external editor still owns the
            // global scheduling pause. A persisted one is deliberately kept.
            try
            {
                if (_externalEditReview is null &&
                    ExternalEditTransaction.FindPending() is null)
                    ResumeSchedulerAfterExternalEdit();
            }
            catch (Exception recoveryError)
            {
                PCasaDiagnostics.Write("ExternalEdit.RecoveryCheck", recoveryError);
            }
            ShowFileActionError(ex);
        }
        finally
        {
            _externalEditLaunchPending = false;
            if (_externalEditReview is { } current) current.Busy = false;
            if (_cropToolsReady && !Dispatcher.HasShutdownStarted) UpdateEditControls();
        }
    }

    private async Task PresentExternalResultAsync(ExternalEditReview review)
    {
        if (review.Ai is not null || review.SaveAccepted || !ReferenceEquals(_externalEditReview, review) ||
            review.Busy || _externalReviewRefreshing || _discardingExternalSession) return;
        _externalReviewRefreshOwner = review;
        // session.json, not the external process lifetime, owns the decision.
        // Resume a durably chosen Save/Copy/Cancel rather than offering an
        // invalid new Cancel after the commit has already started.
        ExternalEditSnapshot? persisted;
        try
        {
            persisted = await Task.Run(() =>
                ExternalEditTransaction.FindPending(review.Snapshot.OriginalPath));
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("ExternalEdit.Manifest", ex);
            if (ReferenceEquals(_externalEditReview, review))
                StatusText.Text = UiLanguage.T("Externe Bearbeitung: ") + ex.Message;
            ReleaseExternalReviewRefresh(review);
            return;
        }
        if (!ReferenceEquals(_externalEditReview, review) || review.Busy || _discardingExternalSession)
        {
            ReleaseExternalReviewRefresh(review);
            return;
        }
        if (persisted is null)
        {
            ClearExternalReviewPresentation(review);
            ResumeSchedulerAfterExternalEdit();
            ReleaseExternalReviewRefresh(review);
            return;
        }
        if (persisted.Finalizing is { } pendingDecision)
        {
            ReleaseExternalReviewRefresh(review);
            // Accepted saves are owned by the durable scheduler, not by a
            // window-activation callback. A failed intent can be discarded.
            if (!HasPendingExternalWrites() && pendingDecision == ExternalEditDecision.Cancel)
                await CompleteExternalReviewAsync(pendingDecision);
            return;
        }
        try
        {
            string? result = null;
            try
            {
                result = await Task.Run(() =>
                    ExternalEditTransaction.DetectResult(review.Snapshot));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or InvalidDataException)
            {
                // The editor may still have its output open. Cancel remains
                // available and the next activation will recheck.
                PCasaDiagnostics.Write("ExternalEdit.Output", ex);
                if (!ReferenceEquals(_externalEditReview, review)) return;
                // A transient read error never means that the old result is current.
                review.PreviewReady = false;
                UpdateEditControls();
                return;
            }
            if (!ReferenceEquals(_externalEditReview, review) || review.Busy || _discardingExternalSession) return;
            var metadata = result is not null ? await Task.Run(() =>
            {
                var f = new FileInfo(result);
                using var input = File.Open(result, FileMode.Open, FileAccess.Read, FileShare.Read);
                var hash = Convert.ToHexString(ContentHashService.Hash(input));
                return (Length: f.Length, Time: f.LastWriteTimeUtc, Hash: (string?)hash);
            }) : (Length: 0L, Time: DateTime.MinValue, Hash: (string?)null);
            // An active tool owns its live preview. Delay newly arriving exports
            // until that tool has been accepted or canceled.
            if (!ReferenceEquals(_externalEditReview, review) || review.Busy || _discardingExternalSession ||
                (review.Combined && GetPendingLiveEditStep() is not null)) return;
            review.AwaitingReturn = false;
            var changed = !string.Equals(result, review.ResultPath,
                    StringComparison.OrdinalIgnoreCase) ||
                (result is not null && (metadata.Length != review.ResultSize ||
                    metadata.Time != review.ResultWriteUtc || metadata.Hash != review.ResultFingerprint));
            if (changed)
            {
                review.PreviewReady = false;
                // A fresh Topaz export supersedes any local edits made to
                // the previous result. A committed external session never
                // shares the old edit-buffer identity with a new result.
                if (!review.Combined && _photoEditSession?.ImageId == review.ImageId)
                    _photoEditSession = null;
                // An editor re-export invalidates the private internal copy;
                // never import old straighten/crop steps over newer pixels.
                if (!review.Busy)
                {
                    review.InternalResultPath = null;
                    review.InternalEditsStaged = false;
                }
            }
            review.ResultPath = result;
            review.ResultSize = metadata.Length;
            review.ResultWriteUtc = metadata.Time;
            review.ResultFingerprint = metadata.Hash;
            review.Ready = true;
            var previewFailed = false;

            if (review.IsVideo)
            {
                if (_externalVideoReviewDialog is null ||
                    !_externalVideoReviewDialog.IsVisible)
                {
                    var dialog = new ExternalVideoReviewWindow(
                        Path.GetFileName(review.Snapshot.OriginalPath),
                        choice => CompleteExternalReviewAsync(choice), result is not null)
                    { Owner = this };
                    _externalVideoReviewDialog = dialog;
                    dialog.Activated += async (_, _) =>
                    {
                        if (ReferenceEquals(_externalEditReview, review) &&
                            !_externalReviewRefreshing)
                            await PresentExternalResultAsync(review);
                    };
                    dialog.Closed += (_, _) =>
                    {
                        if (ReferenceEquals(_externalVideoReviewDialog, dialog))
                            _externalVideoReviewDialog = null;
                    };
                    dialog.Show();
                }
                else _externalVideoReviewDialog.SetHasResult(result is not null);
            }
            else
            {
                if (!_viewerOpen)
                    BrowseSurface_ImageOpened(BrowseSurface,
                        new PCasa.App.Controls.BrowseImageClickedEventArgs(
                            review.ImageId, System.Windows.Input.ModifierKeys.None));
                if ((changed || !review.PreviewReady) && result is not null && _viewerOpen &&
                    _viewerSequence is not null && _viewerCurrentIndex >= 0 &&
                    _viewerSequence.At(_viewerCurrentIndex).ImageId == review.ImageId)
                {
                    try
                    {
                        var size = GetViewerRequiredPixelSize();
                        var historyPath = review.Combined ? await Task.Run(() =>
                            ExternalEditTransaction.CaptureHistoryResult(review.Snapshot, result,
                                metadata.Length, metadata.Time)) : result;
                        var bitmap = await Task.Run(() =>
                        {
                            using (var input = File.Open(historyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                                if (Convert.ToHexString(ContentHashService.Hash(input)) != metadata.Hash)
                                    throw new IOException("External result changed during capture.");
                            var (width, height) = EditableImageFormats.Dimensions(historyPath);
                            return PhotoViewerImageLoader.Load(
                                new PhotoViewerImageInfo(review.ImageId, historyPath,
                                    Path.GetFileName(historyPath), width, height),
                                size, CancellationToken.None);
                        });
                        BitmapSource? originalPixels = null;
                        if (review.Combined && _photoEditSession?.ImageId != review.ImageId)
                            originalPixels = await Task.Run(() =>
                            {
                                var originalPath = review.Snapshot.BeforePath;
                                var dimensions = EditableImageFormats.Dimensions(originalPath);
                                return PhotoViewerImageLoader.Load(new PhotoViewerImageInfo(review.ImageId,
                                    originalPath, Path.GetFileName(originalPath), dimensions.Width,
                                    dimensions.Height), size, CancellationToken.None);
                            });
                        var originalInfo = _viewerImageInfo ?? await Task.Run(() =>
                            new PhotoViewerImageRepository(_database).Get(review.ImageId));
                        if (!ReferenceEquals(_externalEditReview, review) || review.Busy || _discardingExternalSession || !_viewerOpen ||
                            _viewerSequence is null || _viewerCurrentIndex < 0 ||
                            _viewerSequence.At(_viewerCurrentIndex).ImageId != review.ImageId) return;
                        _viewerDecodeCancellation?.Cancel();
                        _viewerZoomCancellation?.Cancel();
                        ++_viewerImageRequest;
                        _viewerPendingOriginalImageId = null;
                        _viewerPendingOriginalPixels = 0;
                        _viewerImageInfo = originalInfo;
                        if (review.Combined)
                        {
                            if (_photoEditSession?.ImageId != review.ImageId)
                                _photoEditSession = new PhotoEditSession(review.ImageId, originalPixels!);
                            _photoEditSession.Apply(new PhotoEditStep("external", ExternalPath: historyPath,
                                ExternalName: review.Name));
                        }
                        else _photoEditSession = null;
                        ResetEditComparison();
                        SetViewerBitmap(bitmap);
                        _viewerHasOriginal = true;
                        review.PreviewReady = true;
                        SetViewerQualityMessage(null);
                        ApplyViewerImageLayout();
                    }
                    catch (Exception ex)
                    {
                        // A decoder/preview failure is NOT evidence that the
                        // externally rendered file is missing or unsaveable.
                        // Preserve the detected result and the Save/Save Copy
                        // actions; commit will validate the file independently.
                        // Cancel remains available until finalization begins.
                        PCasaDiagnostics.Write("ExternalEdit.Preview", ex);
                        if (!ReferenceEquals(_externalEditReview, review)) return;
                        previewFailed = true;
                        review.PreviewReady = false; // Retry; never change the session architecture.
                    }
                }
            }
            if (!ReferenceEquals(_externalEditReview, review)) return;
            if (review.Combined && result is null && _viewerHasOriginal &&
                _viewerImageInfo?.Id == review.ImageId)
                review.PreviewReady = true;
            StatusText.Text = previewFailed
                ? UiLanguage.T("Verfeinerung …") +
                    " · " + Path.GetFileName(result)
                : result is null
                ? UiLanguage.T("Externe Bearbeitung: warte auf Ergebnis oder Abbrechen · ") +
                    Path.GetFileName(review.Snapshot.OriginalPath)
                : UiLanguage.T("Externes Ergebnis erkannt: Speichern, Kopie oder Abbrechen · ") +
                    Path.GetFileName(result);
            UpdateEditControls();
        }
        catch (Exception ex)
        {
            // Alpha.33 could remove session.json before a locked photo.jpg.
            // The completed decision must not trap the viewer or crash WPF.
            PCasaDiagnostics.Write("ExternalEdit.Review", ex);
            if (!ReferenceEquals(_externalEditReview, review)) return;
            bool missing = false;
            try { missing = ExternalEditTransaction.FindPending() is null; }
            catch (Exception pendingError)
            { PCasaDiagnostics.Write("ExternalEdit.PendingState", pendingError); }
            if (missing && ReferenceEquals(_externalEditReview, review))
            {
                _externalEditReview = null;
                ResumeSchedulerAfterExternalEdit();
                UpdateEditControls();
                StatusText.Text = UiLanguage.T(
                    "Externe Sitzung bereits abgeschlossen; Galerie wieder verfügbar.");
            }
            else
                StatusText.Text = UiLanguage.T("Externe Bearbeitung: ") + ex.Message;
        }
        finally { ReleaseExternalReviewRefresh(review); }
    }

    private void ClearExternalReviewPresentation(ExternalEditReview review)
    {
        if(!ReferenceEquals(_externalEditReview,review))return;
        _externalEditReview=null;
        if(review.Ai is not null)TryDeleteAiDirectory(review.Snapshot.DirectoryPath);
        ReleaseExternalReviewRefresh(review);
        _photoEditSession=null;
        DiscardLiveEditTool();
        _photoEditSession=null;
        _latestExternalComparison=null;
        _externalComparisonUnavailableImageId=null;
        ResetEditComparison();
        _externalVideoReviewDialog?.Close();
        _externalVideoReviewDialog=null;
        UpdateEditControls();
    }

    // Cancel changes no original file. Restore already decoded original
    // pixels and retain viewer metadata; a second NAS read is unnecessary.
    private void RestoreViewerAfterExternalDiscard(long imageId, BitmapSource? original = null,
        bool originalMayHaveChanged = false)
    {
        if (!_viewerOpen || _viewerImageInfo?.Id != imageId) return;
        if (!originalMayHaveChanged && (TryGetViewerOriginal(imageId, 1, out var cached) || original is not null))
        {
            _viewerDecodeCancellation?.Cancel();
            _viewerZoomCancellation?.Cancel();
            ++_viewerImageRequest;
            _viewerPendingOriginalImageId = null;
            _viewerPendingOriginalPixels = 0;
            SetViewerBitmap(cached ?? original);
            _viewerHasOriginal = true;
            SetViewerQualityMessage(null);
            ApplyViewerImageLayout();
            UpdateEditControls();
            return;
        }
        ShowViewerImage(keepCurrentAsPlaceholder: true, forceOriginalReload: originalMayHaveChanged);
    }

    private void DetachAcceptedExternalReview(ExternalEditReview review)
    {
        if(!review.SaveAccepted||!ReferenceEquals(_externalEditReview,review))return;
        review.ViewerDetached=true;
        ClearExternalReviewPresentation(review);
        // The durable package now owns the private workspace. This releases
        // only presentation/background suspension, never the accepted write.
        if(review.Ai is null)ResumeSchedulerAfterExternalEdit();
    }

    // Shared admission for the viewer and gallery AI review. A journaled
    // decision owns a verified private copy and never depends on preview files.
    private async Task<Task> ClaimAndAdmitExternalResultAsync(ExternalCommitRecipe request,string saveKey,bool independent)
    {
        var claimed=await Task.Run(()=>independent?ExternalEditTransaction.ClaimIndependentResult(
            request.Snapshot,request.ResultPath,request.ResultSize,request.ResultWriteUtc,saveKey):ExternalEditTransaction.ClaimAcceptedResult(
            request.Snapshot,request.ResultPath,request.ResultSize,request.ResultWriteUtc,saveKey));
        var claimedInfo=new FileInfo(claimed.BackupPath);
        request=request with {Snapshot=claimed,ResultPath=claimed.BackupPath,
            ResultSize=claimedInfo.Length,ResultWriteUtc=claimedInfo.LastWriteTimeUtc,
            StagedPath=request.StagedPath is null?null:claimed.BackupPath,IndependentWorkspace=true};
        try
        {
            return await _scheduler.AdmitDurableRecipeAsync(saveKey,ExternalCommitType,
                System.Text.Json.JsonSerializer.Serialize(request),SchedulerPriority.ManualAction);
        }
        catch
        {
            var journal=DurablePackageJournal.OpenExisting(_database);
            if(!journal.Pending().Any(row=>row.Key==saveKey)&&journal.CompletedPayload(saveKey) is null)
                await Task.Run(()=>ExternalEditTransaction.CleanupAcceptedResult(claimed));
            throw;
        }
    }

    private async Task<bool> CompleteExternalReviewAsync(
        ExternalEditDecision decision, bool returnToGalleryAfterCancel = false)
    {
        var review = _externalEditReview;
        if (review is null || _discardingExternalSession) return false;
        if (decision == ExternalEditDecision.Cancel)
        {
            if(review.SaveAccepted||review.Busy)return false;
            if(review.Ai is not null)
            {
                if(review.SaveAccepted||review.Busy)return false;
                ClearExternalReviewPresentation(review);
                RestoreViewerAfterExternalDiscard(review.ImageId);
                if(returnToGalleryAfterCancel)ClosePhotoViewer();
                return true;
            }
            return await DiscardExternalSessionAsync(review.Snapshot.Id, returnToGalleryAfterCancel);
        }
        if(review.Ai is not null&&review.Snapshot.GeneratedImage)decision=ExternalEditDecision.SaveCopy;
        if (!review.Ready || review.Busy) return false;
        AiSaveFormat aiFormat=AiSaveFormat.Output;
        if(review.Ai is not null&&!review.SaveAccepted)
        {
            var chosen=ChooseAiSaveFormat(AiSettings.Load().SaveFormat,[review]);
            if(chosen is null)return false;
            aiFormat=chosen.Value;
            if(aiFormat==AiSaveFormat.Source&&!review.Snapshot.GeneratedImage)
            {
                if(!CanUseAiSourceFormat(review))
                {if(!ConfirmAiUnsupportedSourceFormat())return false;decision=ExternalEditDecision.SaveCopy;}
                else if(ExternalEditTransaction.FormatDiffers(review.Snapshot.OriginalPath,review.ResultPath!)&&!ConfirmAiFormatConversion())return false;
            }
            if(aiFormat==AiSaveFormat.Output&&decision==ExternalEditDecision.Save&&
                ExternalEditTransaction.FormatDiffers(review.Snapshot.OriginalPath,review.ResultPath!))
            {if(!ConfirmAiOutputCopy())return false;decision=ExternalEditDecision.SaveCopy;}
        }
        if(review.Ai is null&&decision==ExternalEditDecision.Save&&!review.SaveAccepted)
        {
            var result=review.Combined?(_photoEditSession?.LatestExternalPath??review.Snapshot.OriginalPath):review.ResultPath;
            if(result is not null&&ExternalEditTransaction.FormatDiffers(review.Snapshot.OriginalPath,result))
            {
                if(ExternalEditTransaction.RequiresNewFile(review.Snapshot.OriginalPath,result))return false;
                var english=UiLanguage.Current.Code=="en";
                var warning=english?"The result will be converted to the original file format. Transparency, colour depth or quality may be lost. Save copy retains the result format. Continue?":
                    "Das Ergebnis wird in das ursprüngliche Dateiformat umgewandelt. Transparenz, Farbtiefe oder Qualität können verloren gehen. Als Kopie speichern behält das Ergebnisformat. Fortfahren?";
                if(PcasaDialog.Show(this,warning,UiLanguage.T("Externe Bearbeitung"),MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return false;
            }
        }

        // A durable decision is immutable. Retry only this session's own
        // recipe, including a catalog-only remainder; another session's
        // receipt is not a reason to block saving this displayed result.
        if (review.SaveAccepted || HasPendingExternalWrites())
        {
            review.Busy=true;
            UpdateEditControls();
            try
            {
                var pending = await FindExternalSaveAsync(review.Snapshot.Id, batch: false);
                if (!ReferenceEquals(_externalEditReview, review)) return false;
                if (pending is not null)
                {
                    RetryExternalSave(pending);
                    return false;
                }
                if (review.SaveAccepted)
                {
                    StatusText.Text = UiLanguage.T("Für dieses Bild ist ein Speicherauftrag noch nicht abgeschlossen. Bitte im Taskmanager prüfen.");
                    return false;
                }
            }
            catch(Exception ex)
            {
                PCasaDiagnostics.Write("ExternalEdit.Retry",ex);
                ShowFileActionError(ex);
                return false;
            }
            finally
            {
                review.Busy=false;
                UpdateEditControls();
            }
        }
        // The displayed cursor contains immutable history captures. Saving
        // this cursor must not race a timer-driven preview refresh or depend
        // on the external editor exiting. A later export is not the selected
        // result. The durable writer still validates its own staged bytes.
        if (review.Combined && (!review.PreviewReady || review.AwaitingReturn)) return false;
        // A crop/rotation/tonal adjustment to Topaz's displayed result
        // belongs to the SAME external Save/Copy/Cancel decision, not to a
        // second save request against the untouched original.
        if (decision != ExternalEditDecision.Cancel &&
            CanEditPendingExternalResult(review.ImageId) &&
            GetPendingLiveEditStep() is not null)
        {
            if(!ApplyEditTool())return false;
        }
        PhotoEditStep[] internalSteps = decision == ExternalEditDecision.Cancel ||
            _photoEditSession?.ImageId != review.ImageId
            ? [] : _photoEditSession.AppliedSteps.ToArray();
        if (review.Combined && decision != ExternalEditDecision.Cancel && internalSteps.Length == 0) return false;
        review.Busy = true;
        bool ownsPendingImage=false;
var saveKey = "external:commit:" + (review.Ai is not null?review.Snapshot.Id:Guid.NewGuid()).ToString("N");
        // No shutdown may discard an external result while its immutable
        // save recipe is being admitted to SQLite.
        _cropSavePending = decision != ExternalEditDecision.Cancel;
        UpdateEditControls();
        try
        {
            // Capture the two EXACT session images while both still exist.
            // Commit removes its isolated workspace; a post-commit lookup of
            // the most recent Undo snapshot can select a different edit.
            // Preview failures must never block Save or Cancel.
            // Before/After exists ONLY for a pending editing decision.
            // Never retain a completed comparison as a reusable gallery or
            // Restore source. The active preview captured it on demand.
            // (The previous Alpha.41 post-Save snapshot is intentionally gone.)
            // Re-evaluate the local working folder at commit time:
            // an export may have finished AFTER the last window activation.

            BeginVisibleManualOperation(saveKey,
                decision == ExternalEditDecision.Cancel
                    ? UiLanguage.T("Abbrechen")
                    : decision == ExternalEditDecision.SaveCopy
                        ? UiLanguage.T("Als Kopie speichern")
                        : UiLanguage.T("Speichern"), 100);
            string? committed;
            try
            {
                if (decision == ExternalEditDecision.Cancel)
                {
                    committed = await _scheduler.RunAsync(saveKey,
                        SchedulerPriority.ManualAction, token =>
                            ExternalEditTransaction.Commit(review.Snapshot, null, decision, token),
                        workKind: SchedulerWorkKind.Catalog);
                }
                else
                {
                    ExternalCommitRecipe request;
                    if(review.Ai is { } ai)
                    {
                        var source=review.Combined?(_photoEditSession?.LatestExternalPath??review.Snapshot.OriginalPath):review.ResultPath!;
                        var extension=AiSaveExtension(review,aiFormat,source);
                        string? target=decision==ExternalEditDecision.SaveCopy?ChooseAiCopyTarget(review,extension):review.Snapshot.OriginalPath;
                        if(target is null)return false;
                        RawOutputTarget? copyTarget=null;
                        if(decision==ExternalEditDecision.SaveCopy)
                        {
                            var plan=await ChooseSaveTargetsAsync([target],
                                new[]{review.Snapshot.OriginalPath}.Concat(ai.Selection.ReferencePaths??[]).ToArray(),
                                nextCopyName:AiFileName.NextAvailable);
                            if(plan is null)return false; // keep the current result for a new decision
                            copyTarget=plan.Single();
                            target=copyTarget.Target;
                        }
                        request=await Task.Run(()=>
                        {
                            var staged=source;
                            // Use the common full-resolution cursor writer; unchanged AI bytes need no re-encode.
                            if(internalSteps.Any(step=>step.Kind!="external"))
                                staged=JpegCropWriter.MaterializeWorkingImage(review.Combined?review.Snapshot.OriginalPath:source,review.Snapshot.DirectoryPath,"save-"+Guid.NewGuid().ToString("N"),internalSteps,CancellationToken.None);
                            var info=new FileInfo(staged);
                            return new ExternalCommitRecipe(review.ImageId,review.Snapshot,decision,staged,info.Length,info.LastWriteTimeUtc,[],StagedPath:staged,ChosenTarget:target,ExistingTargetHash:copyTarget?.ExistingHash,AiModel:ai.Selection.Request.Model,AiPrompt:ai.Selection.Request.Prompt,AiPromptTitle:ai.Selection.PromptTitle,AiSourceFormatCopy:decision==ExternalEditDecision.SaveCopy&&aiFormat==AiSaveFormat.Source&&CanUseAiSourceFormat(review));
                        });
                    }
                    else if (review.Combined)
                    {
                        // Resolve the current cursor into ONE private full-resolution
                        // result before the durable final-save admission. No history
                        // file is required by the accepted recipe or its restart.
                        request = await Task.Run(() =>
                            {
                                var token=CancellationToken.None;
                                var snapshot = ExternalEditTransaction.FindPending(review.Snapshot.OriginalPath)
                                    ?? throw new IOException("External session is missing.");
                                if (snapshot.Id != review.Snapshot.Id)
                                    throw new IOException("External session identity changed.");
                                var directory = Path.Combine(snapshot.DirectoryPath, ".pcasa-internal");
                                Directory.CreateDirectory(directory);
                                foreach (var old in Directory.EnumerateFiles(directory, "result.*")) File.Delete(old);
                                var staged = JpegCropWriter.MaterializeWorkingImage(snapshot.BeforePath,
                                    directory, "result", internalSteps, token);
                                var info = new FileInfo(staged);
                                return new ExternalCommitRecipe(review.ImageId, snapshot, decision,
                                    staged, info.Length, info.LastWriteTimeUtc, [], StagedPath: staged);
                            });
                    }
                    else
                    {
                        var result = review.InternalResultPath ?? review.ResultPath
                            ?? throw new IOException("Das externe Programm hat kein Ergebnis gespeichert.");
                        request = new ExternalCommitRecipe(review.ImageId, review.Snapshot,
                            decision, result, review.ResultSize, review.ResultWriteUtc,
                            review.InternalEditsStaged ? [] : internalSteps);
                    }
                    if(review.Ai is null&&decision==ExternalEditDecision.SaveCopy)
                    {
                        var desired=Path.Combine(Path.GetDirectoryName(review.Snapshot.OriginalPath)!,
                            Path.GetFileNameWithoutExtension(review.Snapshot.OriginalPath)+Path.GetExtension(request.ResultPath));
                        var plan=await ChooseSaveTargetsAsync([ExternalCopyNames.Candidate(desired,1)],
                            [review.Snapshot.OriginalPath],
                            nextCopyName:(_,reserved)=>ExternalCopyNames.NextAvailable(desired,reserved,requireCopySuffix:true));
                        if(plan is null)return false;
                        request=request with {ChosenTarget=plan[0].Target,ExistingTargetHash=plan[0].ExistingHash};
                    }
                    // Persist the confirmed destination and overwrite fingerprint
                    // before claiming the result. A cancelled conflict keeps the review.
                    Task accepted=await ClaimAndAdmitExternalResultAsync(request,saveKey,review.Ai is not null);
                    review.SaveAccepted=true;
                    ownsPendingImage=ExternalSaveBlocksImage(decision,review.ImageId,review.ImageId)&&_pendingEditImageIds.Add(review.ImageId);
                    // The journal now owns a verified private copy. Release
                    // the flat exchange and the current UI before any NAS write.
                    if(review.Ai is null)ExternalEditTransaction.FinishPublished(review.Snapshot);
                    _cropSavePending = false;
                    // Keep the accepted copy preview as the current read-only
                    // cursor while the durable writer publishes its new identity.
                    // A deliberate gallery return can still detach the review.
                    if(decision==ExternalEditDecision.SaveCopy&&_viewerOpen&&_viewerImageInfo?.Id==review.ImageId)
                    {
                        if(review.Ai is null)ResumeSchedulerAfterExternalEdit();
                    }
                    else DetachAcceptedExternalReview(review);
                    UpdateEditControls();
                    _taskManagerWindow?.RequestRefresh();
                    ReplayGalleryReturnAfterEditAdmission();
                    ReplayCloseAfterEditAdmission();
                    await accepted;
                    // The durable package includes catalog indexing. Release
                    // this exact image before any asynchronous presentation.
                    if(ownsPendingImage)
                    {
                        _pendingEditImageIds.Remove(review.ImageId);
                        ownsPendingImage=false;
                    }
                    if(!Dispatcher.HasShutdownStarted)UpdateEditControls();
                    if (_discardingExternalSession || (!review.ViewerDetached&&!ReferenceEquals(_externalEditReview, review)))
                        return false;
                    if (_shutdownStarted || Dispatcher.HasShutdownStarted) return true;
                    var completed=DurablePackageJournal.OpenExisting(_database).CompletedPayload(saveKey);
                    if(completed is null)return false;
                    committed=System.Text.Json.JsonSerializer.Deserialize<ExternalCommitRecipe>(completed)?.Target
                        ??throw new IOException("Accepted external copy receipt has no target.");
                }
            }
            finally { EndVisibleManualOperation(saveKey); }
            // The file transaction is now complete, even if a subsequent
            // catalog refresh fails. It must not be submitted a second time.
            // Keep the accepted copy review until the shared identity switch
            // has resolved the indexed copy. No zoom/refresh can reveal the
            // old source during that asynchronous catalog read.
            if(decision!=ExternalEditDecision.SaveCopy)ClearExternalReviewPresentation(review);

            try
            {
                await RefreshExternalEditCatalogAsync(review, committed,
                    allowViewerActivation: !review.ViewerDetached);
            }
            catch (Exception ex)
            {
                PCasaDiagnostics.Write("ExternalEdit.CatalogRefresh", ex);
                if(ReferenceEquals(_externalEditReview,review)){ClearExternalReviewPresentation(review);RestoreViewerAfterExternalDiscard(review.ImageId);}
                PcasaDialog.Show(this, UiLanguage.T(
                    "Die Dateientscheidung wurde gespeichert, aber die Galerieaktualisierung ist fehlgeschlagen: ") +
                    ex.Message, UiLanguage.T("Externe Bearbeitung"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            ClearExternalReviewPresentation(review);
            // Once Save/Copy/Cancel has committed, internal tools belong
            // to the current (possibly newly activated) image again.
            // Do not leave them disabled from the completed Topaz review.
            if(!review.ViewerDetached&&!review.SaveAccepted&&review.Ai is null)ResumeSchedulerAfterExternalEdit();
            if (_viewerOpen) UpdateEditControls();
            if (decision == ExternalEditDecision.Cancel &&
                returnToGalleryAfterCancel && _viewerOpen &&
                _viewerSequence is { } activeSequence &&
                _viewerCurrentIndex >= 0 &&
                _viewerCurrentIndex < activeSequence.Count &&
                activeSequence.At(_viewerCurrentIndex).ImageId == review.ImageId)
                ClosePhotoViewer();
            var cleanupPending = ExternalEditTransaction.PendingCleanupCount();
            StatusText.Text = (decision switch
            {
                ExternalEditDecision.Cancel => UiLanguage.T("Externe Bearbeitung abgebrochen."),
                ExternalEditDecision.SaveCopy => UiLanguage.T("Kopie gespeichert: ") +
                    Path.GetFileName(committed),
                _ => UiLanguage.T("Externe Bearbeitung gespeichert.")
            }) + (cleanupPending == 0 ? string.Empty :
                UiLanguage.T(" · Temporäre Bereinigung ausstehend: ") + cleanupPending);
            _scheduler.NotifyTaskViewChanged();
            return true;
        }
        catch (OperationCanceledException) when (_shutdownStarted || Dispatcher.HasShutdownStarted) { return true; }
        catch (Exception ex)
        {
            if (_discardingExternalSession || (!review.ViewerDetached&&!ReferenceEquals(_externalEditReview, review)) ||
                _shutdownStarted || Dispatcher.HasShutdownStarted) return false;
            PCasaDiagnostics.Write("ExternalEdit.Commit", ex);
            var pending=DurablePackageJournal.OpenExisting(_database).Pending().Any(row=>row.Key==saveKey);
            if(!pending&&review.SaveAccepted)
            {
                // A terminal pre-publication failure leaves the original
                // intact and must not strand the accepted UI or private copy.
                try
                {
                    var failed=ReadWriteRecipe<ExternalCommitRecipe>(saveKey);
                    if(failed.IndependentWorkspace&&failed.CandidateHash is null)
                        await Task.Run(()=>ExternalEditTransaction.CleanupAcceptedResult(failed.Snapshot));
                }
                catch(Exception cleanup){PCasaDiagnostics.Write("ExternalEdit.FailedCleanup",cleanup);}
                if(ReferenceEquals(_externalEditReview,review))
                {ClearExternalReviewPresentation(review);RestoreViewerAfterExternalDiscard(review.ImageId);}
            }
            if(review.ViewerDetached&&pending)return true;
            PcasaDialog.Show(this, ex.Message,
                UiLanguage.T("Externe Bearbeitung"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            review.Busy = false;
            if(ownsPendingImage)_pendingEditImageIds.Remove(review.ImageId);
            // A detached completion must not clear a newer editor's pending
            // navigation or shutdown state.
            if(!review.ViewerDetached)
            {
                _cropSavePending = false;
                _returnToGalleryAfterEditAdmission=false;
                ReplayCloseAfterEditAdmission();
            }
            if (!Dispatcher.HasShutdownStarted) UpdateEditControls();
        }
    }

    private async Task RefreshExternalEditCatalogAsync(
        ExternalEditReview review, string? committed,
        bool allowViewerActivation = true)
    {
        var original = review.Snapshot.OriginalPath;
        if (committed is null)
        {
            // Cancel never touched the original or catalog. Do not queue a
            // pointless P0 scan or re-index the whole gallery.
            if (_viewerOpen && _viewerImageInfo?.Id == review.ImageId)
                ShowViewerImage();
            return;
        }
        if(!allowViewerActivation)
        {
            // The accepted writer already indexed and published the result.
            // No second thumbnail generation or whole-gallery reload.
            _viewerOriginalCache.Invalidate(review.ImageId);
            if (IsCurrentViewerImage(review.ImageId) && _photoEditSession?.ImageId != review.ImageId)
                ShowViewerImage(keepCurrentAsPlaceholder:true, forceOriginalReload:true);
            _=RefreshRestoreBadgesAsync();
            return;
        }
        var folderId = await _galleryCatalogReader.ReadAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            using var db = _database.OpenConnection();
            using var command = db.CreateCommand();
            command.CommandText =
                "SELECT folder_id FROM images WHERE id=$id LIMIT 1";
            command.Parameters.AddWithValue("$id", review.ImageId);
            return command.ExecuteScalar() is { } v
                ? Convert.ToInt64(v) : 0L;
        });
        _viewerOriginalCache.Invalidate(review.ImageId);
        _ = RefreshRestoreBadgesAsync();
        if (allowViewerActivation && committed is { } copyPath &&
            !copyPath.Equals(original, StringComparison.OrdinalIgnoreCase))
        {
            // The same viewer activation path as Crop -> Save as Copy.
            await ActivateSavedCopyAsync(new EditWriteRecipe(review.ImageId,
                folderId, original, [], copyPath),linkToSourceForComparison:!review.Snapshot.GeneratedImage,
                stillEligible:()=>ReferenceEquals(_externalEditReview,review)&&!review.ViewerDetached,
                beforeActivate:()=>{ResetEditComparison();_viewerHasOriginal=false;ClearExternalReviewPresentation(review);});
        }
        else
        {
            await RefreshCommittedGalleryImagesAsync(new[]{review.ImageId});
            // If a Save appears to "remove" the photo, record whether it
            // disappeared from the catalog index or only from the viewer.
            // This is a read-only check of the index already in memory.
            if (!_browseIndex.Any(entry => entry.ImageId == review.ImageId))
                PCasaDiagnostics.WriteMessage("ExternalEdit.GalleryVisibility",
                    $"Saved={original}; ImageId={review.ImageId}; " +
                    $"InPublishedIndex=false; ViewerOpen={_viewerOpen}; " +
                    $"CurrentViewerId={_viewerImageInfo?.Id}");
            if (allowViewerActivation && IsCurrentViewerImage(review.ImageId))
            {
                // The result has already been decoded for the review. Do not
                // blank it while an asynchronous catalog/metadata/original
                // re-read catches up with the just-replaced source file.
                ShowViewerImage(keepCurrentAsPlaceholder: true, forceOriginalReload: true);
            }
        }
    }
}

