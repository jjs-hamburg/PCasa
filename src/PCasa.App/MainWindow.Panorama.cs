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
    // single external edit. RAW development publishes without a review dialog.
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
        public BatchResultInput[]? DeclinedCandidate { get; set; }
        public bool RawOfferFailed { get; set; }
        public HashSet<BatchResultInput> SkippedRawOutputs { get; } = [];
    }
    private ExternalBatchReview? _externalBatchReview;
    private Task? _rawReturnTask;
    private bool _rawPublicationAdmissionPending;
    private bool _stoppingExternalSession;
    private Guid? _rawStopSessionId;
    private bool HasInteractiveExternalBatch => _externalBatchReview is { } batch &&
        !RawDevelopment.IsSession(batch.Session);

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
            UiLanguage.T(session.IsPanorama?"Panorama erstellen":
                RawDevelopment.IsSession(session)?"RAW-Entwicklung":"Mehrfachbearbeitung"),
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
        if (_stoppingExternalSession || _panoramaSession is not { } session || _rawStopSessionId == session.Id || _panoramaImportRunning ||
            _panoramaLaunchPending || _externalEditLaunchPending || _externalBatchReview is not { Busy: false } review ||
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
            else if (!session.IsPanorama)
            {
                if (activation)
                {
                    review.RawOfferFailed = false;
                    review.DeclinedCandidate = null;
                }
                if (!review.RawOfferFailed)
                {
                    if (RawDevelopment.IsSession(session))
                    {
                        var pending = TryReturnMultipleResultsAsync(session, review);
                        _rawReturnTask = pending;
                        try { await pending; }
                        finally { if (ReferenceEquals(_rawReturnTask, pending)) _rawReturnTask = null; }
                    }
                    else await TryReturnMultipleResultsAsync(session, review);
                }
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
            {
                if (RawDevelopment.IsSession(session))
                    StatusText.Text = UiLanguage.T("Externe Bearbeitung: ") + ex.Message;
                else ShowFileActionError(ex);
            }
        }
    }

    private async Task<BatchResultInput[]?> ReadBatchSnapshotAsync(PanoramaSession session,
        bool requireCompleteSnapshot = false)
        => await Task.Run(() => RawDevelopment.ReadStableOutputSnapshot(
            session.IsPanorama
                ? PanoramaTransaction.FindPanoramaResults(session).Select(path => new ExternalBatchOutput(0, path))
                : PanoramaTransaction.FindMultipleResults(session),
            allowPartial: RawDevelopment.IsSession(session) && !requireCompleteSnapshot)?.Select(item =>
                new BatchResultInput(item.SourceIndex,item.Path,item.Size,item.ModifiedUtc)).ToArray());

    private async Task<bool> BatchSnapshotStillCurrentAsync(ExternalBatchReview review)
    {
        if(review.RawCandidate is not { } expected)return true; // panorama preview has its own stamp
        var current=await ReadBatchSnapshotAsync(review.Session);
        if (current is not null)
        {
            if (RawDevelopment.IsSession(review.Session))
            {
                // A new export must not invalidate an already accepted stable
                // subset. Recheck exactly the files about to be claimed.
                var selected = review.Outputs.Select(output => expected.Single(stamp =>
                    stamp.SourceIndex == output.SourceIndex &&
                    string.Equals(stamp.Path, output.Path, StringComparison.OrdinalIgnoreCase)));
                if (selected.All(stamp => current.Contains(stamp))) return true;
            }
            else if (expected.SequenceEqual(current)) return true;
        }
        review.RawCandidate=null;
        review.Outputs=[];
        review.DeclinedCandidate=null;
        return false;
    }

    private async Task TryReturnMultipleResultsAsync(PanoramaSession session, ExternalBatchReview review)
    {
        var raw = RawDevelopment.IsSession(session);
        if ((!raw && !IsActive) || !ReferenceEquals(_externalBatchReview, review)) return;
        _panoramaImportRunning=true;
        ExternalEditDecision? decision=null;
        try
        {
            var current=await ReadBatchSnapshotAsync(session);
            if(!ReferenceEquals(_panoramaSession,session)||!ReferenceEquals(_externalBatchReview,review))return;
            if((!raw&&!IsActive)||current is null)
            {
                review.RawCandidate=null;
                return;
            }
            var previous = review.RawCandidate;
            review.RawCandidate=current;
            if (raw)
            {
                // A file must be independently stable across observations;
                // another writer or a newly arriving export cannot block it.
                if (previous is null) return;
                var stable = previous.ToHashSet();
                review.Outputs = current.Where(item => stable.Contains(item) && !review.SkippedRawOutputs.Contains(item))
                    .Select(item => new ExternalBatchOutput(item.SourceIndex, item.Path)).ToArray();
                if (review.Outputs.Length == 0) return;
                decision = ExternalEditDecision.SaveCopy;
            }
            else
            {
                if (previous is null || !previous.SequenceEqual(current)) return;
                if(review.DeclinedCandidate is { } declined&&declined.SequenceEqual(current))return;
                if(current.Length==0&&!ExternalBatchEditorHasExited())return;
                var covered=current.Select(item=>item.SourceIndex).Distinct().Count();
                bool complete=RawDevelopment.CoversAllSources(session,current.Select(item=>item.SourceIndex));
                PCasaDiagnostics.WriteMessage("ExternalBatch.ExportSnapshot",
                    $"Session={session.Id}; Sources={session.Sources.Length}; Covered={covered}; Outputs={current.Length}; Complete={complete}; ProcessExited={ExternalBatchEditorHasExited()}");
                if(current.Length==0)
                {
                    // A launcher can exit while the real editor remains alive.
                    // Even an empty workspace is abandoned only by the user.
                    if(!ExternalBatchEditorHasExited())return;
                    if(PcasaDialog.Show(this,UiLanguage.T("Keine Ergebnisse vorhanden. Bearbeitung beenden?"),
                        UiLanguage.T("Mehrfachbearbeitung"),MessageBoxButton.YesNo,MessageBoxImage.Question,
                        MessageBoxResult.No)==MessageBoxResult.Yes)
                    {
                        if(await BatchSnapshotStillCurrentAsync(review))
                            decision=ExternalEditDecision.Cancel;
                    }
                    else review.DeclinedCandidate=current;
                }
                else
                {
                    if(!complete)
                    {
                        // A pause between exports is NOT an end-of-export event.
                        // The user may deliberately finish with fewer pictures.
                        var partialChoice=PcasaDialog.Show(this,UiLanguage.Format(
                            "{0} von {1} Ausgangsbildern haben Ergebnisse. Bearbeitung beenden und vorhandene Ergebnisse übernehmen?",
                            covered,session.Sources.Length),UiLanguage.T("Mehrfachbearbeitung"),
                            MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No);
                        if(partialChoice!=MessageBoxResult.Yes)
                        {
                            review.DeclinedCandidate=current;
                            review.Outputs=[];
                            return;
                        }
                        if(!await BatchSnapshotStillCurrentAsync(review))return;
                    }
                    review.Outputs=current.Select(item=>new ExternalBatchOutput(item.SourceIndex,item.Path)).ToArray();
                    // Ordinary batches never open the single-photo editor.
                    // Retain the existing Save / Save Copy semantics.
                    var canSave=PanoramaTransaction.CanSaveMultiple(session,review.Outputs);
                    var captions=new Dictionary<MessageBoxResult,string>
                    {
                        [MessageBoxResult.Yes]=UiLanguage.T(canSave?"Speichern":"Als Kopie speichern"),
                        [MessageBoxResult.No]=UiLanguage.T(canSave?"Als Kopie speichern":"Abbrechen"),
                        [MessageBoxResult.Cancel]=UiLanguage.T("Abbrechen")
                    };
                    var choice=PcasaDialog.Show(this,UiLanguage.Format("{0} Ergebnisse übernehmen?",current.Length),
                        UiLanguage.T("Mehrfachbearbeitung"),canSave?MessageBoxButton.YesNoCancel:MessageBoxButton.YesNo,
                        MessageBoxImage.Question,canSave?MessageBoxResult.Cancel:MessageBoxResult.No,captions);
                    if(choice==MessageBoxResult.Yes)decision=canSave?ExternalEditDecision.Save:ExternalEditDecision.SaveCopy;
                    else if(canSave&&choice==MessageBoxResult.No)decision=ExternalEditDecision.SaveCopy;
                    else
                    {
                        review.DeclinedCandidate=current;
                        review.Outputs=[];
                    }
                }
            }
        }
        finally{_panoramaImportRunning=false;_scheduler.NotifyTaskViewChanged();}
        if(decision is null||!ReferenceEquals(_panoramaSession,session))return;
        if(!await CompleteExternalBatchReviewAsync(decision.Value,
            keepSessionOpen: raw)&&review.RawCandidate is not null)
        {
            review.DeclinedCandidate=review.RawCandidate;
            if (raw) review.RawOfferFailed = true;
            review.Outputs=[];
            UpdateEditControls();
        }
    }

    // A stop request survives a busy worker or a still-open export. The
    // existing result timer retries it, without terminating the editor or
    // deleting unclaimed output. Identity prevents stopping a newer session.
    private async Task TryStopRawSessionAsync(Guid id)
    {
        if(_stoppingExternalSession || _externalEditLaunchPending || _panoramaLaunchPending)return;
        if(_panoramaSession?.Id!=id)
        {
            if(_rawStopSessionId==id)_rawStopSessionId=null;
            return;
        }
        _stoppingExternalSession=true;
        UpdateEditControls();
        try
        {
            if(await FinishRawSessionBeforeLaunchAsync())
            {
                _rawStopSessionId=null;
                StatusText.Text=UiLanguage.T("Externe Bearbeitung abgeschlossen.");
            }
            else StatusText.Text=UiLanguage.T("Externe Bearbeitung wird abgeschlossen …");
        }
        catch(IOException ex)
        {
            PCasaDiagnostics.Write("ExternalEdit.StopPending",ex);
            StatusText.Text=UiLanguage.T("Externe Bearbeitung wird abgeschlossen …");
        }
        catch(Exception ex)
        {
            _rawStopSessionId=null;
            PCasaDiagnostics.Write("ExternalEdit.Stop",ex);
            ShowFileActionError(ex);
        }
        finally
        {
            _stoppingExternalSession=false;
            if(!Dispatcher.HasShutdownStarted)UpdateEditControls();
        }
    }

    // Called at the common new external-job boundary, not on editor exit
    // or viewer navigation. Flush completed exports before retiring the workspace.
    private async Task<bool> FinishRawSessionBeforeLaunchAsync()
    {
        if (_externalBatchReview is not { } review || !RawDevelopment.IsSession(review.Session))
            return true;
        var session = review.Session;
        if (_rawReturnTask is { } running) await running;
        if (!ReferenceEquals(_externalBatchReview, review)) return _externalBatchReview is null;
        if (_panoramaImportRunning || review.Busy || HasPendingExternalWrites()) return false;
        // Observe again at the actual launch boundary, including exports
        // produced since the last background observation.
        review.RawOfferFailed = false;
        await TryReturnMultipleResultsAsync(session, review);
        if (HasPendingExternalWrites()) return false;
        await TryReturnMultipleResultsAsync(session, review);
        if (HasPendingExternalWrites()) return false;
        var remaining = await ReadBatchSnapshotAsync(session, requireCompleteSnapshot: true);
        if (remaining is null)
            return false;
        var retained = await Task.Run(() => PanoramaTransaction.CleanupAcceptedBatch(session,
            remaining.Where(review.SkippedRawOutputs.Contains).Select(item => new RawOutputSnapshot(item.SourceIndex, item.Path,
                item.Size, item.ModifiedUtc)).ToArray(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase), CancellationToken.None));
        _externalBatchReview = null;
        _panoramaSession = null;
        if(_rawStopSessionId==session.Id)_rawStopSessionId=null;
        ReleasePanoramaEditorProcess();
        ResumeSchedulerAfterExternalEdit();
        if (retained is not null)
            PcasaDialog.Show(this, UiLanguage.Format("Weitere Ergebnisse wurden gesichert: {0}", retained),
                UiLanguage.T("Externe Bearbeitung"), MessageBoxButton.OK, MessageBoxImage.Warning);
        UpdateEditControls();
        _scheduler.NotifyTaskViewChanged();
        return true;
    }

    private async Task StartPanoramaAsync(
        long[] imageIds, ExternalEditorProgram program,
        bool isPanorama = true)
    {
        if (_panoramaLaunchPending || _externalEditReview is not null || _externalEditLaunchPending || _stoppingExternalSession)
        {
            ShowFileActionError(new InvalidOperationException(
                "Bitte zuerst die laufende externe Bearbeitung abschließen."));
            return;
        }
        _panoramaLaunchPending = true;
        bool suspended = false;
        try
        {
            if (!await FinishRawSessionBeforeLaunchAsync() || _panoramaSession is not null ||
                HasPendingExternalWrites())
            {
                ShowFileActionError(new InvalidOperationException(
                    "Bitte zuerst die laufende externe Bearbeitung abschließen."));
                return;
            }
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
                    LaunchConfiguredExternalEditor(start));
                if (launchClock.ElapsedMilliseconds >= 1000)
                    PCasaDiagnostics.WriteMessage("ExternalBatch.Timing", $"files={inputs.Length}, paths={queuedAt}ms, " +
                    $"queue={startedAt - queuedAt}ms, metadata={metadataAt - startedAt}ms, " +
                    $"stage={launchAt - metadataAt}ms, process={launchClock.ElapsedMilliseconds - launchAt}ms");
                StatusText.Text = UiLanguage.T(isPanorama
                    ? "Panorama erstellen" : "Mehrfachbearbeitung") + " · " +
                    program.Name;
                if (rawDevelopment) ResumeSchedulerAfterExternalEdit();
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
            UpdateEditControls();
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
            _panoramaEditorProcess = await Task.Run(() => LaunchConfiguredExternalEditor(start));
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
        if (!session.IsPanorama) return;
        if (_panoramaImportRunning || !ReferenceEquals(_panoramaSession, session) ||
            _externalBatchReview is { Outputs.Length: > 0 } ||
            !ExternalBatchEditorHasExited())
            return;
        _panoramaImportRunning = true;
        _scheduler.NotifyTaskViewChanged();
        try
        {
            var clock = Stopwatch.StartNew();
            var results = await Task.Run(() => PanoramaTransaction.FindPanoramaResults(session));
            PCasaDiagnostics.WriteMessage("ExternalBatch.Return",
                $"Session={session.Id}; ResultSearchMs={clock.ElapsedMilliseconds}; Found={results.Length}");
            if (!ReferenceEquals(_panoramaSession, session)) return;
            if (results.Length == 0)
            {
                // An unchanged exchange folder is a normal editor exit.
                // No native Windows picker or confirmation is permissible.
                CompleteUnchangedExternalBatch(session);
                return;
            }
            var outputs = results.Select(path => new ExternalBatchOutput(0, path)).ToArray();
            if (outputs.Length > 1 && _externalBatchReview is { } review)
            {
                var snapshot = await Task.Run(() => RawDevelopment.ReadStableOutputSnapshot(outputs));
                if (snapshot is null || !ReferenceEquals(_externalBatchReview, review)) return;
                review.RawCandidate = snapshot.Select(item => new BatchResultInput(item.SourceIndex,
                    item.Path, item.Size, item.ModifiedUtc)).ToArray();
            }
            await PresentExternalBatchReviewAsync(session, outputs);
            PCasaDiagnostics.WriteMessage("ExternalBatch.Return",
                $"Session={session.Id}; PreviewMs={clock.ElapsedMilliseconds}; Ready={_externalBatchReview?.PreviewReady}");
        }
        finally
        {
            _panoramaImportRunning = false;
            _scheduler.NotifyTaskViewChanged();
        }
    }

    private async Task<bool> CompleteExternalBatchReviewAsync(
        ExternalEditDecision decision, bool keepSessionOpen = false)
    {
        var review = _externalBatchReview;
        if (review is null || review.Busy || _panoramaImportRunning)
            return false;
        var session = review.Session;
        if (HasPendingExternalWrites())
        {
            review.Busy=true;
            UpdateEditControls();
            try
            {
                var pending=await FindExternalSaveAsync(session.Id,batch:true);
                if(!ReferenceEquals(_externalBatchReview,review))return false;
                if(pending is not null)
                {
                    RetryExternalSave(pending);
                    return false;
                }
            }
            catch(Exception ex)
            {
                PCasaDiagnostics.Write("ExternalBatch.Retry",ex);
                ShowFileActionError(ex);
                return false;
            }
            finally
            {
                review.Busy=false;
                UpdateEditControls();
            }
        }
        if (!ReferenceEquals(_panoramaSession, session)) return false;
        if (keepSessionOpen && (!RawDevelopment.IsSession(session) || decision != ExternalEditDecision.SaveCopy))
            return false;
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
        bool independentAdmitted=false;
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
            var multiplePanoramas = session.IsPanorama && review.Outputs.Length > 1;
            var effectiveOutputs = review.Outputs.Select(output => session.IsPanorama
                ? output with { Path = panoramaSteps.LastOrDefault(step => step.Kind == "external")?.ExternalPath ?? output.Path }
                : output).ToArray();
            BatchResultInput[] skippedRawOutputs = [];
            if (keepSessionOpen)
            {
                var options = RawOutputOptions.Load();
                // Automatic publication cannot ask a collision question.
                // Keep both files when no noninteractive policy was selected.
                if (options.Collision == RawOutputCollision.Ask)
                    options = options with { Collision = RawOutputCollision.Copy };
                var plan = await Task.Run(() => RawDevelopment.Plan(session, effectiveOutputs, options));
                if (!await BatchSnapshotStillCurrentAsync(review)) return false;
                var acceptedIndices = plan.Select(item => item.OutputIndex).ToHashSet();
                skippedRawOutputs = review.Outputs.Select((output, index) => (output, index))
                    .Where(item => !acceptedIndices.Contains(item.index))
                    .Select(item => review.RawCandidate!.Single(stamp =>
                        stamp.SourceIndex == item.output.SourceIndex &&
                        string.Equals(stamp.Path, item.output.Path, StringComparison.OrdinalIgnoreCase))).ToArray();
                selectedOutputs = plan.Select(item => review.Outputs[item.OutputIndex]).ToArray();
                rawTargets = plan.Select((item, index) => item with { OutputIndex = index }).ToArray();
                var reserved = await Task.Run(PendingRawPublicationTargets);
                if (rawTargets.Any(target => reserved.Contains(target.Target)))
                {
                    review.RawCandidate = null;
                    return false;
                }
            }
            else if (effectiveOutputs.Any(output => RawDevelopment.RequiresOutputLocation(session, output)))
            {
                decision = ExternalEditDecision.SaveCopy;
                var options = RawOutputOptions.Load();
                var dialog = options.AskLocation ? new RawOutputWindow(options,
                    exampleSource: session.Sources[session.IsPanorama ? 0 : effectiveOutputs[0].SourceIndex],
                    exampleOutput: effectiveOutputs[0].Path, panorama: session.IsPanorama, panoramaCount: session.Inputs.Length,
                    panoramaStem: session.IsPanorama ? PanoramaTransaction.ResultStem(session, review.Outputs[0].Path,
                        multiplePanoramas ? null : session.Inputs.Length) : null) { Owner = this } : null;
                // Closing a destination dialog is not permission to erase
                // potentially unfinished exports. Leave the session intact.
                if (dialog is not null && (dialog.ShowDialog() != true || dialog.Selection is null))
                    return false;
                if (dialog?.Selection is { } chosen) options = chosen;
                if(!await BatchSnapshotStillCurrentAsync(review))return false;
                var desired = effectiveOutputs.Select((output, index) =>
                    RawDevelopment.RequiresOutputLocation(session, output)
                        ? RawDevelopment.Destination(session, output, options, review.Outputs[index].Path, multiplePanoramas)
                        : Path.Combine(Path.GetDirectoryName(session.Sources[output.SourceIndex])!,
                            Path.GetFileNameWithoutExtension(session.Sources[output.SourceIndex]) +
                            Path.GetExtension(output.Path))).ToArray();
                if (desired.Any(target => FolderExclusionRules.IsAtOrBelow(target, session.Directory)))
                    throw new IOException("Das Ausgabeverzeichnis darf nicht im Austauschverzeichnis liegen.");
                var plan = await ChooseSaveTargetsAsync(desired, session.Sources, collision: options.Collision);
                if (plan is null) return false;
                if (dialog is not null) options.Save();
                if(!await BatchSnapshotStillCurrentAsync(review))return false;
                selectedOutputs = plan.Select(item => review.Outputs[item.OutputIndex]).ToArray();
                rawTargets = plan.Select((item, index) => item with { OutputIndex = index }).ToArray();
            }

            // Non-RAW explicit Save Copy needs no collision dialog. The
            // existing durable batch writer reserves unique -Kopie targets
            // for all results in one plan. RAW output options above are
            // independent and retain their configured collision policy.

            // Revalidate after ALL destination/collision questions, before
            // freezing the durable recipe. Do not silently adopt new stamps.
            if(!await BatchSnapshotStillCurrentAsync(review))return false;
            if(selectedOutputs.Length==0)
            {
                if (keepSessionOpen)
                {
                    review.SkippedRawOutputs.UnionWith(skippedRawOutputs);
                    review.Outputs = [];
                    return true;
                }
                // All detected results were deliberately skipped, not any
                // outputs that might have arrived after that decision.
                var confirmed=review.RawCandidate;
                var retained=await Task.Run(()=>
                {
                    if(confirmed is null)
                    {
                        PanoramaTransaction.Cleanup(session);
                        return (string?)null;
                    }
                    return PanoramaTransaction.CleanupAcceptedBatch(session,
                        confirmed.Select(item=>new RawOutputSnapshot(item.SourceIndex,item.Path,item.Size,item.ModifiedUtc)).ToArray(),
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase),CancellationToken.None);
                });
                _externalBatchReview=null;
                _panoramaSession=null;
                ReleasePanoramaEditorProcess();
                ResumeSchedulerAfterExternalEdit();
                if (_viewerOpen && _viewerImageInfo?.Id == session.ImageIds[0]) ShowViewerImage();
                if(retained is not null)
                    PcasaDialog.Show(this,UiLanguage.Format("Weitere Ergebnisse wurden gesichert: {0}",retained),
                        UiLanguage.T("Externe Bearbeitung"),MessageBoxButton.OK,MessageBoxImage.Warning);
                return true;
            }
            PCasaDiagnostics.WriteMessage("ExternalBatch.Accept",
                $"Session={session.Id}; Sources={session.Sources.Length}; Detected={review.Outputs.Length}; Accepted={selectedOutputs.Length}; Skipped={review.Outputs.Length-selectedOutputs.Length}");
            var label = decision == ExternalEditDecision.Save
                ? UiLanguage.T("Speichern") : UiLanguage.T("Als Kopie speichern");
            var key = "external:batch-commit:" + Guid.NewGuid().ToString("N");
            BeginVisibleManualOperation(key, label, selectedOutputs.Length);
            string[] saved;
            var catalogWarnings = new List<string>();
            bool detachedObserver = false;
            try
            {
                var outputs = selectedOutputs.Select(output =>
                {
                    if (session.IsPanorama && review.PreviewInput is { } stamp &&
                        string.Equals(stamp.Path, output.Path, StringComparison.OrdinalIgnoreCase)) return stamp;
                    if(review.RawCandidate is { } confirmed)
                        return confirmed.Single(item=>item.SourceIndex==output.SourceIndex&&
                            string.Equals(item.Path,output.Path,StringComparison.OrdinalIgnoreCase));
                    var info = new FileInfo(output.Path);
                    return new BatchResultInput(output.SourceIndex, output.Path,
                        info.Length, info.LastWriteTimeUtc);
                }).ToArray();
                if (_shutdownStarted || Dispatcher.HasShutdownStarted) return false;
                if (keepSessionOpen) _rawPublicationAdmissionPending = true;
                else _cropSavePending=true;
                Task accepted;
                PanoramaSession publicationSession=session;
                var publicationOutputs=outputs;
                try
                {
                    if(keepSessionOpen)
                    {
                        var claim=await Task.Run(()=>ClaimRawPublication(session,outputs,key));
                        publicationSession=claim.Session;
                        publicationOutputs=claim.Outputs;
                    }
                    accepted=await _scheduler.AdmitDurableRecipeAsync(key, ExternalBatchCommitType,
                        System.Text.Json.JsonSerializer.Serialize(new ExternalBatchCommitRecipe(
                            publicationSession, decision, publicationOutputs, RawTargets: rawTargets, PanoramaSteps: panoramaSteps,
                            ConfirmedOutputs:keepSessionOpen ? null : review.RawCandidate, KeepSessionOpen:keepSessionOpen,
                            MultiplePanoramas:multiplePanoramas, IndependentWorkspace:keepSessionOpen)),
                        SchedulerPriority.ManualAction);
                    independentAdmitted=keepSessionOpen;
                }
                catch
                {
                    if(keepSessionOpen && publicationSession.Directory!=session.Directory)
                    {
                        // The scheduler may have journaled the recipe before
                        // the caller observed admission. Never roll back an
                        // already accepted file.
                        var journal=DurablePackageJournal.OpenExisting(_database);
                        if(!journal.Pending().Any(row=>row.Key==key)&&journal.CompletedPayload(key) is null)
                            await Task.Run(()=>RestoreUnadmittedRawPublication(session,outputs,publicationSession));
                    }
                    throw;
                }
                finally
                {
                    if (keepSessionOpen) _rawPublicationAdmissionPending = false;
                    else _cropSavePending=false;
                    ReplayCloseAfterEditAdmission();
                }
                if (keepSessionOpen)
                {
                    review.SkippedRawOutputs.UnionWith(skippedRawOutputs);
                    review.RawCandidate = null;
                    review.Outputs = [];
                    detachedObserver = true;
                    _ = ObserveDetachedRawPublicationAsync(key, accepted, review);
                    return true;
                }
                await accepted;
                if (_shutdownStarted || Dispatcher.HasShutdownStarted) return true;
                var committed=ReadWriteRecipe<ExternalBatchCommitRecipe>(key);
                saved=committed.Prepared!.Select(item=>item.Target).ToArray();
                if(committed.RetainedDirectory is { } retained)
                    catalogWarnings.Add(UiLanguage.Format("Weitere Ergebnisse wurden gesichert: {0}",retained));
            }
            finally { if (!detachedObserver) EndVisibleManualOperation(key); }

            // Activate the new catalog identity after publication, not the
            // source identity used only to route the pending review.
            if ((session.IsPanorama && !multiplePanoramas || RawDevelopment.IsSession(session) && session.ImageIds.Length == 1) && saved.Length == 1)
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
            // The durable package alone owns cleanup, including late exports.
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
            if (keepSessionOpen)
            {
                // A failed detached save owns its own bytes. New exports
                // remain eligible and the edit session may be closed.
                review.RawOfferFailed = !independentAdmitted && ex is not IOException;
                review.RawCandidate = null;
                review.Outputs = [];
                StatusText.Text = UiLanguage.T("Externe Bearbeitung: ") + ex.Message;
            }
            else PcasaDialog.Show(this, ex.Message, UiLanguage.T("Externe Bearbeitung"),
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
    private async Task ObserveDetachedRawPublicationAsync(string key, Task accepted, ExternalBatchReview review)
    {
        try
        {
            await accepted;
            if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
            var committed = ReadWriteRecipe<ExternalBatchCommitRecipe>(key);
            if (ReferenceEquals(_externalBatchReview, review))
                StatusText.Text = UiLanguage.T("RAW-Entwicklung") + ": " +
                    committed.Prepared!.Length + " " + UiLanguage.T("Bilder gespeichert");
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("ExternalBatch.DetachedCommit", ex);
            if (!_shutdownStarted && !Dispatcher.HasShutdownStarted &&
                ReferenceEquals(_externalBatchReview, review))
                StatusText.Text = UiLanguage.T("Externe Bearbeitung: ") + ex.Message;
        }
        finally
        {
            if (!Dispatcher.HasShutdownStarted)
                EndVisibleManualOperation(key);
        }
    }

}

