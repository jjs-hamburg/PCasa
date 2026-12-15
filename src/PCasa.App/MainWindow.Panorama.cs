using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using PCasa.App.Services;
using PCasa.App.Data;

namespace PCasa.App;

public partial class MainWindow
{
    private PanoramaSession? _panoramaSession;
    // Batch and panorama results use the same existing viewer footer as a
    // single external edit. No second result dialog or automatic import.
    private sealed class ExternalBatchReview(PanoramaSession session)
    {
        public PanoramaSession Session { get; } = session;
        public ExternalBatchOutput[] Outputs { get; set; } = [];
        public bool Busy { get; set; }
        public bool PreviewReady { get; set; }
        public BatchResultInput? PreviewInput { get; set; }
        public PanoramaSession? Followup { get; set; }
        public string? FollowupName { get; set; }
        public BatchResultInput? FollowupCandidate { get; set; }
        public BatchResultInput? FollowupInput { get; set; }
        public BatchResultInput[]? RawCandidate { get; set; }
        public bool RawOfferFailed { get; set; }
    }
    private ExternalBatchReview? _externalBatchReview;

    // The catalog selection is only a routing anchor. Pending panorama
    // pixels, dimensions and format belong to the uncommitted output.
    private bool IsPendingPanoramaPreview(long id)
        => _externalBatchReview is { PreviewReady: true } batch &&
           batch.Session.IsPanorama && batch.Session.ImageIds[0] == id &&
           _viewerOpen && _viewerSequence is { } sequence && _viewerCurrentIndex >= 0 &&
           _viewerCurrentIndex < sequence.Count && sequence.At(_viewerCurrentIndex).ImageId == id;

    private string? PendingPanoramaFile(long id)
        => IsPendingPanoramaPreview(id) && _externalBatchReview is { Outputs.Length: 1 } batch
            ? (_photoEditSession?.ImageId == id ? _photoEditSession.LatestExternalPath : null) ?? batch.Outputs[0].Path
            : null;

    private bool CanStartPanoramaFollowup(long id)
        => _externalBatchReview is { Busy: false, Followup: null } &&
           PendingPanoramaFile(id) is { } path && EditableImageFormats.SupportsExternalResult(path);

    private bool CanEditPendingPanorama(long id)
        => CanStartPanoramaFollowup(id) && _externalBatchReview is { } batch &&
           PendingPanoramaFile(id) is { } path && PanoramaTransaction.CanEditSinglePanorama(batch.Session, batch.Outputs, path);

    private bool _panoramaImportRunning;
    private bool _panoramaLaunchPending;
    // The launched external process is tracked until its session ends.
    // A mere Alt+Tab back to PCasa must NOT be treated as editor exit.
    private Process? _panoramaEditorProcess;

    // Same read-only projection as the single external-edit session.
    // No scheduler lane is occupied while the user or external app works.
    private SchedulerTaskViewItem? SnapshotExternalBatchTask()
    {
        if(_externalBatchReview is not { Busy:false } review)return null;
        var session=review.Session;
        var ready=review.Outputs.Length>0&&review.Followup is null;
        return new SchedulerTaskViewItem("external:batch-session:"+session.Id.ToString("N"),
            UiLanguage.T(session.IsPanorama?"Panorama erstellen":"Mehrfachbearbeitung"),
            Path.GetDirectoryName(session.Sources[0])??session.Directory,
            UiLanguage.T(ready?"Ergebnis bereit":"Warte auf Ergebnis oder Entscheidung"),
            _panoramaImportRunning?"Läuft":"Wartet",null,(int)SchedulerPriority.ManualAction,
            long.MinValue,false,false,false,false);
    }

    private async Task StartPanoramaSelectionAsync(long[] imageIds)
    {
        if (RejectFaceFileOperation("Panorama") || imageIds.Length < 2) return;
        var programs = _externalEditors.ForPanorama();
        if (programs.Count == 0) return;
        var dialog = new PanoramaProgramWindow(programs) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SelectedProgram is not { } program)
            return;
        await StartPanoramaAsync(imageIds, program);
    }

    // The same local batch transaction handles panorama assembly and ordinary
    // multiple-image editing. These are independent program capabilities.
    private Task StartMultipleEditorAsync(long[] imageIds, ExternalEditorProgram program)
    {
        if (RejectFaceFileOperation("MultipleExternalEditor") || imageIds.Length < 2 || !program.MultiEdit)
            return Task.CompletedTask;
        return StartPanoramaAsync(imageIds, program, isPanorama: false);
    }

    private async Task CheckExternalBatchReturnAsync(bool activation)
    {
        if (_panoramaSession is not { } session || _panoramaImportRunning ||
            _panoramaLaunchPending || _externalBatchReview is not { Busy: false } review ||
            HasPendingExternalWrites()) return;
        try
        {
            if (review.Followup is not null)
            {
                if (activation)
                {
                    review.RawOfferFailed = false;
                }
                if (!review.RawOfferFailed)
                    await TryReturnPanoramaFollowupAsync(review, activation);
            }
            else if (RawDevelopment.IsSession(session))
            {
                if (activation) review.RawOfferFailed = false;
                if (!review.RawOfferFailed) await TryReturnRawDevelopmentAsync(session, review);
            }
            else if (ExternalBatchEditorHasExited() && (activation || !review.RawOfferFailed))
            {
                if (activation) review.RawOfferFailed = false;
                await TryImportPanoramaAsync(session);
            }
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Panorama.Result", ex);
            // Do not repeatedly interrupt the user if an ambiguous export
            // needs correction in the external editor.
            review.RawOfferFailed = true;
            if (!Dispatcher.HasShutdownStarted)
                ShowFileActionError(ex);
        }
    }

    private async Task TryReturnRawDevelopmentAsync(PanoramaSession session, ExternalBatchReview review)
    {
        if (!IsActive || !ReferenceEquals(_externalBatchReview, review)) return;
        _panoramaImportRunning = true;
        bool ready = false;
        try
        {
            var observed = await Task.Run(() =>
            {
                var outputs = PanoramaTransaction.FindMultipleResults(session);
                return RawDevelopment.ReadStableOutputSnapshot(outputs);
            });
            if (!ReferenceEquals(_panoramaSession, session) || !ReferenceEquals(_externalBatchReview, review))
                return;
            if (!IsActive || observed is null || observed.Length == 0)
            {
                review.RawCandidate = null;
                return;
            }
            var current = observed.Select(item =>
                new BatchResultInput(item.SourceIndex, item.Path, item.Size, item.ModifiedUtc)).ToArray();
            ready = review.RawCandidate is { } previous && previous.SequenceEqual(current);
            review.RawCandidate = current;
            if (ready)
                review.Outputs = current.Select(item =>
                    new ExternalBatchOutput(item.SourceIndex, item.Path)).ToArray();
        }
        finally { _panoramaImportRunning = false; }
        if (!ready || !IsActive || !ReferenceEquals(_panoramaSession, session)) return;
        // Open the destination dialog directly from gallery OR viewer.
        // No preview, no click on a disabled Save Copy footer required.
        if (!await CompleteExternalBatchReviewAsync(ExternalEditDecision.SaveCopy))
            review.RawOfferFailed = true;
    }

    private async Task StartPanoramaAsync(
        long[] imageIds, ExternalEditorProgram program,
        bool isPanorama = true)
    {
        if (_panoramaLaunchPending || _panoramaSession is not null ||
            _externalEditReview is not null || _externalEditLaunchPending || HasPendingExternalWrites())
        {
            ShowFileActionError(new InvalidOperationException(
                "Bitte zuerst die laufende externe Bearbeitung abschließen."));
            return;
        }
        _panoramaLaunchPending = true;
        bool suspended = false;
        try
        {
            // Snapshot every selected identity in visible gallery order.
            var launchClock = Stopwatch.StartNew();
            var sources = await SelectedGalleryImagePathsAsync(imageIds,
                SchedulerPriority.ManualAction);
            if (sources.Length != imageIds.Length)
                throw new IOException("Nicht alle ausgewählten Bilder sind erreichbar.");
            var selectedById = sources.ToDictionary(x => x.Id, x => x.Path);
            var inputs = imageIds.Select(id => (Id: id, Path: selectedById[id])).ToArray();
            if (inputs.Any(input => VideoFormats.IsVideo(input.Path)))
                throw new NotSupportedException("Mehrfachbearbeitung nur für Bilder.");
            var rawDevelopment = !isPanorama && inputs.All(input => RawImageSource.IsRawPath(input.Path));
            if (!isPanorama && !(rawDevelopment && inputs.Length == 1 && program.Matches(inputs[0].Path)) &&
                !program.MatchesMultiple(inputs.Select(x => x.Path).ToArray()))
                throw new InvalidOperationException(
                    "Dieses Programm unterstützt nicht alle ausgewählten Bildformate.");

            var key = (isPanorama ? "panorama:stage:" : "external:multi-stage:") +
                Guid.NewGuid().ToString("N");
            BeginVisibleManualOperation(key, UiLanguage.T(isPanorama
                ? "Panorama erstellen" : "Mehrfachbearbeitung"), 100);
            SuspendSchedulerForExternalEdit();
            suspended = true;
            PanoramaSession session;
            var queuedAt = launchClock.ElapsedMilliseconds;
            long startedAt = 0, metadataAt = 0;
            try
            {
                session = await _scheduler.RunAsync(key,
                    SchedulerPriority.ManualAction, token =>
                    {
                        startedAt = launchClock.ElapsedMilliseconds;
                        string[] tags = [];
                        double? lat = null, lon = null;
                        if (isPanorama)
                            (tags, lat, lon) = ReadPanoramaMetadata(imageIds, token);
                        metadataAt = launchClock.ElapsedMilliseconds;
                        return PanoramaTransaction.Begin(inputs, tags, lat, lon,
                            token, (completed, total) => _scheduler.ReportProgress(
                                key, UiLanguage.T(isPanorama
                                    ? "Panorama erstellen" : "Mehrfachbearbeitung"),
                                total > 0 ? (int)(100.0 * completed / total) : 100,
                                100, inputs[0].Path), isPanorama,
                            workspaceRoot: program.ExchangeDirectory);
                    }, workKind: SchedulerWorkKind.ExternalStaging);
            }
            finally { EndVisibleManualOperation(key); }

            _panoramaSession = session;
            _externalBatchReview = new ExternalBatchReview(session);
            EnsureExternalReviewActivationHook();
            UpdateEditControls();
            try
            {
                var start = new ProcessStartInfo
                {
                    FileName = program.ExecutablePath,
                    WorkingDirectory = session.Directory,
                    UseShellExecute = false
                };
                // PanoramaStudio documents passing multiple input file paths.
                // Autopano receives the same explicit local source list; the
                // output must be exported into this isolated working folder.
                foreach (var path in session.Inputs)
                    start.ArgumentList.Add(path);
                var launchAt = launchClock.ElapsedMilliseconds;
                _panoramaEditorProcess = await Task.Run(() =>
                    Process.Start(start)
                        ?? throw new IOException(
                            "Panoramaprogramm konnte nicht gestartet werden."));
                if (launchClock.ElapsedMilliseconds >= 1000)
                    PCasaDiagnostics.WriteMessage("ExternalBatch.Timing", $"files={inputs.Length}, paths={queuedAt}ms, " +
                    $"queue={startedAt - queuedAt}ms, metadata={metadataAt - startedAt}ms, " +
                    $"stage={launchAt - metadataAt}ms, process={launchClock.ElapsedMilliseconds - launchAt}ms");
                StatusText.Text = UiLanguage.T(isPanorama
                    ? "Panorama erstellen" : "Mehrfachbearbeitung") + " · " +
                    program.Name;
            }
            catch
            {
                _panoramaSession = null;
                _externalBatchReview = null;
                ReleasePanoramaEditorProcess();
                PanoramaTransaction.Cleanup(session);
                UpdateEditControls();
                throw;
            }
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Panorama.Launch", ex);
            ShowFileActionError(ex);
        }
        finally
        {
            _panoramaLaunchPending = false;
            if (suspended && _panoramaSession is null)
                ResumeSchedulerAfterExternalEdit();
            _scheduler.NotifyTaskViewChanged();
        }
    }

    private (string[] Tags, double? Lat, double? Lon) ReadPanoramaMetadata(
        long[] imageIds, CancellationToken token)
    {
        using var db = _database.OpenConnection();
        string[] tags = [];
        double? latitude = null, longitude = null;
        foreach (var id in imageIds)
        {
            token.ThrowIfCancellationRequested();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT COALESCE(t.keywords, ''), x.gps_latitude, x.gps_longitude
                  FROM images i
                  LEFT JOIN image_tags t ON t.image_id=i.id
                  LEFT JOIN image_exif x ON x.image_id=i.id
                 WHERE i.id=$id;
                """;
            command.Parameters.AddWithValue("$id", id);
            using var result = command.ExecuteReader();
            if (!result.Read()) continue;
            if (tags.Length == 0 && result.GetString(0) is { Length: > 0 } words)
                tags = words.Split(['\n', '\r'],
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (latitude is null && !result.IsDBNull(1) && !result.IsDBNull(2))
            {
                latitude = result.GetDouble(1);
                longitude = result.GetDouble(2);
            }
        }
        return (tags, latitude, longitude);
    }

    private bool ExternalBatchEditorHasExited()
    {
        try { return _panoramaEditorProcess?.HasExited == true; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private void ReleasePanoramaEditorProcess()
    {
        // Dispose the process handle, never terminate a user's external app.
        var process = _panoramaEditorProcess;
        _panoramaEditorProcess = null;
        process?.Dispose();
    }

    private void CompleteUnchangedExternalBatch(PanoramaSession session)
    {
        if (!ReferenceEquals(_panoramaSession, session) ||
            !ExternalBatchEditorHasExited()) return;
        _panoramaSession = null;
        _externalBatchReview = null;
        ReleasePanoramaEditorProcess();
        ResumeSchedulerAfterExternalEdit();
        PanoramaTransaction.Cleanup(session);
        if (_viewerOpen && _viewerImageInfo?.Id == session.ImageIds[0])
            ShowViewerImage();
        UpdateEditControls();
        // No Windows file picker, no confirmation dialog, no fake result.
        // Normal exit with no output is not an error and needs no new UI.
        StatusText.Text = "";
    }

    private async Task PresentExternalBatchReviewAsync(
        PanoramaSession session, ExternalBatchOutput[] outputs)
    {
        if (!ReferenceEquals(_panoramaSession, session) ||
            _externalBatchReview is not { } review ||
            !ReferenceEquals(review.Session, session) || review.Busy)
            return;
        review.Outputs = outputs;
        // The same three buttons already used by single-image external
        // editing belong to the viewer. Open its first source, not a new
        // dialog. No file is committed until a footer choice is clicked.
        if (!_viewerOpen)
            BrowseSurface_ImageOpened(BrowseSurface,
                new PCasa.App.Controls.BrowseImageClickedEventArgs(
                    session.ImageIds[0], System.Windows.Input.ModifierKeys.None));
        // BrowseSurface_ImageOpened deliberately ignores requests while the
        // viewer is already open. Do not paint a panorama on an unrelated
        // viewer image: its Save would otherwise target the wrong original.
        // The pending result remains available in the same review session.
        if (!_viewerOpen || _viewerSequence is null ||
            _viewerCurrentIndex < 0 ||
            _viewerSequence.At(_viewerCurrentIndex).ImageId != session.ImageIds[0])
        {
            PCasaDiagnostics.WriteMessage("Panorama.PreviewIdentity",
                "Batch result ready but first source is not the active viewer.");
            UpdateEditControls();
            return;
        }
        StatusText.Text = UiLanguage.T(session.IsPanorama
            ? "Panorama erstellen" : "Mehrfachbearbeitung") + " · " +
            outputs.Length + " " + UiLanguage.T("Ergebnis bereit");
        UpdateEditControls();
        // A failed image preview must never prevent Save Copy or Cancel.
        if (outputs.Length == 0) return;
        var first = outputs[0].Path;
        if (RawImageSource.IsRawPath(first)) return;
        try
        {
            var size = GetViewerRequiredPixelSize();
            var preview = await Task.Run(() =>
            {
                var file = new FileInfo(first);
                var stamp = new BatchResultInput(outputs[0].SourceIndex, first, file.Length, file.LastWriteTimeUtc);
                var dimensions = EditableImageFormats.Dimensions(first);
                var info = new PhotoViewerImageInfo(session.ImageIds[0], first,
                    Path.GetFileName(first), dimensions.Width, dimensions.Height);
                var bitmap = PhotoViewerImageLoader.Load(info, size, CancellationToken.None);
                file.Refresh();
                if (file.Length != stamp.Size || file.LastWriteTimeUtc != stamp.ModifiedUtc)
                    throw new IOException("External result changed during preview.");
                return (Info: info, Bitmap: bitmap, Stamp: stamp);
            });
            if (!ReferenceEquals(_externalBatchReview, review) || !_viewerOpen ||
                _viewerSequence is not { } sequence || _viewerCurrentIndex < 0 ||
                _viewerCurrentIndex >= sequence.Count || sequence.At(_viewerCurrentIndex).ImageId != session.ImageIds[0]) return;
            _viewerDecodeCancellation?.Cancel();
            _viewerZoomCancellation?.Cancel();
            ++_viewerImageRequest;
            _viewerPendingOriginalImageId = null;
            _viewerPendingOriginalPixels = 0;
            _photoEditSession = null;
            if (session.IsPanorama)
            {
                _viewerImageInfo = preview.Info;
                review.PreviewInput = preview.Stamp;
                review.PreviewReady = true;
                _viewerHasOriginal = true;
            }
            SetViewerBitmap(preview.Bitmap);
            ApplyViewerImageLayout();
            UpdateEditControls();
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("ExternalBatch.Preview", ex);
        }
    }

    private async Task StartPanoramaFollowupAsync(long id, ExternalEditorProgram program)
    {
        if (!CanStartPanoramaFollowup(id) || _externalBatchReview is not { } review ||
            GetPendingLiveEditStep() is not null || HasPendingExternalWrites() ||
            PhotoViewerImage.Source is not BitmapSource bitmap) return;
        var session = review.Session;
        if (_photoEditSession?.ImageId != id) _photoEditSession = new PhotoEditSession(id, bitmap);
        var steps = _photoEditSession.AppliedSteps.ToArray();
        var current = _photoEditSession.LatestExternalPath ?? review.Outputs[0].Path;
        if (!program.Matches(current)) return;
        review.Busy = true;
        _externalEditLaunchPending = true;
        UpdateEditControls();
        var key = "panorama:followup:" + Guid.NewGuid().ToString("N");
        BeginVisibleManualOperation(key, UiLanguage.T("Lokale Arbeitskopie erstellen …"), 100);
        try
        {
            var initial = review.PreviewInput ?? throw new IOException("Panorama preview identity missing.");
            // Exactly one scheduler operation owns the entire handoff.
            // Even a failed staging attempt returns the preserved base
            // identity: the old flat folder may already have been cleared.
            var prepared = await _scheduler.RunAsync(key, SchedulerPriority.ManualAction, token =>
            {
                var stamp = initial;
                PanoramaSession? followup = null;
                try
                {
                    if (!FolderExclusionRules.IsAtOrBelow(stamp.Path,
                            PanoramaTransaction.ResultHistoryDirectory(session)))
                    {
                        var history = PanoramaTransaction.CaptureResultCheckpoint(session, stamp.Path,
                            stamp.Size, stamp.ModifiedUtc, token);
                        stamp = stamp with { Path = history };
                    }
                    followup = PanoramaTransaction.PrepareFollowup(session, stamp.Path, steps,
                        program.ExchangeDirectory, token);
                    var info = new FileInfo(followup.Inputs[0]);
                    return (Base: stamp, Followup: followup,
                        Input: (BatchResultInput?)new BatchResultInput(0, info.FullName, info.Length, info.LastWriteTimeUtc),
                        Error: (Exception?)null);
                }
                catch (Exception ex)
                {
                    if (followup is not null) PanoramaTransaction.CleanupFollowup(session, followup);
                    return (Base: stamp, Followup: (PanoramaSession?)null,
                        Input: (BatchResultInput?)null, Error: (Exception?)ex);
                }
            }, workKind: SchedulerWorkKind.ExternalStaging);
            review.PreviewInput = prepared.Base;
            review.Outputs = [new ExternalBatchOutput(0, prepared.Base.Path)];
            if (_viewerImageInfo is { } info) _viewerImageInfo = info with { LocalPath = prepared.Base.Path };
            if (prepared.Error is { } failure) throw failure;
            var followup = prepared.Followup ?? throw new IOException("Panorama follow-up preparation missing.");
            review.Followup = followup;
            review.FollowupName = program.Name;
            review.FollowupCandidate = null;
            review.RawOfferFailed = false;
            review.FollowupInput = prepared.Input;
            ReleasePanoramaEditorProcess();
            var start = new ProcessStartInfo
            {
                FileName = program.ExecutablePath,
                WorkingDirectory = followup.Directory,
                UseShellExecute = false
            };
            start.ArgumentList.Add(followup.Inputs[0]);
            _panoramaEditorProcess = await Task.Run(() => Process.Start(start)
                ?? throw new IOException("External editor could not be started."));
        }
        catch (Exception ex)
        {
            if (review.Followup is { } failed)
                PanoramaTransaction.CleanupFollowup(session, failed);
            review.Followup = null;
            PCasaDiagnostics.Write("Panorama.FollowupLaunch", ex);
            ShowFileActionError(ex);
        }
        finally
        {
            review.Busy = false;
            _externalEditLaunchPending = false;
            EndVisibleManualOperation(key);
            UpdateEditControls();
        }
    }

    private async Task TryReturnPanoramaFollowupAsync(ExternalBatchReview review, bool activation)
    {
        if (!IsActive || review.Followup is not { } followup || review.Busy ||
            !ReferenceEquals(_externalBatchReview, review)) return;
        _panoramaImportRunning = true;
        try
        {
            var initial = review.FollowupInput;
            var verify = activation || review.FollowupCandidate is not null;
            var observed = await Task.Run(() =>
            {
                var input = new FileInfo(followup.Inputs[0]);
                // Always hash on explicit return. Timer ticks check cheap
                // file stamps first, avoiding repeated reads of a large
                // unchanged panorama. Changed same-name output is hashed.
                var changed = initial is null || !input.Exists ||
                    input.Length != initial.Size || input.LastWriteTimeUtc != initial.ModifiedUtc;
                var result = PanoramaTransaction.FindResult(followup, verify || changed);
                if (result is null) return (BatchResultInput?)null;
                var stamps = RawDevelopment.ReadStableOutputSnapshot([new ExternalBatchOutput(0, result)]);
                if (stamps is not { Length: 1 }) return null;
                var stamp = stamps[0];
                return new BatchResultInput(0, stamp.Path, stamp.Size, stamp.ModifiedUtc);
            });
            if (!ReferenceEquals(_externalBatchReview, review) ||
                !ReferenceEquals(review.Followup, followup) || !IsActive) return;
            if (observed is null)
            {
                // The launched process may only be a launcher. Do not
                // discard its workspace on process exit or a focus change.
                // Cancel abandons this follow-up, retaining the panorama.
                review.FollowupCandidate = null;
                return;
            }
            if (review.FollowupCandidate != observed)
            {
                review.FollowupCandidate = observed;
                return;
            }
            // Stable result is accepted irrespective of launcher lifetime.
            // Keep the checkpoint in the batch history, never in the next
            // editor's mutable exchange file.
            var size = GetViewerRequiredPixelSize();
            var preview = await Task.Run(() =>
            {
                var history = PanoramaTransaction.CaptureResultCheckpoint(review.Session,
                    observed.Path, observed.Size, observed.ModifiedUtc, CancellationToken.None);
                var dimensions = EditableImageFormats.Dimensions(history);
                var info = new PhotoViewerImageInfo(review.Session.ImageIds[0], history,
                    Path.GetFileName(observed.Path), dimensions.Width, dimensions.Height);
                return (History: history, Bitmap: PhotoViewerImageLoader.Load(info, size, CancellationToken.None));
            });
            if (!ReferenceEquals(_externalBatchReview, review) ||
                !ReferenceEquals(review.Followup, followup) ||
                !IsPendingPanoramaPreview(review.Session.ImageIds[0]) || _photoEditSession is null) return;
            _photoEditSession.Apply(new PhotoEditStep("external", ExternalPath: preview.History,
                ExternalName: review.FollowupName));
            PanoramaTransaction.CleanupFollowup(review.Session, followup);
            review.Followup = null;
            review.FollowupCandidate = null;
            ReleasePanoramaEditorProcess();
            SetViewerBitmap(preview.Bitmap);
            ApplyViewerImageLayout();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An output held by the writer is not a completed export. The
            // next activation/tick can retry; preserve the prior cursor.
            PCasaDiagnostics.Write("Panorama.FollowupOutput", ex);
        }
        finally
        {
            _panoramaImportRunning = false;
            UpdateEditControls();
        }
    }

    private async Task TryImportPanoramaAsync(PanoramaSession session)
    {
        if (!session.IsPanorama)
        {
            await TryImportMultipleAsync(session);
            return;
        }
        if (_panoramaImportRunning || !ReferenceEquals(_panoramaSession, session) ||
            _externalBatchReview is { Outputs.Length: > 0 } ||
            !ExternalBatchEditorHasExited())
            return;
        _panoramaImportRunning = true;
        _scheduler.NotifyTaskViewChanged();
        try
        {
            var clock = Stopwatch.StartNew();
            var resultPath = await Task.Run(() => PanoramaTransaction.FindResult(session));
            PCasaDiagnostics.WriteMessage("ExternalBatch.Return",
                $"Session={session.Id}; ResultSearchMs={clock.ElapsedMilliseconds}; Found={resultPath is not null}");
            if (!ReferenceEquals(_panoramaSession, session)) return;
            if (resultPath is null)
            {
                // An unchanged exchange folder is a normal editor exit.
                // No native Windows picker or confirmation is permissible.
                CompleteUnchangedExternalBatch(session);
                return;
            }
            await PresentExternalBatchReviewAsync(session,
                [new ExternalBatchOutput(0, resultPath)]);
            PCasaDiagnostics.WriteMessage("ExternalBatch.Return",
                $"Session={session.Id}; PreviewMs={clock.ElapsedMilliseconds}; Ready={_externalBatchReview?.PreviewReady}");
        }
        finally
        {
            _panoramaImportRunning = false;
            _scheduler.NotifyTaskViewChanged();
        }
    }

    private async Task TryImportMultipleAsync(PanoramaSession session)
    {
        if (_panoramaImportRunning || !ReferenceEquals(_panoramaSession, session) ||
            _externalBatchReview is { Outputs.Length: > 0 } ||
            !ExternalBatchEditorHasExited())
            return;
        _panoramaImportRunning = true;
        try
        {
            var outputs = await Task.Run(() =>
                PanoramaTransaction.FindMultipleResults(session));
            if (!ReferenceEquals(_panoramaSession, session)) return;
            if (outputs.Length == 0)
            {
                CompleteUnchangedExternalBatch(session);
                return;
            }
            await PresentExternalBatchReviewAsync(session, outputs);
        }
        finally { _panoramaImportRunning = false; }
    }

    private async Task<bool> CompleteExternalBatchReviewAsync(
        ExternalEditDecision decision)
    {
        var review = _externalBatchReview;
        if (review is null || review.Busy || _panoramaImportRunning || HasPendingExternalWrites())
            return false;
        var session = review.Session;
        if (!ReferenceEquals(_panoramaSession, session)) return false;
        if (decision == ExternalEditDecision.Cancel && review.Followup is { } abandoned)
        {
            // Cancel the current external step, not the already-created
            // panorama and its accepted history. No process is terminated.
            PanoramaTransaction.CleanupFollowup(session, abandoned);
            review.Followup = null;
            review.FollowupCandidate = null;
            review.RawOfferFailed = false;
            ReleasePanoramaEditorProcess();
            UpdateEditControls();
            return true;
        }
        if (decision != ExternalEditDecision.Cancel && (review.Outputs.Length == 0 || review.Followup is not null))
            return false;
        if (decision == ExternalEditDecision.Save &&
            !PanoramaTransaction.CanSaveMultiple(session, review.Outputs))
            return false;

        // Commit live tools to the panorama cursor, not the first camera file.
        if (decision != ExternalEditDecision.Cancel && CanEditPendingPanorama(session.ImageIds[0]) &&
            GetPendingLiveEditStep() is not null && !ApplyEditTool()) return false;
        PhotoEditStep[] panoramaSteps = session.IsPanorama && review.PreviewReady &&
            _photoEditSession?.ImageId == session.ImageIds[0]
            ? _photoEditSession.AppliedSteps.ToArray() : [];
        review.Busy = true;
        _panoramaImportRunning = true;
        UpdateEditControls();
        try
        {
            if (decision == ExternalEditDecision.Cancel)
            {
                if (session.IsPanorama && review.PreviewReady)
                {
                    DiscardLiveEditTool();
                    _photoEditSession = null;
                }
                if (review.Followup is { } followup)
                    PanoramaTransaction.CleanupFollowup(session, followup);
                _externalBatchReview = null;
                _panoramaSession = null;
                ReleasePanoramaEditorProcess();
                ResumeSchedulerAfterExternalEdit();
                PanoramaTransaction.Cleanup(session);
                if (_viewerOpen && _viewerImageInfo?.Id == session.ImageIds[0])
                    ShowViewerImage();
                StatusText.Text = UiLanguage.T("Externe Bearbeitung abgebrochen.");
                UpdateEditControls();
                return true;
            }

            RawOutputTarget[]? rawTargets = null;
            var selectedOutputs = review.Outputs;
            var effectiveOutputs = review.Outputs.Select(output => session.IsPanorama
                ? output with { Path = panoramaSteps.LastOrDefault(step => step.Kind == "external")?.ExternalPath ?? output.Path }
                : output).ToArray();
            if (effectiveOutputs.Any(output => RawDevelopment.RequiresOutputLocation(session, output)))
            {
                decision = ExternalEditDecision.SaveCopy;
                var options = RawOutputOptions.Load();
                var dialog = options.AskLocation ? new RawOutputWindow(options,
                    exampleSource: session.Sources[session.IsPanorama ? 0 : effectiveOutputs[0].SourceIndex],
                    exampleOutput: effectiveOutputs[0].Path, panorama: session.IsPanorama, panoramaCount: session.Inputs.Length) { Owner = this } : null;
                if (dialog is not null && (dialog.ShowDialog() != true || dialog.Selection is null))
                {
                    // Explicit Cancel abandons only this session's exchange copies.
                    _externalBatchReview = null;
                    _panoramaSession = null;
                    ReleasePanoramaEditorProcess();
                    ResumeSchedulerAfterExternalEdit();
                    PanoramaTransaction.Cleanup(session);
                    if (_viewerOpen && _viewerImageInfo?.Id == session.ImageIds[0]) ShowViewerImage();
                    return true;
                }
                if (dialog?.Selection is { } chosen) options = chosen;
                // The modal dialog may have been open while the developer
                // continued writing exports. Recheck the exact observed set.
                if (review.RawCandidate is { } observed)
                {
                    var current = await Task.Run(() => RawDevelopment.ReadStableOutputSnapshot(
                        PanoramaTransaction.FindMultipleResults(session)));
                    if (current is null || !observed.SequenceEqual(current.Select(item =>
                        new BatchResultInput(item.SourceIndex, item.Path, item.Size, item.ModifiedUtc))))
                    {
                        review.RawCandidate = null;
                        review.Outputs = [];
                        return false;
                    }
                }
                var desired = effectiveOutputs.Select(output =>
                    RawDevelopment.RequiresOutputLocation(session, output)
                        ? RawDevelopment.Destination(session, output, options)
                        : Path.Combine(Path.GetDirectoryName(session.Sources[output.SourceIndex])!,
                            Path.GetFileNameWithoutExtension(session.Sources[output.SourceIndex]) +
                            Path.GetExtension(output.Path))).ToArray();
                if (desired.Any(target => FolderExclusionRules.IsAtOrBelow(target, session.Directory)))
                    throw new IOException("Das Ausgabeverzeichnis darf nicht im Austauschverzeichnis liegen.");
                var plan = await ChooseSaveTargetsAsync(desired, session.Sources, collision: options.Collision);
                if (plan is null) return false;
                if (dialog is not null) options.Save();
                if (plan.Length == 0)
                {
                    // All existing results were deliberately skipped.
                    _externalBatchReview = null;
                    _panoramaSession = null;
                    ReleasePanoramaEditorProcess();
                    ResumeSchedulerAfterExternalEdit();
                    PanoramaTransaction.Cleanup(session);
                    if (_viewerOpen && _viewerImageInfo?.Id == session.ImageIds[0]) ShowViewerImage();
                    return true;
                }
                selectedOutputs = plan.Select(item => review.Outputs[item.OutputIndex]).ToArray();
                rawTargets = plan.Select((item, index) => item with { OutputIndex = index }).ToArray();
            }

            else if (decision == ExternalEditDecision.SaveCopy)
            {
                var desired = review.Outputs.Select(output =>
                {
                    var source = session.Sources[session.IsPanorama ? 0 : output.SourceIndex];
                    var stem = Path.GetFileNameWithoutExtension(source);
                    if (session.IsPanorama) stem += "-" + session.Inputs.Length + "px-Panorama";
                    var effectivePath = session.IsPanorama
                        ? panoramaSteps.LastOrDefault(step => step.Kind == "external")?.ExternalPath ?? output.Path
                        : output.Path;
                    return Path.Combine(Path.GetDirectoryName(source)!, stem + Path.GetExtension(effectivePath));
                }).ToArray();
                rawTargets = await ChooseSaveTargetsAsync(desired, session.Sources);
                if (rawTargets is null) return false;
            }

            var label = decision == ExternalEditDecision.Save
                ? UiLanguage.T("Speichern") : UiLanguage.T("Als Kopie speichern");
            var key = "external:batch-commit:" + Guid.NewGuid().ToString("N");
            BeginVisibleManualOperation(key, label, Math.Max(1, review.Outputs.Length));
            string[] saved;
            var catalogWarnings = new List<string>();
            try
            {
                var outputs = selectedOutputs.Select(output =>
                {
                    if (session.IsPanorama && review.PreviewInput is { } stamp &&
                        string.Equals(stamp.Path, output.Path, StringComparison.OrdinalIgnoreCase)) return stamp;
                    var info = new FileInfo(output.Path);
                    return new BatchResultInput(output.SourceIndex, output.Path,
                        info.Length, info.LastWriteTimeUtc);
                }).ToArray();
                _cropSavePending=true;
                Task accepted;
                try
                {
                    accepted=await _scheduler.AdmitDurableRecipeAsync(key, ExternalBatchCommitType,
                        System.Text.Json.JsonSerializer.Serialize(new ExternalBatchCommitRecipe(
                            session, decision, outputs, RawTargets: rawTargets, PanoramaSteps: panoramaSteps)), SchedulerPriority.ManualAction);
                }
                finally
                {
                    _cropSavePending=false;
                    if(_closeAfterEditAdmission)
                    {
                        _closeAfterEditAdmission=false;
                        Dispatcher.BeginInvoke(new Action(Close));
                    }
                }
                await accepted;
                if (_shutdownStarted || Dispatcher.HasShutdownStarted) return true;
                saved = ReadWriteRecipe<ExternalBatchCommitRecipe>(key).Prepared!
                    .Select(item => item.Target).ToArray();
            }
            finally { EndVisibleManualOperation(key); }

            // Activate the new catalog identity after publication, not the
            // source identity used only to route the pending review.
            if ((session.IsPanorama || RawDevelopment.IsSession(session) && session.ImageIds.Length == 1) && saved.Length == 1)
            {
                try
                {
                    // A configured destination need not belong to a monitored root.
                    // Preserve the saved result and provenance without forcing a viewer switch.
                    if (await Task.Run(() => CatalogImageIdAtPath(saved[0])) is not null)
                        await ActivateSavedCopyAsync(new EditWriteRecipe(
                            session.ImageIds[0], 0, session.Sources[0], [], saved[0]),
                            linkToSourceForComparison: false);
                }
                catch (Exception ex)
                {
                    PCasaDiagnostics.Write("Panorama.ActivateResult", ex);
                    catalogWarnings.Add(Path.GetFileName(saved[0]) + ": " +
                        UiLanguage.T("Ergebnis gespeichert, aber Viewerwechsel fehlgeschlagen: ") +
                        ex.Message);
                }
            }
            _externalBatchReview = null;
            _panoramaSession = null;
            if (session.IsPanorama && _viewerImageInfo?.Id == session.ImageIds[0])
                _photoEditSession = null;
            ReleasePanoramaEditorProcess();
            ResumeSchedulerAfterExternalEdit();
            PanoramaTransaction.Cleanup(session);
            UpdateEditControls();
            // If the activation failed, discard the misleading preview.
            if ((session.IsPanorama || RawDevelopment.IsSession(session)) && _viewerOpen &&
                _viewerImageInfo?.Id == session.ImageIds[0])
                ShowViewerImage();
            await RefreshBrowseGalleryAsync(forceIndexReload: true);
            StatusText.Text = (RawDevelopment.IsSession(session) ? UiLanguage.T("RAW-Entwicklung") :
                UiLanguage.T(session.IsPanorama ? "Panorama erstellen" : "Mehrfachbearbeitung")) +
                ": " + saved.Length + " " + UiLanguage.T("Bilder gespeichert");
            if (catalogWarnings.Count > 0)
                PcasaDialog.Show(this,
                    string.Join(Environment.NewLine, catalogWarnings.Take(10)),
                    UiLanguage.T("Externe Bearbeitung"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            return true;
        }
        catch (OperationCanceledException) when (_shutdownStarted || Dispatcher.HasShutdownStarted) { return true; }
        catch (Exception ex)
        {
            if (_shutdownStarted || Dispatcher.HasShutdownStarted) return false;
            PCasaDiagnostics.Write("ExternalBatch.Commit", ex);
            PcasaDialog.Show(this, ex.Message, UiLanguage.T("Externe Bearbeitung"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            review.Busy = false;
            _panoramaImportRunning = false;
            _scheduler.NotifyTaskViewChanged();
            if (!Dispatcher.HasShutdownStarted) UpdateEditControls();
        }
    }
}
