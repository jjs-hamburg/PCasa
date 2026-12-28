using PCasa.App.Data;
using PCasa.App.Services;

internal static class FaceSchedulerAdmissionTests
{
    public static async Task Run(string parent)
    {
        var db=new LocalDatabase(Path.Combine(parent,"face-admission.db"));
        db.Initialize();
        var root=Path.Combine(parent,"face-admission");Directory.CreateDirectory(root);
        var folders=new FolderRepository(db);folders.Add(root);
        var owner=folders.GetAll().Single().Id;
        var faces=new FaceCatalogRepository(db);
        faces.SetFolderEnabled(owner,root,true);
        using(var c=db.OpenConnection())
        for(int i=1;i<=66;i++)
        {
            using var cmd=c.CreateCommand();
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                    file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES($id,$owner,$path,$path,$name,'.jpg',1,1,100,100,'','now')
                """;
            cmd.Parameters.AddWithValue("$id",i);
            cmd.Parameters.AddWithValue("$owner",owner);
            cmd.Parameters.AddWithValue("$path",Path.Combine(root,i+".jpg"));
            cmd.Parameters.AddWithValue("$name",i+".jpg");cmd.ExecuteNonQuery();
        }
        var inference=new Fake();
        await using var scheduler=new PCasaScheduler();
        scheduler.EnableDurablePackages(db);
        var jobs=new FaceAnalysisScheduler(scheduler,faces,inference);
        await jobs.EnqueueAsync(root,true,false).WaitAsync(TimeSpan.FromSeconds(30));
        Check(inference.Calls==64&&faces.TryBegin(1)!=null&&faces.Pending(0,128,includeFailed:false).Count==2,"Bounded automatic slice, source failure isolated");
        await jobs.EnqueueAsync(root,true,false).WaitAsync(TimeSpan.FromSeconds(30));
        Check(inference.Calls==66&&faces.Pending(0,128,includeFailed:false).Count==0,"Next slice continues");
        var count=scheduler.Snapshot().Count;
        await jobs.EnqueueAsync(root,true,false);
        Check(scheduler.Snapshot().Count==count&&inference.Calls==66,"No empty automatic job or immediate retry");
        inference.Fail=false;
        var idleStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseIdle=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idle=scheduler.EnqueueAsync("test:inventory",SchedulerPriority.Idle,async token=>
        {
            idleStarted.TrySetResult();
            await releaseIdle.Task.WaitAsync(token);
        },workKind:SchedulerWorkKind.CatalogScan);
        await idleStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            string? admittedKey=null;
            Task? admittedCompletion=null;
            var progress=new System.Collections.Concurrent.ConcurrentQueue<SchedulerJobSnapshot>();
            void Capture(SchedulerJobSnapshot snapshot)
            {
                if(snapshot.Key.StartsWith("face:analysis:",StringComparison.Ordinal))progress.Enqueue(snapshot);
            }
            scheduler.ProgressChanged+=Capture;
            try
            {
                await jobs.EnqueueAsync(root,true,true,accepted:(key,completion)=>
                {admittedKey=key;admittedCompletion=completion;}).WaitAsync(TimeSpan.FromSeconds(15));
                Check(admittedKey is not null&&admittedCompletion?.IsCompletedSuccessfully==true,
                    "Presenter receives the same durable identity and completion");
                Check(progress.Any(x=>x.Key==admittedKey&&x.Phase=="Gesichtserkennung"&&x.Processed==0&&x.Priority==SchedulerPriority.ManualAction)&&
                    progress.Any(x=>x.Key==admittedKey&&x.Phase=="Gesichtserkennung"&&x.Processed==1),
                    "Face analysis publishes initial and real processed progress to scheduler");
            }
            finally{scheduler.ProgressChanged-=Capture;}
            Check(!idle.IsCompleted,"Manual face analysis overtakes running inventory");
        }
        finally{releaseIdle.TrySetResult();}
        await idle.WaitAsync(TimeSpan.FromSeconds(15));
        Check(inference.Calls==67&&faces.Pending(0,128).Count==0,"Manual retry");
        using(var c=db.OpenConnection())
        using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="DELETE FROM face_analysis WHERE image_id=1";
            cmd.ExecuteNonQuery();
        }
        inference.Fail=true;
        await jobs.EnqueueAsync(root,true,false).WaitAsync(TimeSpan.FromSeconds(30));
        Check(faces.ReleaseSourceFailures(root)==1&&faces.Pending(0,128,includeFailed:false).Count==1,"Reconnect releases source failure");
        await jobs.EnqueueAsync(root,true,false).WaitAsync(TimeSpan.FromSeconds(30));
        faces.SetFolderEnabled(owner,root,false);
        using(var c=db.OpenConnection())
        using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="SELECT COUNT(*) FROM face_source_failures";
            Check(Convert.ToInt32(cmd.ExecuteScalar())==0,"Disable purges failures even without an analysis receipt");
        }
        await SelectedOnlyUpgrade(parent);
        await PromotedScanDoesNotBlockLaterP0(parent);
        await PriorityWriteAdmission(parent);
        await ReviewCommitAndJournal(parent);
    }

    private static async Task SelectedOnlyUpgrade(string parent)
    {
        var db=new LocalDatabase(Path.Combine(parent,"face-selected-upgrade.db"));db.Initialize();
        var root=Path.Combine(parent,"face-selected-upgrade");Directory.CreateDirectory(root);
        var folders=new FolderRepository(db);folders.Add(root);
        var owner=folders.GetAll().Single().Id;
        var catalog=new FaceCatalogRepository(db);catalog.SetFolderEnabled(owner,root,true);
        using(var c=db.OpenConnection())
        for(int i=1;i<=3;i++)
        {
            using var cmd=c.CreateCommand();
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                    file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES($id,$owner,$path,$path,$name,'.jpg',1,1,100,100,'','now')
                """;
            cmd.Parameters.AddWithValue("$id",i);cmd.Parameters.AddWithValue("$owner",owner);
            cmd.Parameters.AddWithValue("$path",Path.Combine(root,i+".jpg"));cmd.Parameters.AddWithValue("$name",i+".jpg");cmd.ExecuteNonQuery();
        }
        var vector=Enumerable.Repeat(1f/16,256).ToArray();
        Check(catalog.TryComplete(catalog.TryBegin(1)!,"test",new byte[32],
            new[]{new FaceCatalogRepository.Observation(.1,.1,.3,.3,.9,vector)}),"Legacy result");
        var ops=new FacePersonOperations(db);
        var face=ops.ImageFaces(1).Single();long known=ops.Register("Anna");
        ops.Assign(new[]{new FacePersonOperations.Selection(face.Id,face.PersonId,face.State)},known);
        var confirmed=ops.ImageFaces(1).Single();
        var oldRevision=catalog.ReadPolicy().Revision;
        var journal=new DurablePackageJournal(db);
        var folderRecipe=new FaceAnalysisScheduler.Recipe(root,true,oldRevision,false);
        var selectedRecipe=new FaceAnalysisScheduler.Recipe(null,false,oldRevision,true,new[]{2L},DateTime.UtcNow.ToString("O"),true);
        journal.Put("old-directory",FaceAnalysisScheduler.RecipeType,System.Text.Json.JsonSerializer.Serialize(folderRecipe),SchedulerPriority.Idle,SchedulerWorkKind.CatalogScan);
        journal.Put("old-selection",FaceAnalysisScheduler.RecipeType,System.Text.Json.JsonSerializer.Serialize(selectedRecipe),SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan);
        journal.Put("old-group","face-regroup-v1","{}",SchedulerPriority.Idle,SchedulerWorkKind.CatalogScan);
        journal.Put("old-previews","face-preview-v3","[1,2]",SchedulerPriority.Idle,SchedulerWorkKind.CatalogScan);
        await using var scheduler=new PCasaScheduler();
        scheduler.EnableDurablePackages(db);
        catalog.SwitchToSelectedAnalysis();catalog.SwitchToSelectedAnalysis();
        Check(!catalog.ReadPolicy().HasEnabledRules&&catalog.Pending(0,64).Count==0,"Upgrade retires folder admission");
        Check(ops.ImageFaces(1).Single()==confirmed,"Upgrade preserves confirmed face identity and state");
        Check(catalog.TryBegin(1) is null,"Automatic analysis disabled");
        var inference=new Fake{Fail=false};
        int finishes=0;
        var jobs=new FaceAnalysisScheduler(scheduler,catalog,inference,selectedOnly:true,
            finishSelected:token=>{token.ThrowIfCancellationRequested();Interlocked.Increment(ref finishes);});
        jobs.RetireDirectoryRecipes(db);
        Check(journal.Pending().All(p=>p.Key is not ("old-directory" or "old-group" or "old-previews"))&&
            journal.Pending().Any(p=>p.Key=="old-selection"),"Retire only obsolete independent/automatic recipes");
        Task? recovered=null;
        Check(scheduler.RecoverDurablePackages((key,task)=>{if(key=="old-selection")recovered=task;}).Count==0,"Selected recipe reconstructs across policy migration");
        Check(recovered is not null,"Selected recipe recovered");
        await recovered!.WaitAsync(TimeSpan.FromSeconds(15));
        Check(inference.Calls==1&&finishes==1,"Recovered explicit job includes its follow-up");
        await jobs.EnqueueAsync(root,true,false);
        await jobs.EnqueueAsync(root,true,true);
        Check(inference.Calls==1,"No automatic or manual directory admission");
        var backgroundStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBackground=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var background=scheduler.EnqueueAsync("test:selected-background",SchedulerPriority.Idle,async token=>
        {
            backgroundStarted.TrySetResult();
            await releaseBackground.Task.WaitAsync(token);
        },workKind:SchedulerWorkKind.CatalogScan);
        await backgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            string? selectedKey=null;
            await jobs.EnqueueSelectedAsync(new[]{3L},accepted:(key,_)=>selectedKey=key).WaitAsync(TimeSpan.FromSeconds(15));
            Check(selectedKey is not null&&scheduler.Snapshot().Any(x=>x.Key==selectedKey&&x.Priority==SchedulerPriority.ManualAction),
                "Explicit selection retains P0 scheduler identity");
            Check(!background.IsCompleted,"Selected P0 job overtakes running inventory");
        }
        finally{releaseBackground.TrySetResult();}
        await background.WaitAsync(TimeSpan.FromSeconds(15));
        Check(inference.Calls==2&&finishes==2&&ops.ImageFaces(1).Single()==confirmed,
            "Explicit selected photo includes its follow-up without independent jobs and preserves prior result");
        Check(!journal.Pending().Any(p=>p.Type is "face-regroup-v1" or "face-preview-v2" or "face-preview-v3"),
            "No new standalone face jobs");
        // Exercise the same atomic decision path used by every face dialog,
        // under a real competing catalog owner. The mutation must commit
        // exactly once and finish without waiting for a background job.
        var blockerStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockerRelease=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker=scheduler.EnqueueAsync("test:decision-background",SchedulerPriority.Idle,async token=>
        {
            blockerStarted.TrySetResult();
            await blockerRelease.Task.WaitAsync(token);
        },workKind:SchedulerWorkKind.CatalogScan);
        await blockerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        int writes=0;
        try
        {
            await FaceDecisionCommitter.CommitAsync(scheduler,db,(writer,token)=>
            {
                Interlocked.Increment(ref writes);
                writer.Confirm(new[]{new FacePersonOperations.Selection(confirmed.Id,confirmed.PersonId,confirmed.State)},token);
            }).WaitAsync(TimeSpan.FromSeconds(15));
            Check(writes==1&&ops.ImageFaces(1).Single().State==FaceAssignmentState.Confirmed&&!blocker.IsCompleted,
                "Real atomic face decision commits once ahead of background work");
            Check(new FacePersonFilter(db).ImagesWithFaces(filter:"FacesPending").Count==0,
                "Committed confirmation disappears from pending face filter");
        }
        finally{blockerRelease.TrySetResult();}
        await blocker.WaitAsync(TimeSpan.FromSeconds(15));
        using var connection=db.OpenConnection();using var query=connection.CreateCommand();
        query.CommandText="SELECT COUNT(*) FROM face_analysis";
        Check(Convert.ToInt32(query.ExecuteScalar())==3,"Zero-face receipts retained for both explicit requests");
    }

    private static async Task PromotedScanDoesNotBlockLaterP0(string parent)
    {
        var db=new LocalDatabase(Path.Combine(parent,"face-promotion.db"));db.Initialize();
        var journal=new DurablePackageJournal(db);
        var orderStore=new SchedulerTaskOrderStore(db);
        journal.Put("scan:legacy-promoted","test-scan","{}",SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan);
        orderStore.PromoteNow("scan:legacy-promoted");
        // Recreate the exact legacy special rank persisted by Alpha.128.
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="UPDATE scheduler_task_order SET dispatch_order=-9223372036854775807 WHERE task_key='scan:legacy-promoted'";
            cmd.ExecuteNonQuery();
        }
        var pending=journal.Put("face:restored","test-face","{}",SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan);
        await using var scheduler=new PCasaScheduler();
        scheduler.EnableDurablePackages(db);
        Check(orderStore.ReadAll()["scan:legacy-promoted"].Order>pending.QueueOrder,
            "Legacy promoted scan migrated behind accepted P0 without losing its identity");
        var first=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order=new System.Collections.Concurrent.ConcurrentQueue<string>();
        scheduler.RegisterDurablePackageType("test-scan",(key,payload)=>
        {
            var package=new SchedulerTaskPackage(key);
            package.AddStep(async token=>
            {
                order.Enqueue("scan");
                scanStarted.TrySetResult();
                await release.Task.WaitAsync(token);
            });
            return package;
        });
        scheduler.RegisterDurablePackageType("test-face",(key,payload)=>
        {
            var package=new SchedulerTaskPackage(key);
            package.AddStep(token=>{order.Enqueue(key);first.TrySetResult();return Task.CompletedTask;});
            return package;
        });
        var completions=new List<Task>();
        try
        {
            Check(scheduler.RecoverDurablePackages((_,task)=>completions.Add(task)).Count==0,
                "Restore both original identities");
            await first.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await scanStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(order.TryPeek(out var head)&&head=="face:restored","Restored face runs before legacy promoted scan");
            Check(scheduler.PromoteTaskNow("scan:legacy-promoted"),"Explicit Start Now retains same scan identity");
            await scheduler.EnqueueDurableRecipeAsync("face:new","test-face","{}",SchedulerPriority.ManualAction,
                SchedulerWorkKind.CatalogScan).WaitAsync(TimeSpan.FromSeconds(15));
            Check(order.Contains("face:new")&&!release.Task.IsCompleted,"New face analysis interrupts promoted P0 scan");
            int commits=0;
            await FaceDecisionCommitter.CommitAsync(scheduler,db,(_,_)=>Interlocked.Increment(ref commits))
                .WaitAsync(TimeSpan.FromSeconds(15));
            Check(commits==1,"New manual decision interrupts promoted P0 scan once");
        }
        finally{release.TrySetResult();}
        await Task.WhenAll(completions).WaitAsync(TimeSpan.FromSeconds(15));
        Check(!orderStore.ReadAll().ContainsKey("scan:legacy-promoted"),"Completed promotion restored previous order");
    }

    private static async Task PriorityWriteAdmission(string parent)
    {
        var path=Path.Combine(parent,"priority-write-admission.db");
        var db=new LocalDatabase(path);db.Initialize();
        var reopened=new LocalDatabase(path);
        await using var scheduler=new PCasaScheduler();scheduler.EnableDurablePackages(db);
        await scheduler.EnqueueSessionWriteAsync("test:seed-acceptance",_=>Task.CompletedTask)
            .WaitAsync(TimeSpan.FromSeconds(15));
        long before;
        Task manual;
        Task<long> background;
        // Hold a real SQLite write transaction and the SAME gate used by
        // recognition/regrouping. Manual scheduler acceptance must announce
        // its priority before attempting BEGIN, not compete for SQLite's lock.
        using(var lease=db.EnterCatalogWrite())
        using(var connection=db.OpenConnection())
        using(var tx=connection.BeginTransaction())
        {
            using var cmd=connection.CreateCommand();cmd.Transaction=tx;
            cmd.CommandText="SELECT last_value FROM scheduler_acceptance_sequence WHERE id=1";
            before=Convert.ToInt64(cmd.ExecuteScalar());
            manual=Task.Run(()=>scheduler.EnqueueSessionWriteAsync("test:manual-during-grouping",
                _=>Task.CompletedTask,localFaceDecision:true));
            Check(SpinWait.SpinUntil(()=>reopened.HasWaitingManualCatalogWrite,TimeSpan.FromSeconds(10)),
                "Manual acceptance announces priority before SQLite BEGIN");
            Check(!manual.IsCompleted,"Manual acceptance waits for current atomic write");
            var lowerStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            background=Task.Run(()=>{
                lowerStarted.TrySetResult();
                using var lower=reopened.EnterCatalogWrite();
                using var read=reopened.OpenConnection();using var write=read.BeginTransaction();
                using var sequence=read.CreateCommand();sequence.Transaction=write;
                sequence.CommandText="SELECT last_value FROM scheduler_acceptance_sequence WHERE id=1";
                long result=Convert.ToInt64(sequence.ExecuteScalar());write.Commit();return result;
            });
            await lowerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(!background.IsCompleted,"Next grouping batch waits for current writer");
            tx.Commit();
        }
        Check(await background.WaitAsync(TimeSpan.FromSeconds(15))==before+1,
            "Manual acceptance wins the transaction boundary before the next background batch");
        await manual.WaitAsync(TimeSpan.FromSeconds(15));

        // Cancellation must not leave a phantom high-priority waiter that
        // permanently blocks background publications.
        using(var lease=db.EnterCatalogWrite())
        {
            using var cancel=new CancellationTokenSource();
            var waiting=Task.Run(()=>{
                using var ignored=reopened.EnterCatalogWrite(manual:true,token:cancel.Token);
            });
            Check(SpinWait.SpinUntil(()=>db.HasWaitingManualCatalogWrite,TimeSpan.FromSeconds(10)),
                "Cancellation fixture has a waiting manual writer");
            cancel.Cancel();
            try{await waiting.WaitAsync(TimeSpan.FromSeconds(10));throw new Exception("Cancellation expected");}
            catch(OperationCanceledException){}
            Check(!db.HasWaitingManualCatalogWrite,"Canceled writer releases its priority reservation");
        }
        using var subsequent=reopened.EnterCatalogWrite();
    }

    private static async Task ReviewCommitAndJournal(string parent)
    {
        var db=new LocalDatabase(Path.Combine(parent,"face-work-menu.db"));db.Initialize();
        var root=Path.Combine(parent,"face-work-menu");Directory.CreateDirectory(root);
        var folders=new FolderRepository(db);folders.Add(root);
        var owner=folders.GetAll().Single().Id;
        var catalog=new FaceCatalogRepository(db);catalog.SetFolderEnabled(owner,root,true);
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                    file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES(1,$owner,$path,$path,'1.jpg','.jpg',1,1,100,100,'','now')
                """;
            cmd.Parameters.AddWithValue("$owner",owner);
            cmd.Parameters.AddWithValue("$path",Path.Combine(root,"1.jpg"));cmd.ExecuteNonQuery();
        }
        var journal=new DurablePackageJournal(db);
        var request=DateTime.UtcNow.AddSeconds(-1).ToString("O");
        var recipe=new FaceAnalysisScheduler.Recipe(null,false,catalog.ReadPolicy().Revision,true,new[]{1L},request,true,OwnedResults:true);
        journal.Put("face:analysis:menu",FaceAnalysisScheduler.RecipeType,System.Text.Json.JsonSerializer.Serialize(recipe),
            SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan);
        Check(journal.OpenFaceReviewRequests().Single().Key=="face:analysis:menu","Queued work visible without a second task");
        Check(!journal.FaceReviewCompletion("face:analysis:menu").AnalysisFinished,
            "An admitted request is not an analysis receipt");
        var vector=Enumerable.Repeat(1f/16,256).ToArray();
        var notifications=new List<(long ImageId,string? Key)>();
        db.FaceAnalysisResultCommitted+=(id,key)=>notifications.Add((id,key));
        Check(catalog.TryComplete(catalog.TryBegin(1,request,true)!,"test",new byte[32],
            new[]{new FaceCatalogRepository.Observation(.1,.1,.3,.3,.9,vector)},requestKey:"face:analysis:menu"),"Open face result");
        Check(notifications.SequenceEqual(new[]{(1L,(string?)"face:analysis:menu")}),
            "Exact committed image result was not announced");
        Check(journal.FaceReviewCompletion("face:analysis:menu").AnalysisFinished,
            "All exact image receipts must finish the review analysis phase before global matching");
        journal.SetState("face:analysis:menu","completed",1);
        Check(journal.OpenFaceReviewRequests().Single().State=="completed"&&
            journal.FaceReviewRequestCounts("face:analysis:menu")==(1,1),"Completed work remains while decisions are open");
        var counts=journal.FaceReviewRequestDetails("face:analysis:menu");
        Check(counts.Images==1&&counts.RemainingImages==0&&counts.Faces==1&&counts.OpenFaces==1&&!counts.Legacy,
            "The original detection total is independent of remaining decisions");
        // Newer receipt on the same photo cannot be counted or removed
        // by the old request, even if the old recipe predates its completion.
        var later=DateTime.UtcNow.AddSeconds(1).ToString("O");
        const string nextKey="face:analysis:later";
        journal.Put(nextKey,FaceAnalysisScheduler.RecipeType,System.Text.Json.JsonSerializer.Serialize(recipe with {RequestedUtc=later}),
            SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan);
        Check(catalog.TryComplete(catalog.TryBegin(1,later,true)!,"test",new byte[32],
            new[]{new FaceCatalogRepository.Observation(.2,.2,.3,.3,.9,vector)},requestKey:nextKey),"Later result");
        journal.SetState(nextKey,"completed",1);
        Check(journal.FaceReviewRequestDetails("face:analysis:menu").OpenFaces==0&&
            journal.OpenFaceReviewRequests().Single().Key==nextKey,"Old request cannot claim newer faces");
        Check(journal.DiscardFaceReviewRequest("face:analysis:menu",true)&&
            journal.FaceReviewRequestDetails(nextKey).OpenFaces==1,"Discard old request preserves newer result");
        // A separate zero-face result has a real, exact ownership receipt.
        // Cancellation is terminal; never try to reset the first recipe's state.
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                    file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES(2,$owner,$path,$path,'2.jpg','.jpg',1,1,100,100,'','now')
                """;
            cmd.Parameters.AddWithValue("$owner",owner);
            cmd.Parameters.AddWithValue("$path",Path.Combine(root,"2.jpg"));cmd.ExecuteNonQuery();
        }
        const string zeroKey="face:analysis:zero";
        var zeroRequest=DateTime.UtcNow.AddSeconds(2).ToString("O");
        journal.Put(zeroKey,FaceAnalysisScheduler.RecipeType,System.Text.Json.JsonSerializer.Serialize(
            recipe with {Images=new[]{2L},RequestedUtc=zeroRequest}),
            SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan);
        Check(catalog.TryComplete(catalog.TryBegin(2,zeroRequest,true)!,"test",new byte[32],
            Array.Empty<FaceCatalogRepository.Observation>(),requestKey:zeroKey),"Zero-face result");
        Check(notifications.Last()==(2L,zeroKey)&&journal.FaceReviewCompletion(zeroKey).AnalysisFinished,
            "Zero-face result must notify and finish the image phase");
        journal.SetState(zeroKey,"canceled",0);
        Check(!journal.FaceReviewCompletion(zeroKey).AnalysisFinished,
            "Canceled request cannot authorize automatic review closure even with receipts");
        var ops=new FacePersonOperations(db);var face=ops.ImageFaces(1).Single();
        await using var scheduler=new PCasaScheduler();scheduler.EnableDurablePackages(db);
        var followUpStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sourceStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sourceRelease=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedSource=scheduler.EnqueueAsync("test:blocked-source",SchedulerPriority.ManualAction,async _=>{
            sourceStarted.TrySetResult();await sourceRelease.Task;
        },workKind:SchedulerWorkKind.CatalogScan);
        await sourceStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        int decisions=0;
        try
        {
            var receipt=FaceDecisionCommitter.CommitForReviewAsync(scheduler,db,(writer,token)=>
            {
                Interlocked.Increment(ref decisions);
                writer.Ignore(new[]{new FacePersonOperations.Selection(face.Id,face.PersonId,face.State)},token);
            },token=>{followUpStarted.TrySetResult();release.Task.Wait(token);});
            await followUpStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await receipt.WaitAsync(TimeSpan.FromSeconds(15));
            Check(decisions==1&&!release.Task.IsCompleted&&!sourceRelease.Task.IsCompleted&&journal.OpenFaceReviewRequests().Count==0,
                "UI acknowledges one committed decision while source I/O and follow-up are blocked");
            var ignored=ops.ImageFaces(1).Single();
            Check(ignored.State==FaceAssignmentState.Ignored,"First decision committed");
            await FaceDecisionCommitter.CommitForReviewAsync(scheduler,db,(writer,token)=>{
                Interlocked.Increment(ref decisions);
                writer.RestoreIgnored(new[]{new FacePersonOperations.Selection(ignored.Id,ignored.PersonId,ignored.State)},token);
            }).WaitAsync(TimeSpan.FromSeconds(15));
            Check(decisions==2&&ops.ImageFaces(1).Single().State!=FaceAssignmentState.Ignored&&
                !sourceRelease.Task.IsCompleted&&!release.Task.IsCompleted,
                "Second manual decision preempts the first follow-up without replaying the committed decision");
        }
        finally{release.TrySetResult();sourceRelease.TrySetResult();}
        try{await blockedSource.WaitAsync(TimeSpan.FromSeconds(15));}catch(OperationCanceledException){}

        // Group confirmation uses the selected registered identity rather than
        // requiring the face's old automatic suggestion to match that identity.
        var registered=ops.Register("Manual Target");
        var restored=ops.ImageFaces(1).Single();
        var enteredWrite=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.RegisterDurablePackageType(FaceDecisionCommitter.TagWriteRecipeType,(key,payload)=>
        {
            var package=new SchedulerTaskPackage(key);
            package.AddStep(token=>
            {
                var owned=journal.Pending().Single(r=>r.Key==key);
                Check(owned.Priority==SchedulerPriority.ManualAction,"Manual tag receipt must remain P0");
                Check(new TagCatalogOperations(db).PendingImagePaths(key).Single().ImageId==1,
                    "Original write must own the face tag revision");
                Check(new TagCatalogOperations(db).PendingImagePaths(excludeActiveFaceWrites:true).Count==0,
                    "Background recovery must not capture active face tag revisions");
                enteredWrite.TrySetResult();
                return Task.CompletedTask;
            });
            return package;
        });
        await FaceDecisionCommitter.CommitForReviewAsync(scheduler,db,(writer,token)=>
            writer.ConfirmAs(new[]{new FacePersonOperations.Selection(restored.Id,restored.PersonId,restored.State)},
                new Dictionary<long,long>{{restored.Id,registered}},token)).WaitAsync(TimeSpan.FromSeconds(15));
        await enteredWrite.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Check(ops.ImageFaces(1).Single().PersonId==registered&&ops.ImageFaces(1).Single().State==FaceAssignmentState.Confirmed,
            "Group confirmation must persist the proposed name");

        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="""
                INSERT INTO face_observations(image_id,person_id,x,y,width,height,detection_score,embedding,assignment_state)
                SELECT image_id,NULL,.6,.6,.2,.2,detection_score,embedding,3 FROM face_observations WHERE image_id=1;
                UPDATE scheduler_packages SET payload_json=json_set(payload_json,'$.KeepUntilDeleted',1) WHERE package_key=$key;
                """;
            cmd.Parameters.AddWithValue("$key",nextKey);cmd.ExecuteNonQuery();
        }
        Check(journal.OpenFaceReviewRequests().Single().Key==nextKey,
            "New work remains visible after all decisions until explicitly deleted");
        Check(journal.DiscardFaceReviewRequest(nextKey,true)&&journal.OpenFaceReviewRequests().Count==0,
            "Explicit deletion retires the request");
        Check(ops.ImageFaces(1).Single().State==FaceAssignmentState.Confirmed&&
            new FacePersonFilter(db).ConfirmedBounds(1,"Manual Target").Length==1,
            "Deleting work removes ignored observations, preserves confirmed face reference and position");

        var regionOps=new FacePersonOperations(db,tagConfirmed:true,recordFaceRegions:true);
        var confirmed=regionOps.ImageFaces(1).Single();
        regionOps.Confirm(new[]{new FacePersonOperations.Selection(confirmed.Id,confirmed.PersonId,confirmed.State)});
        var export=regionOps.RegionWrites.Single();
        var oldRegion=System.Text.Json.JsonSerializer.Deserialize<XmpFaceRegions.Recipe>(export.Payload)!.Changes.Single();
        Check(oldRegion.Removed.Length==0&&oldRegion.Added.Single().Name=="Manual Target",
            "Explicit confirmation records a portable position even when the keyword already exists");
        regionOps.RenamePerson(registered,"Renamed A",null,null);
        var firstRename=regionOps.RegionWrites.Last();
        regionOps.RenamePerson(registered,"Renamed B",null,null);
        var latestRename=regionOps.RegionWrites.Last();
        var firstChange=System.Text.Json.JsonSerializer.Deserialize<XmpFaceRegions.Recipe>(firstRename.Payload)!.Changes.Single();
        var latestChange=System.Text.Json.JsonSerializer.Deserialize<XmpFaceRegions.Recipe>(latestRename.Payload)!.Changes.Single();
        var activeFirst=FaceRegionJournal.RemoveSuperseded(db,firstRename.Key,firstChange);
        var activeLatest=FaceRegionJournal.RemoveSuperseded(db,latestRename.Key,latestChange);
        Check(activeFirst.Added.Length==0&&activeFirst.Removed.Single().Name=="Manual Target"&&
            activeLatest.Added.Single().Name=="Renamed B"&&activeLatest.Removed.Any(x=>x.Name=="Manual Target"),
            "LIFO correction must not resurrect old names or overwrite unrelated regions");
        Check(FaceRegionJournal.RemoveSuperseded(db,export.Key,oldRegion).Added.Length==0,
            "An old confirmation cannot resurrect a subsequently renamed face");

        var beforeGeometry=FaceGeometryCatalog.Read(db,1);
        var oldFace=beforeGeometry.Faces.Single();
        var cropGeometry=new ImageGeometry(1000,1000);
        // Crop strictly through the left half of this confirmed rectangle.
        var left=(int)Math.Round((oldFace.Box.X+oldFace.Box.Width/2)*1000);
        cropGeometry.Crop(left,0,1000-left,1000);
        var newFingerprint=Enumerable.Repeat((byte)93,32).ToArray();
        var geometryReceipt=FaceGeometryCatalog.Map(beforeGeometry,cropGeometry,newFingerprint);
        FaceGeometryCatalog.Apply(db,geometryReceipt);
        FaceGeometryCatalog.Apply(db,geometryReceipt); // durable replay
        var mappedFace=ops.ImageFaces(1).Single();
        Check(mappedFace.Id==oldFace.Id&&mappedFace.X<.002&&mappedFace.State==(FaceAssignmentState)oldFace.State&&
            mappedFace.PersonId==oldFace.PersonId&&FaceGeometryCatalog.Read(db,1).Fingerprint!.SequenceEqual(newFingerprint),
            "Geometry receipt clips a face, retains identity and advances fingerprint exactly once");
        var restoreReceipt=FaceGeometryCatalog.Restore(FaceGeometryCatalog.Read(db,1),beforeGeometry,beforeGeometry.Fingerprint!);
        FaceGeometryCatalog.Apply(db,restoreReceipt);
        Check(ops.ImageFaces(1).Single().X==oldFace.Box.X,"Undo restores the exact earlier observation geometry");

        var followUpDb=new LocalDatabase(Path.Combine(parent,"face-matching-followup.db"));
        followUpDb.Initialize();
        var matching=new FaceRegrouping(followUpDb);
        Check(!matching.FollowUpPending(),"No automatic matching on a new catalog");
        matching.RequestFollowUp();matching.RequestFollowUp();
        var reopenedMatching=new FaceRegrouping(new LocalDatabase(followUpDb.DatabasePath));
        Check(reopenedMatching.FollowUpPending(),"Explicit matching intent survives restart");
        if(reopenedMatching.Needed())reopenedMatching.Replay(CancellationToken.None);
        while(reopenedMatching.SuggestionsNeeded())reopenedMatching.SuggestBatch();
        Check(reopenedMatching.TryCompleteFollowUp(CancellationToken.None)&&!matching.FollowUpPending(),
            "One coalesced follow-up is retired only after its committed results");
    }

    private sealed class Fake:IFaceInference
    {
        public int Calls;
        public bool Fail=true;
        public FaceInferenceResult Analyze(FaceCatalogRepository.AnalysisTicket source,CancellationToken token)
        {
            Calls++;
            if(Fail&&source.ImageId==1)throw new FaceSourceException("Unavailable",new IOException());
            return new("test",new byte[32],Array.Empty<FaceCatalogRepository.Observation>());
        }
    }
    private static void Check(bool condition,string message)
    {if(!condition)throw new Exception("Face admission: "+message);}
}
