using System.Text.Json;
using PCasa.App.Data;

namespace PCasa.App.Services;

// The model adapter must validate source identity against the ticket while
// the source is locked, and fingerprint upright pixels, not file metadata.
public sealed record FaceInferenceResult(string ModelKey, byte[] PixelFingerprint,
    IReadOnlyList<FaceCatalogRepository.Observation> Observations);

// The adapter distinguishes per-source I/O/decode failures from model
// failures. Only the former may be isolated and retried per image.
public sealed class FaceSourceException(string message,Exception inner)
    : IOException(message,inner);

public interface IFaceInference
{
    // Synchronous by design: source leases use a thread-affine Monitor.
    FaceInferenceResult Analyze(
        FaceCatalogRepository.AnalysisTicket source, CancellationToken token);

    // Production adapters retain their read lease through publication.
    // A stale source returns false and remains pending for catalog refresh.
    bool AnalyzeAndPublish(FaceCatalogRepository.AnalysisTicket source,
        Func<FaceInferenceResult,bool> publish,CancellationToken token)
        => publish(Analyze(source,token));
}

// One reconstructable recipe per admitted scope; no persistent per-image
// jobs and no additional executor. Catalog receipts are the durable cursor.
public sealed class FaceAnalysisScheduler
{
    public const string RecipeType = "face-analysis-v1";
    private const int PageSize = 64;
    private readonly PCasaScheduler _scheduler;
    private readonly FaceCatalogRepository _catalog;
    private readonly IFaceInference _inference;
    private readonly Action<long,CancellationToken>? _previews;
    private readonly object _admission = new();
    private readonly bool _selectedOnly;
    private readonly Action<CancellationToken>? _finishSelected;

    public sealed record Recipe(string? Directory, bool Recursive,
        long PolicyRevision, bool Manual,long[]? Images=null,string? RequestedUtc=null,bool AllowDisabledFolder=false,bool OwnedResults=false);

    public FaceAnalysisScheduler(PCasaScheduler scheduler,
        FaceCatalogRepository catalog, IFaceInference inference,Action<long,CancellationToken>? previews=null,bool selectedOnly=false,Action<CancellationToken>? finishSelected=null)
    {
        _scheduler = scheduler;
        _catalog = catalog;
        _inference = inference;_previews=previews;_selectedOnly=selectedOnly;_finishSelected=finishSelected;
        scheduler.RegisterDurablePackageType(RecipeType, BuildPackage);
    }

    // Called by the host's existing manual/idle admission coordinator.
    // A manual request may overtake an idle recipe for the same directory.
    // The catalog receipts prevent duplicate inference of committed images.
    public Task EnqueueAsync(string? directory, bool recursive, bool manual,
        CancellationToken token = default,Action<string,Task>? accepted=null)
    {
        if(_selectedOnly)return Task.CompletedTask;
        if (manual && directory is null)
            throw new ArgumentException("Manual face analysis requires a directory.",nameof(directory));
        token.ThrowIfCancellationRequested();
        lock (_admission)
        {
            var policy = _catalog.ReadPolicy();
            if (!policy.HasEnabledRules ||
                (directory is not null && !(recursive
                    ? policy.HasEnabledAtOrBelow(directory) : policy.IsEnabled(directory))))
                return Task.CompletedTask;
            var recipe = new Recipe(directory is null ? null :
                FolderExclusionRules.Normalize(directory),recursive,policy.Revision,manual);
            var payload = JsonSerializer.Serialize(recipe);
            if (_scheduler.HasActiveDurablePackage(RecipeType,payload) ||
                (!manual && _scheduler.HasActiveDurablePackageType(RecipeType)))
                return Task.CompletedTask;
            // Do not create empty automatic journal entries on every idle
            // probe. Manual admission can explicitly retry failed sources.
            if(_catalog.Pending(0,1,recipe.Directory,recipe.Recursive,
                includeFailed:manual).Count==0)return Task.CompletedTask;
            var key = "face:analysis:" + Guid.NewGuid().ToString("N");
            var completion=_scheduler.EnqueueDurableRecipeAsync(key,RecipeType,payload,
                manual ? SchedulerPriority.ManualAction : SchedulerPriority.Idle,
                SchedulerWorkKind.CatalogScan,token);
            accepted?.Invoke(key,completion);
            return completion;
        }
    }

    // Capture only the explicitly selected image IDs. No folder scan,
    // destructive reset, or extra scheduler. Old results stay visible until
    // the replacement transaction succeeds.
    public Task EnqueueSelectedAsync(IReadOnlyCollection<long> imageIds,CancellationToken token=default,Action<string,Task>? accepted=null,bool allowDisabledFolder=false,string? requestedUtc=null)
    {
        token.ThrowIfCancellationRequested();
        lock(_admission)
        {
            allowDisabledFolder|=_selectedOnly;
            var policy=_catalog.ReadPolicy();
            if((!allowDisabledFolder&&!policy.HasEnabledRules)||imageIds.Count==0)return Task.CompletedTask;
            var requested=requestedUtc??DateTime.UtcNow.ToString("O");
            var ids=imageIds.Distinct().Order().ToArray();
            if(!_catalog.HasEligibleSelection(ids,token,allowDisabledFolder))return Task.CompletedTask;
            var recipe=new Recipe(null,false,policy.Revision,true,ids,requested,allowDisabledFolder,OwnedResults:true);
            var key="face:analysis:"+Guid.NewGuid().ToString("N");
            var completion=_scheduler.EnqueueDurableRecipeAsync(key,RecipeType,JsonSerializer.Serialize(recipe),
                SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan,token);
            accepted?.Invoke(key,completion);
            return completion;
        }
    }

    public void RetireDirectoryRecipes(LocalDatabase database)
    {
        if(!_selectedOnly)return;
        var journal=new DurablePackageJournal(database);
        foreach(var row in journal.Pending().Where(row=>row.Type==RecipeType))
        {
            try
            {
                var recipe=JsonSerializer.Deserialize<Recipe>(row.Payload);
                if(recipe is not null&&recipe.Images is null)journal.Cancel(row.Key);
            }
            catch(JsonException ex)
            {
                // Leave corrupt recipes visible to normal recovery diagnostics.
                PCasaDiagnostics.Write("Face.LegacyRecipe",ex);
            }
        }
        // Old independent grouping and preview sweeps have no manual
        // request identity. Only explicit selected analysis is recoverable.
        foreach(var row in journal.Pending().Where(row=>row.Type is "face-regroup-v1" or "face-preview-v2" or "face-preview-v3"))
            journal.Cancel(row.Key);
    }

    private SchedulerTaskPackage BuildPackage(string key,string payload)
    {
        var recipe = JsonSerializer.Deserialize<Recipe>(payload)
            ?? throw new InvalidDataException("Invalid face analysis recipe.");
        var package = new SchedulerTaskPackage(key);
        package.AddStep(token =>
        {
            Execute(key,recipe,token);
            return Task.CompletedTask;
        });
        return package;
    }

    private void Execute(string key,Recipe recipe,CancellationToken token)
    {
        if(recipe.Images is not null)
        {
            ExecuteSelected(key,_selectedOnly?recipe with {AllowDisabledFolder=true}:recipe,token);
            return;
        }
        // Defense in depth for any legacy directory recipe restored after
        // upgrade; a directory is no longer a request to analyze photos.
        if(_selectedOnly)return;
        long cursor=0;
        int processed=0;
        int failed=0,completed=0,detectedFaces=0,skipped=0;
        _scheduler.ReportProgress(key,"Gesichtserkennung",0,0,recipe.Directory);
        // Limit automatic work to one page per idle admission, leaving
        // opportunities for the existing continuous inventory review.
        // Manual P0 work covers the requested scope.
        while (true)
        {
            CheckYield(token);
            if (_catalog.ReadPolicy().Revision != recipe.PolicyRevision) return;
            var page = _catalog.Pending(cursor,PageSize,recipe.Directory,recipe.Recursive,
                includeFailed:recipe.Manual);
            if (page.Count==0) break;
            foreach (var ticket in page)
            {
                CheckYield(token);
                if (ticket.PolicyRevision != recipe.PolicyRevision) return;
                ProcessTicket(ticket,token,ref completed,ref detectedFaces,ref failed,ref skipped);
                cursor=ticket.ImageId;
                processed++;
                _scheduler.ReportProgress(key,"Gesichtserkennung",processed,
                    recipe.Manual?0:page.Count,ticket.LocalPath);
            }
            if(!recipe.Manual)break;
        }
        PCasaDiagnostics.WriteMessage("Face.AnalysisResult",$"{key}: attempted={processed}, committed={completed}, detectedFaces={detectedFaces}, sourceFailures={failed}, skipped={skipped}.");
    }

    private void ExecuteSelected(string key,Recipe recipe,CancellationToken token)
    {
        if(string.IsNullOrEmpty(recipe.RequestedUtc))throw new InvalidDataException("Missing manual analysis receipt.");
        var ids=recipe.Images!;
        var resetScopeJson=JsonSerializer.Serialize(ids);
        int processed=0,completed=0,detectedFaces=0,failed=0,skipped=0;
        _scheduler.ReportProgress(key,"Gesichtserkennung",0,ids.Length,null);
        foreach(var id in ids)
        {
            CheckYield(token);
            if(!_selectedOnly&&_catalog.ReadPolicy().Revision!=recipe.PolicyRevision)return;
            var ticket=_catalog.TryBegin(id,recipe.RequestedUtc,recipe.AllowDisabledFolder);
            if(ticket is not null&&(_selectedOnly||ticket.PolicyRevision==recipe.PolicyRevision))
            {
                if(_selectedOnly&&!_scheduler.SourceAvailability.CanAccess(ticket.LocalPath,token))
                    throw new DurablePackageRetryException("Quelle vorübergehend offline: "+SourceAvailabilityGate.RootOf(ticket.LocalPath));
                int failuresBefore=failed;
                ProcessTicket(ticket,token,ref completed,ref detectedFaces,ref failed,ref skipped,resetScopeJson,key);
                if(failed>failuresBefore&&!_scheduler.SourceAvailability.CheckAfterSourceError(ticket.LocalPath,token))
                {
                    PCasaDiagnostics.WriteMessage("Face.AnalysisResult",$"{key}: attempted={processed+1}, committed={completed}, detectedFaces={detectedFaces}, sourceFailures={failed}, skipped={skipped}.");
                    throw new DurablePackageRetryException("Quelle vorübergehend offline: "+SourceAvailabilityGate.RootOf(ticket.LocalPath));
                }
            }
            else
            {
                skipped++;
                // A restart can occur between publishing analysis and the crop.
                // Reuse the receipt and finish the missing local preview, not inference.
                if(_previews is not null&&_catalog.AllSelectedAnalysisCompleted(new[]{id},recipe.RequestedUtc,token))
                    _previews(id,token);
            }
            _scheduler.ReportProgress(key,"Gesichtserkennung",++processed,ids.Length,ticket?.LocalPath);
        }
        // The same persistent request owns grouping and matching. Its
        // single recipe step retains the original recovery cursor contract.
        CheckYield(token);
        _finishSelected?.Invoke(token);
        PCasaDiagnostics.WriteMessage("Face.AnalysisResult",$"{key}: attempted={processed}, committed={completed}, detectedFaces={detectedFaces}, sourceFailures={failed}, skipped={skipped}.");
        if(failed>0)throw new DurablePackageRetryException("Gesichtserkennung: "+failed+" Bildquellen konnten nicht verarbeitet werden.");
    }

    private void ProcessTicket(FaceCatalogRepository.AnalysisTicket ticket,CancellationToken token,
        ref int completed,ref int detectedFaces,ref int failed,ref int skipped,string? resetScopeJson=null,string? requestKey=null)
    {
        // Do not hold a SQLite write transaction during inference.
        using (SourceFileLocks.Enter(ticket.LocalPath,token))
        {
            if (_catalog.TryBegin(ticket.ImageId,ticket.ManualRequestedUtc,ticket.AllowDisabledFolder)==ticket)
            {
                try
                {
                    int detected=0;
                    if(!_inference.AnalyzeAndPublish(ticket,result =>
                    {
                        CheckYield(token);
                        var committed=_catalog.TryComplete(ticket,result.ModelKey,
                            result.PixelFingerprint,result.Observations,token,resetScopeJson,requestKey);
                        if(committed)detected=result.Observations.Count;
                        return committed;
                    },token))
                    {
                        CheckYield(token);
                        if(_catalog.RecordSourceFailure(ticket,"Source changed before analysis."))
                            failed++;
                        else skipped++;
                    }
                    else
                    {
                        completed++;detectedFaces+=detected;
                        if(detected>0)_previews?.Invoke(ticket.ImageId,token);
                    }
                }
                catch(FaceSourceException ex)
                {
                    CheckYield(token);
                    if(_catalog.RecordSourceFailure(ticket,ex.Message))failed++;
                    PCasaDiagnostics.Write("Face.Source",ex);
                }
            }
            else skipped++;
        }
    }

    private void CheckYield(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_scheduler.GracefulShutdownRequested)
            throw new OperationCanceledException(token);
    }
}
