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
