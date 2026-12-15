using System.IO;
using System.Text.Json;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private const string ExternalCommitType = "external-commit-v1";
    private const string ExternalBatchCommitType = "external-batch-commit-v1";

    private bool HasPendingExternalWrites()
        => DurablePackageJournal.OpenExisting(_database).HasPendingExternalWrites();

    // The durable writer and its manifest are one user operation. Stop
    // only matching accepted recipes; unrelated writes are not discarded.
    private bool _discardingExternalSession;

    private async Task<bool> DiscardExternalSessionAsync(Guid sessionId,
        bool returnToGallery = false)
    {
        if (_discardingExternalSession || _externalEditLaunchPending) return false;
        _discardingExternalSession = true;
        try
        {
            var journal = new DurablePackageJournal(_database);
            var owned = await Task.Run(() => journal.Pending()
                .Where(row => row.Type == ExternalCommitType &&
                    JsonSerializer.Deserialize<ExternalCommitRecipe>(row.Payload)?.Snapshot.Id == sessionId)
                .ToArray());
            var affectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in owned)
            {
                // Pause awaits the complete worker lifetime including the
                // journal continuation. A deferred retry cannot race cleanup.
                if (row.State != "paused")
                    await _scheduler.PauseDurableTaskAsync(row.Key);
                var recipe = ReadWriteRecipe<ExternalCommitRecipe>(row.Key);
                affectedPaths.Add(recipe.Snapshot.OriginalPath);
                if (recipe.Target is string target) affectedPaths.Add(target);
                await _scheduler.DeleteDurableTaskAsync(row.Key);
            }
            if (journal.Pending().Any(row => row.Type == ExternalCommitType &&
                JsonSerializer.Deserialize<ExternalCommitRecipe>(row.Payload)?.Snapshot.Id == sessionId))
                return false;
            var discarded = await _scheduler.RunAsync(
                "external:discard:" + Guid.NewGuid().ToString("N"),
                SchedulerPriority.ManualAction, token =>
                {
                    var session = ExternalEditTransaction.FindPending();
                    if (session is null) return true; // writer already completed
                    if (session.Id != sessionId) return false;
                    affectedPaths.Add(session.OriginalPath);
                    if (session.FinalTarget is string target) affectedPaths.Add(target);
                    ExternalEditTransaction.Commit(session, null, ExternalEditDecision.Cancel, token);
                    return true;
                }, workKind: SchedulerWorkKind.Catalog);
            if (!discarded) return false;
            if (_externalEditReview is { } review && review.Snapshot.Id == sessionId)
            {
                _externalEditReview = null;
                _photoEditSession = null;
                if (_cropActive) EndCrop();
                if (_straightenActive) LeaveStraighten();
                if (_brightnessActive) LeaveBrightness();
                if (_advancedToneActive) LeaveAdvancedTone();
                _photoEditSession = null;
                _latestExternalComparison = null;
                _externalComparisonUnavailableImageId = null;
                ResetEditComparison();
                _externalVideoReviewDialog?.Close();
                _externalVideoReviewDialog = null;
                _cropSavePending = false;
                _viewerOriginalCache.Remove(review.ImageId);
                if (returnToGallery && _viewerOpen) ClosePhotoViewer();
                else if (_viewerOpen && _viewerImageInfo?.Id == review.ImageId)
                    ShowViewerImage();
            }
            ResumeSchedulerAfterExternalEdit();
            // Reconcile actual files, not intended outputs. This also covers
            // a writer canceled after atomic publication but before indexing.
            foreach (var path in affectedPaths)
                await _scheduler.RunAsync("external:catalog:" + Guid.NewGuid().ToString("N"),
                    SchedulerPriority.ManualAction, token =>
                    {
                        var root = FolderExclusionRules.FindOwner(path, _folderRepository.GetAll());
                        if (root is not null && SourceFilePresence.Probe(path) == FilePresence.Present)
                            _folderScanner.ScanFile(root, path, cancellationToken: token);
                        return true;
                    }, workKind: SchedulerWorkKind.Catalog);
            await RefreshBrowseGalleryAsync(forceIndexReload: true, warmViewport: false);
            return true;
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("ExternalEdit.Discard", ex);
            if (!_shutdownStarted && !Dispatcher.HasShutdownStarted)
                PcasaDialog.Show(this, ex.Message, UiLanguage.T("Externe Bearbeitung"),
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return false;
        }
        finally
        {
            _discardingExternalSession = false;
            _scheduler.NotifyTaskViewChanged();
            if (!Dispatcher.HasShutdownStarted) UpdateEditControls();
        }
    }

    private T ReadWriteRecipe<T>(string key) where T : class
    {
        using var db = _database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT payload_json FROM scheduler_packages WHERE package_key=$key";
        command.Parameters.AddWithValue("$key", key);
        var payload = command.ExecuteScalar() as string
            ?? throw new IOException("Accepted write recipe is missing.");
        return JsonSerializer.Deserialize<T>(payload)
            ?? throw new IOException("Accepted write recipe is invalid.");
    }

    private sealed record ExternalCommitRecipe(long ImageId, ExternalEditSnapshot Snapshot,
        ExternalEditDecision Decision, string ResultPath, long ResultSize,
        DateTime ResultWriteUtc, PhotoEditStep[] InternalSteps,
        string? StagedPath = null, string? Target = null, string? CandidateHash = null,
        string? ChosenTarget = null, string? ExistingTargetHash = null);

    private SchedulerTaskPackage BuildExternalCommitPackage(string key, string payload)
    {
        var request = JsonSerializer.Deserialize<ExternalCommitRecipe>(payload)
            ?? throw new InvalidDataException("Invalid external edit recipe.");
        var package = new SchedulerTaskPackage(key);
        package.AddStep(token =>
        {
            token.ThrowIfCancellationRequested();
            _scheduler.ReportProgress(key, UiLanguage.T("Externe Bearbeitung"), 0, 100,
                request.Snapshot.OriginalPath);
            if (request.Target is { } published && request.CandidateHash is { } hash &&
                SourceFilePresence.Probe(published) == FilePresence.Present &&
                WriteHash(published) == hash)
            {
                ExternalEditTransaction.FinishPublished(request.Snapshot);
            }
            else
            {
                if (request.StagedPath is null)
                {
                    var result = new FileInfo(request.ResultPath);
                    if (!result.Exists || result.Length != request.ResultSize ||
                        result.LastWriteTimeUtc != request.ResultWriteUtc)
                        throw new IOException("Das externe Ergebnis wurde nach der internen Bearbeitung geändert. Bitte Ergebnis erneut prüfen.");
                    var directory = Path.Combine(request.Snapshot.DirectoryPath, ".pcasa-internal");
                    var staged = Path.Combine(directory, "result" + result.Extension.ToLowerInvariant());
                    if (!string.Equals(staged, request.ResultPath, StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.CreateDirectory(directory);
                        // Only our private staging path is disposable; the
                        // editor's exact confirmed result remains untouched.
                        if (File.Exists(staged)) File.Delete(staged);
                        if (request.InternalSteps.Length > 0)
                            staged = JpegCropWriter.EditExternalWorkspaceResult(
                                request.ResultPath, request.Snapshot.DirectoryPath,
                                request.InternalSteps, token);
                        else
                        {
                            ExternalEditTransaction.CopyAtomic(request.ResultPath, staged, false,
                                token, modifiedUtc: request.ResultWriteUtc);
                        }
                    }
                    request = request with { StagedPath = staged };
                    PersistWriteRecipe(key, request);
                }
                var committed = ExternalEditTransaction.Commit(request.Snapshot,
                    request.StagedPath, request.Decision, token,
                    (done, total) => _scheduler.ReportProgress(key,
                        UiLanguage.T("Externe Bearbeitung"),
                        total <= 0 ? 100 : (int)(done * 100 / total), 100,
                        request.Snapshot.OriginalPath),
                    beforePublish: (target, candidate) =>
                    {
                        if (request.Target is not null &&
                            !string.Equals(request.Target, target, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("External result target changed during recovery.");
                        request = request with { Target = target, CandidateHash = candidate };
                        PersistWriteRecipe(key, request);
                    }, chosenTarget: request.ChosenTarget, existingTargetHash: request.ExistingTargetHash);
                if (committed is null || request.Target is null)
                    throw new IOException("External edit did not publish its accepted result.");
            }
            _scheduler.ReportProgress(key, UiLanguage.T("Externe Bearbeitung"), 100, 100,
                request.Target);
            return Task.CompletedTask;
        });
        package.AddStep(token =>
        {
            if (request.Target is not { } target)
                throw new IOException("External result receipt is incomplete.");
            IndexAcceptedExternalResult(target, token);
            return Task.CompletedTask;
        });
        return package;
    }

    private void IndexAcceptedExternalResult(string path, CancellationToken token)
    {
        var root = FolderExclusionRules.FindOwner(path, _folderRepository.GetAll())
            ?? throw new IOException("Ausgabeverzeichnis nicht im Katalog: " + path);
        if (CatalogImageIdAtPath(path) is long existing)
            new BrowseCacheRepository(_database).InvalidateImage(existing);
        var result = _folderScanner.ScanFile(root, path,
            cancellationToken: token, publishCatalogChange: false, forceExifRefresh: true);
        if (result.Failed > 0 || result.ImageFilesSeen == 0 ||
            CatalogImageIdAtPath(path) is not long imageId)
            throw new IOException("Gespeichert, aber Katalogisierung fehlgeschlagen: " + path);
        new BrowseCacheBuilder(new BrowseCacheRepository(_database),
            new BrowseThumbnailProfileRepository(_database)).RebuildSingleImage(imageId, token);
    }

    private async Task ObserveRecoveredExternalWriteAsync(Task task, string key)
    {
        try
        {
            await task;
            if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
            ResumeSchedulerAfterExternalEdit();
            if (_externalEditReview is { } review && key.StartsWith("external:commit:", StringComparison.Ordinal))
            {
                var request = ReadWriteRecipe<ExternalCommitRecipe>(key);
                if (request.Snapshot.Id == review.Snapshot.Id)
                {
                    ClearExternalReviewPresentation(review);
                    _cropSavePending = false;
                }
            }
            if (key.StartsWith("external:batch-commit:", StringComparison.Ordinal))
            {
                _externalBatchReview = null;
                _panoramaSession = null;
                ReleasePanoramaEditorProcess();
            }
            _viewerOriginalCache.Clear();
            await RefreshBrowseGalleryAsync(forceIndexReload: true, warmViewport: false);
            _ = RefreshRestoreBadgesAsync();
            UpdateEditControls();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("ExternalEdit.Recovery", ex); }
        finally
        {
            if (!_shutdownStarted && !Dispatcher.HasShutdownStarted)
                EndVisibleManualOperation(key);
        }
    }

    private sealed record BatchResultInput(int SourceIndex, string Path, long Size, DateTime ModifiedUtc);
    private sealed record BatchResultPrepared(string Staged, string Target, string Hash,
        DateTime CreatedUtc, DateTime ModifiedUtc, string? OriginalHash);
    private sealed record ExternalBatchCommitRecipe(PanoramaSession Session,
        ExternalEditDecision Decision, BatchResultInput[] Outputs,
        BatchResultPrepared[]? Prepared = null, RawOutputTarget[]? RawTargets = null,
        PhotoEditStep[]? PanoramaSteps = null);

    private SchedulerTaskPackage BuildExternalBatchCommitPackage(string key, string payload)
    {
        var request = JsonSerializer.Deserialize<ExternalBatchCommitRecipe>(payload)
            ?? throw new InvalidDataException("Invalid external batch recipe.");
        var session = request.Session;
        var replace = request.Decision == ExternalEditDecision.Save;
        var planned = request.RawTargets is not null;
        var raw = planned && request.Outputs.Any(output =>
            RawDevelopment.RequiresOutputLocation(session, new ExternalBatchOutput(output.SourceIndex,
                session.IsPanorama ? request.PanoramaSteps?.LastOrDefault(step => step.Kind == "external")?.ExternalPath ?? output.Path : output.Path)));
        if (planned && (replace || request.RawTargets!.Length != request.Outputs.Length ||
            request.RawTargets.Where((target, index) => target.OutputIndex != index).Any()))
            throw new InvalidDataException("Invalid RAW output plan.");
        if (request.Outputs.Length == 0 || session.IsPanorama && (request.Outputs.Length != 1 || replace) ||
            replace && !PanoramaTransaction.CanSaveMultiple(session,
                request.Outputs.Select(item => new ExternalBatchOutput(item.SourceIndex, item.Path)).ToArray()))
            throw new InvalidDataException("Invalid external batch result mapping.");
        if (request.PanoramaSteps is { Length: > 0 } && (!session.IsPanorama || replace ||
            request.PanoramaSteps.Any(step => step.Kind == "external" &&
                (step.ExternalPath is not { } path ||
                 !FolderExclusionRules.IsAtOrBelow(path, PanoramaTransaction.ResultHistoryDirectory(session)) ||
                 session.Sources.Contains(path, StringComparer.OrdinalIgnoreCase)))))
            throw new InvalidDataException("Invalid panorama edit recipe.");
        var package = new SchedulerTaskPackage(key);
        package.AddStep(token =>
        {
            if (request.Prepared is not null) return Task.CompletedTask;
            if (replace)
            {
                if (session.InputHashes is not { } hashes || hashes.Length != session.Sources.Length)
                    throw new IOException("Die ursprüngliche Sitzungsidentität fehlt.");
                for (var i = 0; i < hashes.Length; i++)
                    if (WriteHash(session.Sources[i]) != hashes[i])
                        throw new IOException("Ein Original wurde seit Beginn der externen Bearbeitung verändert.");
            }
            var directory = Path.Combine(session.Directory, ".pcasa-internal");
            Directory.CreateDirectory(directory);
            var prepared = new List<BatchResultPrepared>();
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < request.Outputs.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var output = request.Outputs[index];
                var sourceIndex = session.IsPanorama ? 0 : output.SourceIndex;
                if (sourceIndex < 0 || sourceIndex >= session.Sources.Length)
                    throw new IOException("Ungültige Ergebnis-Zuordnung.");
                var source = session.Sources[sourceIndex];
                var result = new FileInfo(output.Path);
                if (!result.Exists || result.Length != output.Size || result.LastWriteTimeUtc != output.ModifiedUtc)
                    throw new IOException("External batch result changed after confirmation.");
                if (session.Sources.Any(original => string.Equals(original, output.Path, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("Ein Ausgangsbild darf nicht als Panoramaergebnis übernommen werden.");
                if (session.IsPanorama && Array.FindIndex(session.Inputs, input =>
                    string.Equals(input, output.Path, StringComparison.OrdinalIgnoreCase)) is int inputIndex &&
                    inputIndex >= 0 && (session.InputHashes is null ||
                    WriteHash(output.Path) == session.InputHashes[inputIndex]))
                    throw new IOException("Unveränderte Arbeitskopie ist kein Panoramaergebnis.");
                var effectivePath = request.PanoramaSteps?.LastOrDefault(step => step.Kind == "external")?.ExternalPath ?? output.Path;
                var staged = Path.Combine(directory, "batch-" + session.Id.ToString("N") + "-" +
                    index + Path.GetExtension(effectivePath).ToLowerInvariant());
                if (File.Exists(staged)) File.Delete(staged);
                if (request.PanoramaSteps is { Length: > 0 } steps)
                    staged = JpegCropWriter.MaterializeWorkingImage(output.Path, directory,
                        Path.GetFileNameWithoutExtension(staged), steps, token);
                else ExternalEditTransaction.CopyAtomic(output.Path, staged, false, token);
                if (RawImageSource.IsRawPath(staged))
                {
                    if (session.IsPanorama) throw new IOException("Invalid panorama result format.");
                    ExternalEditTransaction.ValidateExternalRawResult(staged, token);
                }
                else
                {
                    EditableImageFormats.ValidateStillImage(staged);
                    ExternalResultMetadata.CopyAll(source, staged, token);
                }
                if (!RawImageSource.IsPsdPath(staged))
                    ExifDateMetadata.Preserve(source, staged, token);
                if (session.IsPanorama)
                {
                    if (session.Tags.Length > 0)
                    {
                        using var writer = new ExifToolKeywordWriter.Session();
                        writer.Write(staged, session.Tags, token);
                    }
                    if (session.Latitude is double lat && session.Longitude is double lon)
                    {
                        using var writer = new ExifToolKeywordWriter.Session();
                        writer.WriteGps(staged, lat, lon, token);
                    }
                }
                var stem = Path.GetFileNameWithoutExtension(source);
                if (session.IsPanorama) stem += "-" + session.Inputs.Length + "px-Panorama";
                var desired = Path.Combine(Path.GetDirectoryName(source)!, stem + Path.GetExtension(staged));
                var rawTarget = planned ? request.RawTargets![index] : null;
                var target = rawTarget?.Target ?? (replace ? source : ExternalCopyNames.NextAvailable(desired, reserved));
                if (planned && ((session.IsPanorama && !Path.GetExtension(target).Equals(Path.GetExtension(staged), StringComparison.OrdinalIgnoreCase)) ||
                    (RawDevelopment.RequiresOutputLocation(session, new ExternalBatchOutput(output.SourceIndex, effectivePath)) &&
                     (RawImageSource.IsRawPath(target) || RawImageSource.IsRawPath(staged))) ||
                    FolderExclusionRules.IsAtOrBelow(target, session.Directory) ||
                    session.Sources.Contains(target, StringComparer.OrdinalIgnoreCase) ||
                    !reserved.Add(target)))
                    throw new IOException("Invalid RAW output destination.");
                reserved.Add(target);
                prepared.Add(new BatchResultPrepared(staged, target, WriteHash(staged),
                    File.GetCreationTimeUtc(source), output.ModifiedUtc,
                    replace ? session.InputHashes![sourceIndex] : rawTarget?.ExistingHash));
            }
            request = request with { Prepared = prepared.ToArray() };
            PersistWriteRecipe(key, request);
            return Task.CompletedTask;
        });
        for (var index = 0; index < request.Outputs.Length; index++)
        {
            var i = index;
            package.AddStep(token =>
            {
                var item = request.Prepared?[i] ?? throw new IOException("External batch receipt missing.");
                token.ThrowIfCancellationRequested();
                _scheduler.ReportProgress(key, UiLanguage.T("Externe Bearbeitung"), i,
                    request.Outputs.Length, item.Target);
                if (raw) Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
                using var ownWrite = OriginalFileMutationReceipts.Begin(item.Target);
                using (SourceFileLocks.Enter(item.Target, token))
                {
                    var presence = SourceFilePresence.Probe(item.Target);
                    if (presence != FilePresence.Present || WriteHash(item.Target) != item.Hash)
                    {
                        if (WriteHash(item.Staged) != item.Hash)
                            throw new IOException("Staged external batch result changed.");
                        var overwrite = replace || planned && item.OriginalHash is not null;
                        if (overwrite)
                        {
                            if (presence != FilePresence.Present || WriteHash(item.Target) != item.OriginalHash)
                                throw new IOException("Ein Original wurde seit Beginn der externen Bearbeitung verändert.");
                            new UndoHistoryService(UndoOptions.Load()).CaptureBeforeSave(item.Target, token);
                        }
                        else if (presence != FilePresence.ConfirmedMissing)
                            throw new IOException("External result target is not confirmed free.");
                        ExternalEditTransaction.CopyAtomic(item.Staged, item.Target,
                            overwrite, token, creationUtc: item.CreatedUtc, modifiedUtc: item.ModifiedUtc);
                    }
                }
                var owner = raw ? FolderExclusionRules.FindOwner(item.Target, _folderRepository.GetAll()) : null;
                var indexResult = !raw || owner is not null &&
                    !FolderExclusionRules.IsExcluded(Path.GetDirectoryName(item.Target)!,
                        _folderRepository.GetExcludedPaths(owner.Id), _folderRepository.GetIncludedPaths(owner.Id));
                if (indexResult)
                    IndexAcceptedExternalResult(item.Target, token);
                // Only an accepted non-RAW publication creates provenance.
                // Panoramas use every input, never a RAW development edge.
                if (!RawImageSource.IsRawPath(item.Target) && (session.IsPanorama ||
                    RawDevelopment.RequiresOutputLocation(session,
                        new ExternalBatchOutput(request.Outputs[i].SourceIndex,item.Target))))
                {
                    var indices=session.IsPanorama ? Enumerable.Range(0,session.ImageIds.Length).ToArray()
                        : new[]{request.Outputs[i].SourceIndex};
                    var ids=indices.Select(index=>session.ImageIds[index]).ToArray();
                    var hashes=indices.Select(index=>session.InputHashes is { } sourceHashes &&
                        index<sourceHashes.Length ? sourceHashes[index] : null).ToArray();
                    new MediaDerivationRepository(_database).RecordPublication(key+":"+i,ids,hashes,
                        indexResult?CatalogImageIdAtPath(item.Target):null,item.Hash,
                        session.IsPanorama?MediaDerivationKind.Panorama:MediaDerivationKind.Raw,token);
                }
                var confirmed = new FileInfo(item.Target);
                ownWrite.Confirm(confirmed.Length, confirmed.LastWriteTimeUtc.Ticks);
                _scheduler.ReportProgress(key, UiLanguage.T("Externe Bearbeitung"), i + 1,
                    request.Outputs.Length, item.Target);
                return Task.CompletedTask;
            });
        }
        package.AddStep(token =>
        {
            token.ThrowIfCancellationRequested();
            PanoramaTransaction.Cleanup(session);
            return Task.CompletedTask;
        });
        return package;
    }

}
