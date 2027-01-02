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
        => DurablePackageJournal.OpenExisting(_database).HasSharedExternalWrites();

    private Task<DurablePackageRecord?> FindExternalSaveAsync(Guid id, bool batch)
        => Task.Run(() => DurablePackageJournal.OpenExisting(_database).Pending()
            .SingleOrDefault(row => batch
                ? row.Type == ExternalBatchCommitType &&
                  JsonSerializer.Deserialize<ExternalBatchCommitRecipe>(row.Payload) is { IndependentWorkspace: false } recipe &&
                  recipe.Session.Id == id
                : row.Type == ExternalCommitType &&
                  JsonSerializer.Deserialize<ExternalCommitRecipe>(row.Payload)?.Snapshot.Id == id));

    private void RetryExternalSave(DurablePackageRecord row)
    {
        if (row.State == "deferred") _scheduler.RetryDurableTask(row.Key);
        else if (row.State == "paused") _scheduler.ResumeDurableTask(row.Key);
        StatusText.Text = UiLanguage.T("Für dieses Bild ist ein Speicherauftrag noch nicht abgeschlossen. Bitte im Taskmanager prüfen.");
        _scheduler.NotifyTaskViewChanged();
    }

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
            var journal = DurablePackageJournal.OpenExisting(_database);
            var owned = await Task.Run(() => journal.Pending()
                .Where(row => row.Type == ExternalCommitType &&
                    JsonSerializer.Deserialize<ExternalCommitRecipe>(row.Payload)?.Snapshot.Id == sessionId)
                .ToArray());
            var affectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var publishedCandidates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in owned)
            {
                // Pause awaits the complete worker lifetime including the
                // journal continuation. A deferred retry cannot race cleanup.
                if (row.State != "paused")
                    await _scheduler.PauseDurableTaskAsync(row.Key);
                var recipe = ReadWriteRecipe<ExternalCommitRecipe>(row.Key);
                affectedPaths.Add(recipe.Snapshot.OriginalPath);
                if (recipe.Target is string target)
                {
                    affectedPaths.Add(target);
                    if (recipe.CandidateHash is string hash) publishedCandidates[target] = hash;
                }
                await _scheduler.DeleteDurableTaskAsync(row.Key);
            }
            if (await Task.Run(() => journal.Pending().Any(row => row.Type == ExternalCommitType &&
                JsonSerializer.Deserialize<ExternalCommitRecipe>(row.Payload)?.Snapshot.Id == sessionId)))
                return false;
            // The unaccepted exchange is local-only. Its transaction gate,
            // not an unrelated NAS scan or catalog job, serializes cleanup.
            var discarded = await Task.Run(() =>
            {
                var session = ExternalEditTransaction.FindPending();
                if (session is null) return true;
                if (session.Id != sessionId) return false;
                // Only a previously accepted publication can have changed
                // an original. Ordinary Cancel must not rescan or refresh it.
                if (session.Finalizing is not null)
                {
                    affectedPaths.Add(session.OriginalPath);
                    if (session.FinalTarget is string target) affectedPaths.Add(target);
                }
                ExternalEditTransaction.Commit(session, null, ExternalEditDecision.Cancel);
                return true;
            });
            if (!discarded) return false;
            if (_externalEditReview is { } review && review.Snapshot.Id == sessionId)
            {
                var original = review.Combined && _photoEditSession?.ImageId == review.ImageId
                    ? _photoEditSession.Original
                    : review.ResultPath is null && _viewerHasOriginal && _viewerImageInfo?.Id == review.ImageId
                        ? PhotoViewerImage.Source as System.Windows.Media.Imaging.BitmapSource : null;
                ClearExternalReviewPresentation(review);
                _cropSavePending = false;
                if (returnToGallery && _viewerOpen) ClosePhotoViewer();
                else RestoreViewerAfterExternalDiscard(review.ImageId, original, affectedPaths.Count != 0);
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
                        {
                            // A canceled writer may already have published its verified result.
                            // Reconcile that revision as an edit, not an external replacement.
                            bool publishedEdit = publishedCandidates.TryGetValue(path, out var hash) &&
                                WriteHash(path) == hash;
                            _folderScanner.ScanFile(root, path, cancellationToken: token,
                                forceExifRefresh: publishedEdit, forceContentRefresh: publishedEdit,
                                imageEditPublication: publishedEdit);
                        }
                        return true;
                    }, workKind: SchedulerWorkKind.Catalog);
            if (affectedPaths.Count != 0)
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
        string? ChosenTarget = null, string? ExistingTargetHash = null,
        bool IndependentWorkspace = false, string? AiModel = null, string? AiPrompt = null,string? AiPromptTitle=null,bool AiSourceFormatCopy=false,int AiSeriesIndex=0,int AiSeriesCount=0);

    private SchedulerTaskPackage BuildExternalCommitPackage(string key, string payload)
    {
        var request = JsonSerializer.Deserialize<ExternalCommitRecipe>(payload)
            ?? throw new InvalidDataException("Invalid external edit recipe.");
        var package = new SchedulerTaskPackage(key);
        package.AddStep(token =>
        {
            token.ThrowIfCancellationRequested();
            if(request.Snapshot.GeneratedImage)
                RequireEarlierImageFileOperations(key,request.ChosenTarget??request.Target
                    ??throw new IOException("Zielname für neues KI-Bild fehlt."));
            else
                RequireEarlierImageFileOperations(key,request.Snapshot.OriginalPath,
                    request.ChosenTarget??request.Target??request.Snapshot.OriginalPath);
            _scheduler.ReportProgress(key, UiLanguage.T("Externe Bearbeitung"), request.AiSeriesIndex, request.AiSeriesCount>0?request.AiSeriesCount:100,
                request.Snapshot.OriginalPath);
            if (request.Target is { } published && request.CandidateHash is { } hash &&
                SourceFilePresence.Probe(published) == FilePresence.Present &&
                WriteHash(published) == hash)
            {
                if(request.IndependentWorkspace)ExternalEditTransaction.CleanupAcceptedResult(request.Snapshot);
                else ExternalEditTransaction.FinishPublished(request.Snapshot);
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
                // Persist the actual converted candidate path before its hash is
                // accepted. A resumed write must publish those exact bytes.
                if(request.CandidateHash is null)
                {
                    var converted=ExternalEditTransaction.PrepareSaveFormat(request.Snapshot,
                        request.StagedPath!,request.Decision,token,request.AiSourceFormatCopy);
                    if(!string.Equals(converted,request.StagedPath,StringComparison.OrdinalIgnoreCase))
                    {
                        request=request with{StagedPath=converted};
                        PersistWriteRecipe(key,request);
                    }
                }
                void BeforePublish(string target,string candidate)
                {
                    if (request.Target is not null &&
                        (!string.Equals(request.Target,target,StringComparison.OrdinalIgnoreCase)||
                         request.CandidateHash!=candidate))
                        throw new IOException("External result target or candidate changed during recovery.");
                    request=request with {Target=target,CandidateHash=candidate};
                    PersistWriteRecipe(key,request);
                }
                void Progress(long done,long total)=>_scheduler.ReportProgress(key,
                    UiLanguage.T("Externe Bearbeitung"),request.AiSeriesCount>0?request.AiSeriesIndex:total<=0?100:(int)(done*100/total),request.AiSeriesCount>0?request.AiSeriesCount:100,
                    request.Snapshot.OriginalPath);
                string? committed;
                if(request.IndependentWorkspace)
                {
                    // Once the candidate hash is journaled, retries must
                    // publish those same bytes, not redo metadata or edits.
                    if(request.CandidateHash is { } expected&&WriteHash(request.StagedPath)!=expected)
                        throw new IOException("Accepted external candidate changed.");
                    var snapshot=request.Target is null?request.Snapshot:
                        request.Snapshot with {Finalizing=request.Decision,FinalTarget=request.Target};
                    committed=ExternalEditTransaction.CommitAcceptedResult(snapshot,request.StagedPath,
                        request.Decision,token,Progress,BeforePublish,request.ChosenTarget,request.ExistingTargetHash);
                }
                else committed=ExternalEditTransaction.Commit(request.Snapshot,request.StagedPath,
                    request.Decision,token,Progress,beforePublish:BeforePublish,
                    chosenTarget:request.ChosenTarget,existingTargetHash:request.ExistingTargetHash);
                if (committed is null || request.Target is null)
                    throw new IOException("External edit did not publish its accepted result.");
            }
            _scheduler.ReportProgress(key, UiLanguage.T("Externe Bearbeitung"), request.AiSeriesCount>0?request.AiSeriesIndex+1:100, request.AiSeriesCount>0?request.AiSeriesCount:100,
                request.Target);
            return Task.CompletedTask;
        });
        package.AddStep(token =>
        {
            if (request.Target is not { } target)
                throw new IOException("External result receipt is incomplete.");
            var publishedId=IndexAcceptedExternalResult(target, token);
            // The physical result, its thumbnails and catalog are committed
            // here. Publish without a second scan or a global gallery reload.
            PublishCommittedGalleryImage(_activeBrowseTier,publishedId,null,
                copySourceId:!request.Snapshot.GeneratedImage&&publishedId!=request.ImageId?request.ImageId:null);
            return Task.CompletedTask;
        });
        return package;
    }

    private long IndexAcceptedExternalResult(string path, CancellationToken token)
    {
        var root = FolderExclusionRules.FindOwner(path, _folderRepository.GetAll())
            ?? throw new IOException("Ausgabeverzeichnis nicht im Katalog: " + path);
        // ScanFile already hashes, decodes and commits every configured tier.
        // Force content refresh for an overwritten result with equal stamps.
        // Never invalidate and then decode/pack the same image a second time.
        var result = _folderScanner.ScanFile(root, path,
            cancellationToken: token, publishCatalogChange: false, forceExifRefresh: true,
            forceContentRefresh:true, imageEditPublication:true);
        if (result.Failed > 0 || result.ImageFilesSeen == 0 ||
            CatalogImageIdAtPath(path) is not long imageId)
            throw new IOException("Gespeichert, aber Katalogisierung fehlgeschlagen: " + path);
        return imageId;
    }

    private async Task ObserveRecoveredExternalWriteAsync(Task task, string key)
    {
        try
        {
            await task;
            if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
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
                var request = ReadWriteRecipe<ExternalBatchCommitRecipe>(key);
                // The recovered receipt may belong to a retired session.
                // A continuing RAW publication never owns the live session's lifetime.
                if (!request.KeepSessionOpen && _panoramaSession?.Id == request.Session.Id)
                {
                    _externalBatchReview = null;
                    _panoramaSession = null;
                    ReleasePanoramaEditorProcess();
                }
            }
            // Completion of a retired receipt must not release the lease
            // of a newer interactive session.
            if (_externalEditReview is null && _panoramaSession is null &&
                !_externalEditLaunchPending && !_panoramaLaunchPending)
                ResumeSchedulerAfterExternalEdit();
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
        PhotoEditStep[]? PanoramaSteps = null,
        BatchResultInput[]? ConfirmedOutputs = null,
        string? RetainedDirectory = null, bool KeepSessionOpen = false, bool MultiplePanoramas = false,
        bool IndependentWorkspace = false);

    private static void VerifyBatchOutput(BatchResultInput output)
    {
        var file=new FileInfo(output.Path);
        if(!file.Exists||file.Length!=output.Size||file.LastWriteTimeUtc!=output.ModifiedUtc)
            throw new IOException("External batch result changed after confirmation.");
    }

    // Claim a verified RAW export before admission, outside the shared
    // flat workspace. A failed immutable write cannot lock the next editor.
    // The existing durable recipe, not a second scheduler, owns this folder.
    private static (PanoramaSession Session,BatchResultInput[] Outputs,PhotoEditStep[] Steps)
        ClaimBatchPublication(PanoramaSession session,BatchResultInput[] outputs,PhotoEditStep[] steps,string key)
    {
        var directory=Path.Combine(Path.GetDirectoryName(ExternalEditTransaction.DirectoryPath)!,
            "ExternalEditRecovery","raw-job-"+key[(key.LastIndexOf(':')+1)..]);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory,PanoramaTransaction.BatchMarker),session.Id.ToString("N"));
        var claimed=new List<BatchResultInput>();
        try
        {
            var privateSession=session with {Directory=directory};
            var mappedSteps=steps.Select(step=>
            {
                if(step.Kind!="external"||step.ExternalPath is not { } path)return step;
                var oldHistory=PanoramaTransaction.ResultHistoryDirectory(session);
                if(!FolderExclusionRules.IsAtOrBelow(path,oldHistory))
                    throw new InvalidDataException("Invalid panorama history path.");
                var target=Path.Combine(PanoramaTransaction.ResultHistoryDirectory(privateSession),
                    Path.GetRelativePath(oldHistory,path));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if(!File.Exists(target))
                    FolderTreeCopyService.CopyVerifiedFile(path,target,key,CancellationToken.None);
                return step with {ExternalPath=target};
            }).ToArray();
            foreach(var output in outputs)
            {
                var target=Path.Combine(directory,Path.GetFileName(output.Path));
                using var lease=File.Open(output.Path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
                VerifyBatchOutput(output);
                ServerSideFileMover.Move(output.Path,target,cancellationToken:CancellationToken.None);
                var moved=new FileInfo(target);
                claimed.Add(output with {Path=target,Size=moved.Length,ModifiedUtc=moved.LastWriteTimeUtc});
            }
            return (privateSession,claimed.ToArray(),mappedSteps);
        }
        catch
        {
            RestoreUnadmittedBatchPublication(session,outputs,session with {Directory=directory});
            throw;
        }
    }

    private static void RestoreUnadmittedBatchPublication(PanoramaSession original,
        IReadOnlyList<BatchResultInput> outputs,PanoramaSession claimed)
    {
        // Never overwrite an export that arrived meanwhile. Leave such
        // bytes in the durable recovery directory, not in a disposable root.
        foreach(var output in outputs)
        {
            var staged=Path.Combine(claimed.Directory,Path.GetFileName(output.Path));
            if(!File.Exists(staged))continue;
            try
            {
                if(!File.Exists(output.Path))
                    ServerSideFileMover.Move(staged,output.Path,cancellationToken:CancellationToken.None);
            }
            catch(Exception ex){PCasaDiagnostics.Write("ExternalBatch.ClaimRollback",ex);}
        }
        var history=Path.Combine(claimed.Directory,".pcasa-internal");
        if(Directory.Exists(history))Directory.Delete(history,true);
        var marker=Path.Combine(claimed.Directory,PanoramaTransaction.BatchMarker);
        if(Directory.Exists(claimed.Directory)&&Directory.EnumerateFiles(claimed.Directory)
            .All(path=>string.Equals(path,marker,StringComparison.OrdinalIgnoreCase)))
        {
            if(File.Exists(marker))File.Delete(marker);
            Directory.Delete(claimed.Directory);
        }
        else PCasaDiagnostics.WriteMessage("ExternalBatch.ClaimRecovery",
            $"Session={original.Id}; Retained={claimed.Directory}");
    }

    private HashSet<string> PendingRawPublicationTargets()
    {
        return DurablePackageJournal.OpenExisting(_database).Pending()
            .Where(row => row.Type == ExternalBatchCommitType)
            .Select(row => JsonSerializer.Deserialize<ExternalBatchCommitRecipe>(row.Payload))
            .Where(recipe => recipe is { IndependentWorkspace: true })
            .SelectMany(recipe => recipe!.RawTargets ?? [])
            .Select(target => target.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // Upgrade repair for the concrete old failure: a changed RAW export
    // for which no result was ever claimed or published. The stale receipt
    // cannot succeed; preserve all actual exports before retiring it.
    private void RetireUnclaimedLegacyRawFailures()
    {
        var journal=DurablePackageJournal.OpenExisting(_database);
        var pending=journal.Pending();
        foreach(var row in pending.Where(row=>row.Type==ExternalBatchCommitType&&
            row.State=="deferred"&&row.CompletedSteps<=1))
        {
            try
            {
                var recipe=JsonSerializer.Deserialize<ExternalBatchCommitRecipe>(row.Payload);
                if(recipe is null||!recipe.KeepSessionOpen||recipe.IndependentWorkspace||
                    !RawDevelopment.IsSession(recipe.Session)||recipe.Prepared is not { } prepared||
                    prepared.Any(item=>!string.IsNullOrEmpty(item.Hash)||File.Exists(item.Staged))||
                    pending.Any(other=>other.Key!=row.Key&&other.Type==ExternalBatchCommitType&&
                        JsonSerializer.Deserialize<ExternalBatchCommitRecipe>(other.Payload)?.Session.Id==recipe.Session.Id))
                    continue;
                bool changed=recipe.Outputs.Any(output=>
                {
                    var file=new FileInfo(output.Path);
                    return !file.Exists||file.Length!=output.Size||file.LastWriteTimeUtc!=output.ModifiedUtc;
                });
                if(!changed)continue;
                var marker=Path.Combine(recipe.Session.Directory,PanoramaTransaction.BatchMarker);
                if(!File.Exists(marker)||!string.Equals(File.ReadAllText(marker),
                    recipe.Session.Id.ToString("N"),StringComparison.OrdinalIgnoreCase))continue;
                var retained=PanoramaTransaction.CleanupAcceptedBatch(recipe.Session,[],
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),CancellationToken.None);
                if(File.Exists(Path.Combine(recipe.Session.Directory,PanoramaTransaction.BatchMarker)))continue;
                if(journal.Cancel(row.Key))
                    PCasaDiagnostics.WriteMessage("ExternalBatch.LegacyStaleReceipt",
                        $"Key={row.Key}; Retained={retained??"(none)"}");
            }
            catch(Exception ex){PCasaDiagnostics.Write("ExternalBatch.LegacyRecovery",ex);}
        }
    }

    private SchedulerTaskPackage BuildExternalBatchCommitPackage(string key, string payload)
    {
        var request = JsonSerializer.Deserialize<ExternalBatchCommitRecipe>(payload)
            ?? throw new InvalidDataException("Invalid external batch recipe.");
        var session = request.Session;
        var replace = request.Decision == ExternalEditDecision.Save;
        if (request.KeepSessionOpen && (!RawDevelopment.IsSession(session) || replace))
            throw new InvalidDataException("Invalid continuing RAW publication.");
        var planned = request.RawTargets is not null;
        var raw = planned && request.Outputs.Any(output =>
            RawDevelopment.RequiresOutputLocation(session, new ExternalBatchOutput(output.SourceIndex,
                session.IsPanorama ? request.PanoramaSteps?.LastOrDefault(step => step.Kind == "external")?.ExternalPath ?? output.Path : output.Path)));
        if (planned && (replace || request.RawTargets!.Length != request.Outputs.Length ||
            request.RawTargets.Where((target, index) => target.OutputIndex != index).Any()))
            throw new InvalidDataException("Invalid RAW output plan.");
        if (request.Outputs.Length == 0 || session.IsPanorama && replace ||
            replace && !PanoramaTransaction.CanSaveMultiple(session,
                request.Outputs.Select(item => new ExternalBatchOutput(item.SourceIndex, item.Path)).ToArray()))
            throw new InvalidDataException("Invalid external batch result mapping.");
        if (request.PanoramaSteps is { Length: > 0 } && (!session.IsPanorama || request.Outputs.Length != 1 || request.MultiplePanoramas || replace ||
            request.PanoramaSteps.Any(step => step.Kind == "external" &&
                (step.ExternalPath is not { } path ||
                 !FolderExclusionRules.IsAtOrBelow(path, PanoramaTransaction.ResultHistoryDirectory(session)) ||
                 session.Sources.Contains(path, StringComparer.OrdinalIgnoreCase)))))
            throw new InvalidDataException("Invalid panorama edit recipe.");
        var package = new SchedulerTaskPackage(key);
        // Keep the original N+2 step shape: existing accepted v1 jobs have
        // either a complete Prepared array or have not checkpointed step 0.
        // New jobs persist the full target plan, with empty Hash until each
        // individual output has been claimed and metadata finalized.
        package.AddStep(token =>
        {
            if(request.Prepared is not null)return Task.CompletedTask;
            if(replace&&(session.InputHashes is not { } hashes||hashes.Length!=session.Sources.Length))
                throw new IOException("Die ursprüngliche Sitzungsidentität fehlt.");
            var directory=Path.Combine(session.Directory,".pcasa-internal");
            Directory.CreateDirectory(directory);
            var reserved=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var prepared=new List<BatchResultPrepared>();
            var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for(var index=0;index<request.Outputs.Length;index++)
            {
                token.ThrowIfCancellationRequested();
                var output=request.Outputs[index];
                var sourceIndex=session.IsPanorama?0:output.SourceIndex;
                if(sourceIndex<0||sourceIndex>=session.Sources.Length)
                    throw new IOException("Ungültige Ergebnis-Zuordnung.");
                var source=session.Sources[sourceIndex];
                if(!string.Equals(Path.GetDirectoryName(Path.GetFullPath(output.Path)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(session.Directory)),StringComparison.OrdinalIgnoreCase)||
                    session.Sources.Contains(output.Path,StringComparer.OrdinalIgnoreCase)||
                    !paths.Add(output.Path))
                    throw new IOException("Invalid external batch output path.");
                var effectivePath=request.PanoramaSteps?.LastOrDefault(step=>step.Kind=="external")?.ExternalPath??output.Path;
                // A continuing RAW session can admit multiple publications. Each durable
                // recipe owns its own staging names, while existing v1 receipts retain theirs.
                var stagingIdentity = request.KeepSessionOpen ? key[(key.LastIndexOf(':') + 1)..] : session.Id.ToString("N");
                var staged=Path.Combine(directory,"accepted-"+stagingIdentity+"-"+
                    index+Path.GetExtension(effectivePath).ToLowerInvariant());
                var stem=Path.GetFileNameWithoutExtension(source);
                if(session.IsPanorama)stem=PanoramaTransaction.ResultStem(session,output.Path,
                    request.MultiplePanoramas || request.Outputs.Length > 1 ? null : session.Inputs.Length);
                var desired=Path.Combine(Path.GetDirectoryName(source)!,stem+Path.GetExtension(staged));
                var rawTarget=planned?request.RawTargets![index]:null;
                bool explicitCopySuffix = !session.IsPanorama &&
                    !RawDevelopment.RequiresOutputLocation(session,new ExternalBatchOutput(output.SourceIndex,effectivePath));
                var target=rawTarget?.Target??(replace?source:
                    ExternalCopyNames.NextAvailable(desired,reserved,requireCopySuffix:explicitCopySuffix));
                if(planned&&((session.IsPanorama&&!Path.GetExtension(target).Equals(Path.GetExtension(staged),StringComparison.OrdinalIgnoreCase))||
                    (RawDevelopment.RequiresOutputLocation(session,new ExternalBatchOutput(output.SourceIndex,effectivePath))&&
                     (RawImageSource.IsRawPath(target)||RawImageSource.IsRawPath(staged)))||
                    FolderExclusionRules.IsAtOrBelow(target,session.Directory)||
                    session.Sources.Contains(target,StringComparer.OrdinalIgnoreCase)))
                    throw new IOException("Invalid RAW output destination.");
                if(!reserved.Add(target))throw new IOException("Duplicate external batch target.");
                prepared.Add(new BatchResultPrepared(staged,target,"",DateTime.MinValue,
                    output.ModifiedUtc,replace?session.InputHashes![sourceIndex]:rawTarget?.ExistingHash));
            }
            var next=request with {Prepared=prepared.ToArray()};
            PersistWriteRecipe(key,next);
            request=next;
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
                var clock=System.Diagnostics.Stopwatch.StartNew();
                var output=request.Outputs[i];
                var sourceIndex=session.IsPanorama?0:output.SourceIndex;
                var source=session.Sources[sourceIndex];
                var unknownPanoramaSources=session.IsPanorama &&
                    (request.MultiplePanoramas || request.Outputs.Length>1);
                var isDerivation=!RawImageSource.IsRawPath(item.Target) && (session.IsPanorama ||
                    RawDevelopment.RequiresOutputLocation(session,new ExternalBatchOutput(output.SourceIndex,item.Target)));
                var derivationIndices=!isDerivation||unknownPanoramaSources?Array.Empty<int>():
                    session.IsPanorama?Enumerable.Range(0,session.ImageIds.Length).ToArray():new[]{output.SourceIndex};
                var derivationSources=derivationIndices.Select(index=>session.ImageIds[index]).ToArray();
                var derivationHashes=derivationIndices.Select(index=>session.InputHashes is { } h && index<h.Length?h[index]:null).ToArray();
                long claimMs=0,metadataMs=0,hashMs=0;
                if(string.IsNullOrEmpty(item.Hash))
                {
                    if(replace&&WriteHash(source)!=item.OriginalHash)
                        throw new IOException("Ein Original wurde seit Beginn der externen Bearbeitung verändert.");
                    // Only panorama cursors with accepted internal edits
                    // require rendering a new file from immutable history.
                    // Ordinary batch outputs are moved into private staging.
                    if(request.PanoramaSteps is {Length:>0} steps)
                    {
                        VerifyBatchOutput(output);
                        if(File.Exists(item.Staged))File.Delete(item.Staged);
                        var materialized=JpegCropWriter.MaterializeWorkingImage(output.Path,
                            Path.GetDirectoryName(item.Staged)!,Path.GetFileNameWithoutExtension(item.Staged),steps,token);
                        if(!string.Equals(materialized,item.Staged,StringComparison.OrdinalIgnoreCase))
                            throw new IOException("Unexpected panorama render path.");
                    }
                    else if(!File.Exists(item.Staged))
                    {
                        // Reject a writer that has not closed the export.
                        // Sharing DELETE permits our atomic rename but no
                        // other writer can modify the accepted bytes.
                        using var lease=File.Open(output.Path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
                        VerifyBatchOutput(output);
                        if(session.IsPanorama&&Array.FindIndex(session.Inputs,input=>
                            string.Equals(input,output.Path,StringComparison.OrdinalIgnoreCase)) is int inputIndex&&inputIndex>=0&&
                            (session.InputHashes is null||WriteHash(output.Path)==session.InputHashes[inputIndex]))
                            throw new IOException("Unveränderte Arbeitskopie ist kein Panoramaergebnis.");
                        ServerSideFileMover.Move(output.Path,item.Staged,cancellationToken:token);
                    }
                    // If the process stopped after the rename, the durable
                    // plan still owns this exact private path. Never delete
                    // the sole accepted result in order to recreate it.
                    claimMs=clock.ElapsedMilliseconds;
                    // Multiple output files do not establish which originals formed each panorama.
                    // Preserve their own metadata instead of attributing the first source or batch GPS.
                    var createdUtc=File.GetCreationTimeUtc(unknownPanoramaSources ? item.Staged : source);
                    if (unknownPanoramaSources)
                        EditableImageFormats.ValidateStillImage(item.Staged);
                    else using(SourceFileLocks.Enter(source,token))
                    {
                        if(RawImageSource.IsRawPath(item.Staged))
                        {
                            if(session.IsPanorama)throw new IOException("Invalid panorama result format.");
                            ExternalEditTransaction.ValidateExternalRawResult(item.Staged,token);
                            ExifDateMetadata.Preserve(source,item.Staged,token);
                            ExifToolKeywordWriter.PreserveImageKeywords(source,item.Staged,token,verifyOnly:true);
                        }
                        else
                        {
                            EditableImageFormats.ValidateStillImage(item.Staged);
                            ExternalResultMetadata.CopyAll(source,item.Staged,token,
                                preserveProtectedDates:!RawImageSource.IsPsdPath(item.Staged));
                        }
                        if(session.IsPanorama)
                        {
                            if(session.Tags.Length>0)
                            {
                                using var writer=new ExifToolKeywordWriter.Session();
                                writer.Write(item.Staged,session.Tags,token);
                            }
                            if(session.Latitude is double lat&&session.Longitude is double lon)
                            {
                                using var writer=new ExifToolKeywordWriter.Session();
                                writer.WriteGps(item.Staged,lat,lon,token);
                            }
                        }
                    }
                    if(isDerivation)
                        StampPortablePublication(item.Staged,session.IsPanorama,derivationSources,
                            derivationIndices.Select(index=>session.Sources[index]).ToArray(),derivationHashes,token);
                    metadataMs=clock.ElapsedMilliseconds-claimMs;
                    item=item with {Hash=WriteHash(item.Staged),CreatedUtc=createdUtc};
                    hashMs=clock.ElapsedMilliseconds-claimMs-metadataMs;
                    var receipts=request.Prepared!.ToArray();
                    receipts[i]=item;
                    var next=request with {Prepared=receipts};
                    PersistWriteRecipe(key,next);
                    request=next;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
                var publishStart=clock.ElapsedMilliseconds;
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
                        // Same-volume publication is the existing central
                        // rename; cross-volume transfer is its verified fallback.
                        File.SetCreationTimeUtc(item.Staged,overwrite?File.GetCreationTimeUtc(item.Target):item.CreatedUtc);
                        File.SetLastWriteTimeUtc(item.Staged,overwrite?SourceRevisionPolicy.NextWriteTime(File.GetLastWriteTimeUtc(item.Target)):DateTime.UtcNow);
                        ServerSideFileMover.Move(item.Staged,item.Target,overwrite,
                            cancellationToken:token,deferOnSharingViolation:true);
                    }
                    if(WriteHash(item.Target)!=item.Hash)
                        throw new IOException("External result publication could not be verified.");
                }
                var publishMs=clock.ElapsedMilliseconds-publishStart;
                var indexStart=clock.ElapsedMilliseconds;
                var owner = raw ? FolderExclusionRules.FindOwner(item.Target, _folderRepository.GetAll()) : null;
                var indexResult = !raw || owner is not null &&
                    !FolderExclusionRules.IsExcluded(Path.GetDirectoryName(item.Target)!,
                        _folderRepository.GetExcludedPaths(owner.Id), _folderRepository.GetIncludedPaths(owner.Id));
                long? resultId=indexResult?IndexAcceptedExternalResult(item.Target,token):null;
                var indexMs=clock.ElapsedMilliseconds-indexStart;
                var confirmed = new FileInfo(item.Target);
                ownWrite.Confirm(confirmed.Length, confirmed.LastWriteTimeUtc.Ticks);
                // Same foreground commit publication as manual file moves.
                // Includes the new provenance flags, without a folder scan.
                if(resultId is long publishedId)
                    PublishCommittedGalleryImage(_activeBrowseTier,publishedId,null,derivationSourceIds:derivationSources);
                PCasaDiagnostics.WriteMessage("ExternalBatch.FileTiming",
                    $"Session={session.Id}; File={i+1}/{request.Outputs.Length}; ClaimMs={claimMs}; MetadataMs={metadataMs}; HashMs={hashMs}; PublishMs={publishMs}; IndexMs={indexMs}; TotalMs={clock.ElapsedMilliseconds}; Target={item.Target}");
                _scheduler.ReportProgress(key, UiLanguage.T("Externe Bearbeitung"), i + 1,
                    request.Outputs.Length, item.Target);
                return Task.CompletedTask;
            });
        }
        package.AddStep(token =>
        {
            token.ThrowIfCancellationRequested();
            // A live RAW session stays open after publication. A replay in
            // another process has no live session to own that workspace.
            if (request.IndependentWorkspace)
            {
                PanoramaTransaction.Cleanup(session);
                if(Directory.Exists(session.Directory)&&!Directory.EnumerateFileSystemEntries(session.Directory).Any())
                    Directory.Delete(session.Directory);
                return Task.CompletedTask;
            }
            if (request.KeepSessionOpen && Volatile.Read(ref _panoramaSession)?.Id == session.Id)
                return Task.CompletedTask;
            if(request.ConfirmedOutputs is { } confirmed)
            {
                var retained=PanoramaTransaction.CleanupAcceptedBatch(session,
                    confirmed.Select(item=>new RawOutputSnapshot(item.SourceIndex,item.Path,item.Size,item.ModifiedUtc)).ToArray(),
                    request.Outputs.Select(item=>item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase),token);
                if(retained is not null)
                {
                    var next=request with {RetainedDirectory=retained};
                    PersistWriteRecipe(key,next);
                    request=next;
                }
            }
            else PanoramaTransaction.Cleanup(session);
            return Task.CompletedTask;
        });
        return package;
    }

}

