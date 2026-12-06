using System.Diagnostics;
using System.IO;
using System.Windows;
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
        public BatchResultInput[]? RawCandidate { get; set; }
        public bool RawOfferFailed { get; set; }
    }
    private ExternalBatchReview? _externalBatchReview;
    private bool _panoramaImportRunning;
    private bool _panoramaLaunchPending;
    private bool _panoramaActivationHooked;
    private System.Windows.Threading.DispatcherTimer? _rawReturnTimer;
    // The launched external process is tracked until its session ends.
    // A mere Alt+Tab back to PCasa must NOT be treated as editor exit.
    private Process? _panoramaEditorProcess;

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

    private void HookPanoramaActivation()
    {
        if (_panoramaActivationHooked) return;
        _panoramaActivationHooked = true;
        // RAW programs can keep running, hand off to another process or
        // reuse an existing instance. Returning focus and stable exports,
        // not the launcher process lifetime, own the RAW output decision.
        _rawReturnTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background)
            { Interval = TimeSpan.FromSeconds(1) };
        _rawReturnTimer.Tick += async (_, _) =>
        {
            if (IsActive && _panoramaSession is { } session && RawDevelopment.IsSession(session))
                await CheckExternalBatchReturnAsync(activation: false);
        };
        Closed += (_, _) => _rawReturnTimer.Stop();
        _rawReturnTimer.Start();
        Activated += async (_, _) => await CheckExternalBatchReturnAsync(activation: true);
    }

    private async Task CheckExternalBatchReturnAsync(bool activation)
    {
        if (_panoramaSession is not { } session || _panoramaImportRunning ||
            _panoramaLaunchPending || _externalBatchReview is not { Busy: false } review ||
            HasPendingExternalWrites()) return;
        try
        {
            if (RawDevelopment.IsSession(session))
            {
                if (activation) review.RawOfferFailed = false;
                if (!review.RawOfferFailed) await TryReturnRawDevelopmentAsync(session, review);
            }
            else if (activation && ExternalBatchEditorHasExited())
                await TryImportPanoramaAsync(session);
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
            try
            {
                session = await _scheduler.RunAsync(key,
                    SchedulerPriority.ManualAction, token =>
                    {
                        string[] tags = [];
                        double? lat = null, lon = null;
                        if (isPanorama)
                            (tags, lat, lon) = ReadPanoramaMetadata(imageIds, token);
                        return PanoramaTransaction.Begin(inputs, tags, lat, lon,
                            token, (completed, total) => _scheduler.ReportProgress(
                                key, UiLanguage.T(isPanorama
                                    ? "Panorama erstellen" : "Mehrfachbearbeitung"),
                                total > 0 ? (int)(100.0 * completed / total) : 100,
                                100, inputs[0].Path), isPanorama,
                            workspaceRoot: program.ExchangeDirectory);
                    }, workKind: SchedulerWorkKind.Catalog);
            }
            finally { EndVisibleManualOperation(key); }

            _panoramaSession = session;
            _externalBatchReview = new ExternalBatchReview(session);
            HookPanoramaActivation();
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
                _panoramaEditorProcess = await Task.Run(() =>
                    Process.Start(start)
                        ?? throw new IOException(
                            "Panoramaprogramm konnte nicht gestartet werden."));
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
            var bitmap = await Task.Run(() =>
            {
                var dimensions = EditableImageFormats.Dimensions(first);
                return PhotoViewerImageLoader.Load(
                    new PhotoViewerImageInfo(session.ImageIds[0], first,
                        Path.GetFileName(first), dimensions.Width, dimensions.Height),
                    size, CancellationToken.None);
            });
            if (!ReferenceEquals(_externalBatchReview, review)) return;
            _viewerDecodeCancellation?.Cancel();
            ++_viewerImageRequest;
            _photoEditSession = null;
            SetViewerBitmap(bitmap);
            ApplyViewerImageLayout();
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("ExternalBatch.Preview", ex);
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
        try
        {
            var resultPath = await Task.Run(() => PanoramaTransaction.FindResult(session));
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
        }
        finally { _panoramaImportRunning = false; }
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
        if (decision != ExternalEditDecision.Cancel && review.Outputs.Length == 0)
            return false;
        if (decision == ExternalEditDecision.Save &&
            !PanoramaTransaction.CanSaveMultiple(session, review.Outputs))
            return false;

        review.Busy = true;
        _panoramaImportRunning = true;
        UpdateEditControls();
        try
        {
            if (decision == ExternalEditDecision.Cancel)
            {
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
            if (RawDevelopment.IsSession(session))
            {
                var dialog = new RawOutputWindow(RawOutputOptions.Load()) { Owner = this };
                if (dialog.ShowDialog() != true || dialog.Selection is not { } options)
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
                var desired = review.Outputs.Select(output => RawDevelopment.Destination(
                    session.Sources[output.SourceIndex], output.Path, options)).ToArray();
                if (desired.Any(target => FolderExclusionRules.IsAtOrBelow(target, session.Directory)))
                    throw new IOException("Das Ausgabeverzeichnis darf nicht im Austauschverzeichnis liegen.");
                var plan = await ChooseSaveTargetsAsync(desired, session.Sources);
                if (plan is null) return false;
                options.Save();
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
                    return Path.Combine(Path.GetDirectoryName(source)!, stem + Path.GetExtension(output.Path));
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
                    var info = new FileInfo(output.Path);
                    return new BatchResultInput(output.SourceIndex, output.Path,
                        info.Length, info.LastWriteTimeUtc);
                }).ToArray();
                var accepted = _scheduler.EnqueueDurableRecipeAsync(key, ExternalBatchCommitType,
                    System.Text.Json.JsonSerializer.Serialize(new ExternalBatchCommitRecipe(
                        session, decision, outputs, RawTargets: rawTargets)), SchedulerPriority.ManualAction);
                await accepted;
                if (_shutdownStarted || Dispatcher.HasShutdownStarted) return true;
                saved = ReadWriteRecipe<ExternalBatchCommitRecipe>(key).Prepared!
                    .Select(item => item.Target).ToArray();
            }
            finally { EndVisibleManualOperation(key); }

            // A preview has the FIRST INPUT's identity until the result is
            // indexed. Keep edit tools disabled while switching to the real
            // panorama image ID; otherwise Crop could write the first source.
            if (session.IsPanorama && saved.Length == 1)
            {
                try
                {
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
            if (!Dispatcher.HasShutdownStarted) UpdateEditControls();
        }
    }
}
