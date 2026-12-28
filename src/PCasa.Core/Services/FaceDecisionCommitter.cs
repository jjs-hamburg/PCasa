using PCasa.App.Data;

namespace PCasa.App.Services;

// A manual face decision is an atomic local catalog transaction, NOT a
// resumable file job. The existing scheduler still owns write admission and
// priority. Once committed, do not replay the decision on a later P0 yield.
public static class FaceDecisionCommitter
{
    public const string TagWriteRecipeType="face-tag-write-v1";
    public const string TagWriteKeyPrefix="tags:face:";
    public const string TagWriteRecipePayload="{}";

    public static Task CommitAsync(PCasaScheduler scheduler,LocalDatabase database,
        Action<FacePersonOperations,CancellationToken> mutation,Action<CancellationToken>? followUp=null)
        =>CommitCoreAsync(scheduler,database,mutation,followUp,null);

    public static async Task CommitForReviewAsync(PCasaScheduler scheduler,LocalDatabase database,
        Action<FacePersonOperations,CancellationToken> mutation,Action<CancellationToken>? followUp=null)
    {
        var receipt=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion=CommitCoreAsync(scheduler,database,mutation,followUp,receipt);
        if(await Task.WhenAny(completion,receipt.Task).ConfigureAwait(false)==receipt.Task)
        {
            // The same scheduler job still owns its follow-up; only the UI
            // acknowledgement is decoupled. Observe any late scheduler fault.
            _=ObserveFollowUpAsync(completion);
            return;
        }
        await completion.ConfigureAwait(false);
    }
    private static async Task ObserveFollowUpAsync(Task completion)
    {
        try{await completion.ConfigureAwait(false);}
        catch(Exception ex){PCasaDiagnostics.Write("Face.DecisionFollowUp",ex);}
    }
    public static void ActivateRegionWrites(PCasaScheduler scheduler,IEnumerable<FaceRegionJournal.Recorded> writes)
    {
        foreach(var recorded in writes)
        {
            Task Queue()=>scheduler.ActivateCommittedDurableRecipeAsync(recorded.Key,FaceRegionJournal.RecipeType,recorded.Payload).Unwrap();
            Task write;
            if(ExecutionContext.IsFlowSuppressed())write=Queue();
            else {using(ExecutionContext.SuppressFlow())write=Queue();}
            _=ObserveFollowUpAsync(write);
        }
    }

    private static async Task CommitCoreAsync(PCasaScheduler scheduler,LocalDatabase database,
        Action<FacePersonOperations,CancellationToken> mutation,Action<CancellationToken>? followUp,
        TaskCompletionSource<bool>? receipt)
    {
        var identity=Guid.NewGuid().ToString("N");
        var key="face:decision:"+identity;
        var tagKey=TagWriteKeyPrefix+identity;
        var ownsTagWrite=scheduler.HasRegisteredDurablePackageType(TagWriteRecipeType);
        int committed=0;
        var clock=System.Diagnostics.Stopwatch.StartNew();
        PCasaDiagnostics.WriteMessage("Face.Decision",$"{key}: accepted");
        var completion=scheduler.AdmitSessionWriteAsync(key,token=>
        {
            token.ThrowIfCancellationRequested();
            if(Volatile.Read(ref committed)==0)
            {
                PCasaDiagnostics.WriteMessage("Face.Decision",$"{key}: executing after {clock.ElapsedMilliseconds} ms");
                bool tagWriteRecorded=false;
                var operations=new FacePersonOperations(database,tagConfirmed:true,
                    tagOwnerKey:ownsTagWrite?tagKey:null,
                    beforeCommit:ownsTagWrite?(db,tx)=>
                    {
                        using var query=db.CreateCommand();query.Transaction=tx;
                        query.CommandText="SELECT EXISTS(SELECT 1 FROM pending_tag_edits WHERE owner_key=$key)";
                        query.Parameters.AddWithValue("$key",tagKey);
                        if(Convert.ToInt32(query.ExecuteScalar())==0)return;
                        DurablePackageJournal.PutInTransaction(db,tx,tagKey,TagWriteRecipeType,
                            TagWriteRecipePayload,SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
                        tagWriteRecorded=true;
                    }:null,recordFaceRegions:scheduler.HasRegisteredDurablePackageType(FaceRegionJournal.RecipeType));
                mutation(operations,token);
                Interlocked.Exchange(ref committed,1);
                if(tagWriteRecorded)
                {
                    // Independent original-file phase; never inherit the
                    // LocalFaceDecision owner's permission to overlap I/O.
                    Task Queue()=>scheduler.ActivateCommittedDurableRecipeAsync(
                        tagKey,TagWriteRecipeType,TagWriteRecipePayload).Unwrap();
                    Task write;
                    if(ExecutionContext.IsFlowSuppressed())write=Queue();
                    else {using(ExecutionContext.SuppressFlow())write=Queue();}
                    _=ObserveFollowUpAsync(write);
                }
                ActivateRegionWrites(scheduler,operations.RegionWrites);
                receipt?.TrySetResult(true);
                PCasaDiagnostics.WriteMessage("Face.Decision",$"{key}: catalog committed after {clock.ElapsedMilliseconds} ms");
            }
            // Only an explicit decision can initiate this follow-up.
            // Never replay the already committed decision if matching fails.
            try{followUp?.Invoke(token);}
            catch(OperationCanceledException)when(token.IsCancellationRequested||scheduler.GracefulShutdownRequested){}
            catch(Exception ex){PCasaDiagnostics.Write("Face.DecisionFollowUp",ex);}
            return Task.CompletedTask;
        },title:"Gesichter zuordnen",total:1,resumable:receipt is not null,localFaceDecision:receipt is not null).Unwrap();
        // A blocked predecessor is diagnosable even when the user has
        // closed the gallery work view; never bypass the catalog owner.
        while(await Task.WhenAny(completion,Task.Delay(5000)).ConfigureAwait(false)!=completion)
        {
            var active=scheduler.Snapshot().Where(x=>x.State is SchedulerJobState.Queued or SchedulerJobState.Running or SchedulerJobState.YieldRequested)
                .Select(x=>$"{x.Key}:{x.Priority}:{x.State}").Take(32);
            PCasaDiagnostics.WriteMessage("Face.DecisionWait",$"{key}: {clock.ElapsedMilliseconds} ms; {string.Join("; ",active)}");
        }
        try{await completion.ConfigureAwait(false);}
        catch(OperationCanceledException)when(Volatile.Read(ref committed)!=0)
        {
            // Cancellation can arrive immediately AFTER the SQLite commit.
            // That is success for the caller, not permission to replay.
            PCasaDiagnostics.WriteMessage("Face.Decision",$"{key}: commit preceded cancellation");
        }
    }
}
