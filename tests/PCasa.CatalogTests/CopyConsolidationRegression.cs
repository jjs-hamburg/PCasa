using System.IO;
using Microsoft.Data.Sqlite;
using PCasa.App.Data;
using PCasa.App.Services;

internal static class CopyConsolidationRegression
{
    private static void ExpectIo(Action action)
    {
        try{action();}
        catch(IOException){return;}
        throw new Exception("Unsafe copy operation unexpectedly succeeded.");
    }

    private static string NewKey()=>"folder:copy:"+Guid.NewGuid().ToString("N");
    private static string Marker(string path,string key)
        =>Path.Combine(path,"PCasa-FolderCopy-"+key.Split(':').Last()+".receipt");

    public static void DirectCreation()
    {
        var root=Path.Combine(Path.GetTempPath(),"PCasa-CopyConsolidation-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source=Path.Combine(root,"source");
            Directory.CreateDirectory(source);
            var original=Path.Combine(source,"original.bin");
            File.WriteAllBytes(original,new byte[]{1,2,3});
            var foreign=Path.Combine(root,"foreign");
            Directory.CreateDirectory(foreign);
            File.WriteAllText(Path.Combine(foreign,"foreign.txt"),"untouched");
            ExpectIo(()=>FolderTreeCopyService.PrepareProgressiveTarget(source,foreign,NewKey(),false,CancellationToken.None));
            if(File.ReadAllText(Path.Combine(foreign,"foreign.txt"))!="untouched")
                throw new Exception("Foreign target was changed.");

            // Old v2 stage after rename failure: only its exact receipt
            // exists. Recover without moving the directory or losing key.
            var key=NewKey();
            var target=Path.Combine(root,"target");
            var oldStage=FolderTreeCopyService.QuarantinePath(target,key);
            Directory.CreateDirectory(oldStage);
            File.WriteAllText(Marker(oldStage,key),key);
            File.SetAttributes(Marker(oldStage,key),FileAttributes.Hidden);
            FolderTreeCopyService.PrepareProgressiveTarget(source,target,key,false,CancellationToken.None);
            FolderTreeCopyService.PrepareProgressiveTarget(source,target,key,true,CancellationToken.None);
            if(Directory.Exists(oldStage)||File.ReadAllText(Marker(target,key))!=key)
                throw new Exception("Legacy ownership was not recovered.");
            var file=Path.Combine(target,"original.bin");
            var stage=file+".pcasa-test.tmp";
            FolderTreeCopyService.PublishVerifiedFile(original,file,stage,key,CancellationToken.None);
            File.WriteAllBytes(original,new byte[]{4,5,6});
            ExpectIo(()=>FolderTreeCopyService.PublishVerifiedFile(original,file,stage,key,CancellationToken.None));
            if(!File.ReadAllBytes(file).SequenceEqual(new byte[]{1,2,3})||File.Exists(stage))
                throw new Exception("Existing file collision was unsafe.");
            FolderTreeCopyService.PublishVerifiedFile(original,file,stage,key,CancellationToken.None,replace:true);
            if(!File.ReadAllBytes(file).SequenceEqual(new byte[]{4,5,6})||File.Exists(stage))
                throw new Exception("Explicit replacement via shared routine failed.");
            FolderTreeCopyService.FinishProgressiveTarget(target,key);

            // Never consume or recursively remove a stage containing data.
            var dirtyKey=NewKey();
            var dirtyTarget=Path.Combine(root,"dirty");
            var dirtyStage=FolderTreeCopyService.QuarantinePath(dirtyTarget,dirtyKey);
            Directory.CreateDirectory(dirtyStage);
            File.WriteAllText(Marker(dirtyStage,dirtyKey),dirtyKey);
            var evidence=Path.Combine(dirtyStage,"foreign.bin");
            File.WriteAllText(evidence,"preserve");
            ExpectIo(()=>FolderTreeCopyService.PrepareProgressiveTarget(source,dirtyTarget,dirtyKey,false,CancellationToken.None));
            if(Directory.Exists(dirtyTarget)||File.ReadAllText(evidence)!="preserve")
                throw new Exception("Unverified stage was changed.");
        }
        finally{Directory.Delete(root,true);}
    }

    public static void RetiredWatcherAdmission()
    {
        var root=Path.Combine(Path.GetTempPath(),"PCasa-WatcherFence-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var db=new LocalDatabase(Path.Combine(root,"pcasa.db"));
            db.Initialize();
            var folders=new FolderRepository(db);
            var path=Path.Combine(root,"photos");
            Directory.CreateDirectory(path);
            folders.Add(path);
            var owner=folders.GetAll().Single();
            var change=new BackgroundFolderChange(owner.Id,Path.Combine(path,"test.jpg"),
                BackgroundFolderChangeKind.ScanFile,false,true);
            if(folders.TryAcceptWatcherChange("watcher-live",change) is null)
                throw new Exception("Current watcher owner was rejected.");
            if(folders.TryAcceptWatcherChange("watcher-other",change with {Path=Path.Combine(root,"other.jpg")}) is not null)
                throw new Exception("A stale watcher outside its live root was accepted.");
            folders.Remove(owner.Id);
            if(folders.TryAcceptWatcherChange("watcher-retired",change) is not null||
                folders.GetPendingAutomaticChange("watcher-retired") is not null)
                throw new Exception("A retired watcher recreated a queue entry.");
        }
        finally
        {
            // Disposed SQLite connections can retain Windows file handles
            // in the connection pool. Release them before deleting the fixture.
            SqliteConnection.ClearAllPools();
            Directory.Delete(root,true);
        }
    }

    public static void FailureProjection()=>FailureProjectionAsync().GetAwaiter().GetResult();

    private static async Task FailureProjectionAsync()
    {
        var root=Path.Combine(Path.GetTempPath(),"PCasa-CopyFailure-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var db=new LocalDatabase(Path.Combine(root,"pcasa.db"));
            db.Initialize();
            var source=Path.Combine(root,"source");
            var target=Path.Combine(root,"target");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(target);
            var key=NewKey();
            var payload=System.Text.Json.JsonSerializer.Serialize(new{Source=source,Target=target});
            SchedulerTaskPackage Build(string id,string json)
            {
                var package=new SchedulerTaskPackage(id);
                package.AddStep(token=>
                {
                    FolderTreeCopyService.PrepareProgressiveTarget(source,target,id,false,token);
                    return Task.CompletedTask;
                });
                return package;
            }
            void CheckError(PCasaScheduler scheduler)
            {
                var journal=DurablePackageJournal.OpenExisting(db);
                var persisted=journal.Pending().Single(row=>row.Key==key);
                if(persisted.State!="deferred"||persisted.RetryAfterUtc is not null)
                    throw new Exception("Copy collision was not durably parked for manual retry.");
                var view=new SchedulerTaskView(scheduler,db,false,false,false,false,false);
                var rows=view.Snapshot(Array.Empty<PCasa.App.AutomaticScanTask>(),false).Rows;
                var row=rows.Single(item=>item.Key==key);
                if(row.Status!="Fehler"||!row.Durable||!row.Retryable||
                    !row.Directory.Contains(target,StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Persisted copy failure is not actionable in the task projection.");
            }
            await using(var first=new PCasaScheduler())
            {
                first.EnableDurablePackages(db);
                first.RegisterDurablePackageType("folder-copy-v2",Build);
                var done=await first.AdmitDurableRecipeAsync(key,"folder-copy-v2",payload,SchedulerPriority.ManualAction);
                try{await done;throw new Exception("Copy unexpectedly succeeded.");}
                catch(IOException){}
                CheckError(first);
            }
            await using(var reopened=new PCasaScheduler())
            {
                reopened.EnableDurablePackages(db);
                reopened.RegisterDurablePackageType("folder-copy-v2",Build);
                CheckError(reopened);
                Directory.Delete(target);
                if(!reopened.RetryDurableTask(key))throw new Exception("Persisted copy could not be retried.");
                var journal=DurablePackageJournal.OpenExisting(db);
                var timeout=DateTime.UtcNow.AddSeconds(12);
                while(journal.Pending().Any(row=>row.Key==key)&&DateTime.UtcNow<timeout)
                    await Task.Delay(20);
                if(journal.Pending().Any(row=>row.Key==key)||!Directory.Exists(target))
                    throw new Exception("Retried copy did not complete under its original identity.");
                FolderTreeCopyService.FinishProgressiveTarget(target,key);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root,true);
        }
    }
}
