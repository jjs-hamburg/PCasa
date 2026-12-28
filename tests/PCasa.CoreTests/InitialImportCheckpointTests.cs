using PCasa.App.Data;
using PCasa.App.Services;

internal static class InitialImportCheckpointTests
{
    public static void Run(string parent)
    {
        var root=Directory.CreateDirectory(Path.Combine(parent,"initial-import-checkpoints")).FullName;
        var photos=Directory.CreateDirectory(Path.Combine(root,"photos")).FullName;
        var child=Directory.CreateDirectory(Path.Combine(photos,"child")).FullName;
        var db=new LocalDatabase(Path.Combine(root,"catalog.db"));
        db.Initialize();
        var folders=new FolderRepository(db);folders.Add(photos);
        var owner=folders.GetAll().Single();
        var generation=folders.GetSourceState(owner.CanonicalPath)!.Value.Generation;
        // An imported receipt can belong to a different generation lineage.
        // The live generation, not a numerically larger stale receipt, owns
        // the next write. Keep progress monotonic only within that lineage.
        if(!folders.SaveDirectoryFirstPass(owner.Id,generation,child,"z.jpg",false) ||
           !folders.SaveImportFrontier(owner.Id,generation,photos,new[]{child}))
            throw new Exception("Could not seed first-pass receipts.");
        using(var c=db.OpenConnection())
        using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="UPDATE scan_directory_first_pass SET source_generation=source_generation+100,completed=1; "+
                "UPDATE scan_import_frontier SET source_generation=source_generation+100;";
            cmd.ExecuteNonQuery();
        }
        if(!folders.SaveDirectoryFirstPass(owner.Id,generation,child,"b.jpg",false) ||
           folders.IsFirstPassDirectoryComplete(owner.Id,generation,child) ||
           folders.GetDirectoryFirstPass(owner.Id,generation,photos).Cursors[child]!="b.jpg" ||
           !folders.SaveDirectoryFirstPass(owner.Id,generation,child,"a.jpg",false) ||
           folders.GetDirectoryFirstPass(owner.Id,generation,photos).Cursors[child]!="b.jpg" ||
           !folders.SaveImportFrontier(owner.Id,generation,photos,Array.Empty<string>()) ||
           folders.GetImportFrontier(owner.Id,generation,photos)?.Length!=0)
            throw new Exception("First-pass checkpoint recovery or monotonic cursor failed.");
        if(folders.SaveDirectoryFirstPass(owner.Id,generation+100,child,null,true) ||
           folders.SaveImportFrontier(owner.Id,generation+100,photos,new[]{child}))
            throw new Exception("Retired source generation accepted a checkpoint.");
        if(!folders.SaveDirectoryFirstPass(owner.Id,generation,child,null,true))
            throw new Exception("Current directory completion failed.");
        if(folders.GetCompletedInitialImportRootIds().Contains(owner.Id) ||
           !folders.SetPendingFirstImportPaused(owner.Id,true) ||
           folders.GetCompletedInitialImportRootIds().Contains(owner.Id) ||
           folders.GetPendingInitialImportPath(owner.Id)!=photos ||
           !folders.DeletePendingFirstImport(owner.Id) ||
           folders.GetPendingInitialImportPath(owner.Id) is not null ||
           folders.GetCompletedInitialImportRootIds().Contains(owner.Id) ||
           !folders.IsFirstPassDirectoryComplete(owner.Id,generation,child))
            throw new Exception("Paused/deleted import falsely completed or lost directory receipts.");
        var tracker=new FolderScanStatusTracker();
        tracker.Set(photos,"Working",recursive:true);
        tracker.Set(child,"Ready");
        tracker.FinishActivity(photos,"Pending",recursive:true);
        if(tracker.Get(photos)?.Code!="Pending")throw new Exception("Stopped working state remained active.");
        tracker.FinishActivity(photos,null);
        if(tracker.Get(photos)?.Code is "Working" or "Pending" || tracker.Get(child)?.Code!="Ready")
            throw new Exception("Deleting activity retained clocks or erased verified children.");
        if(!folders.CompleteInitialScan(owner.Id,generation,folders.GetScanEpoch(owner.CanonicalPath)) ||
           !folders.GetCompletedInitialImportRootIds().Contains(owner.Id))
            throw new Exception("True completed import was not recognized.");
        Console.WriteLine("Initial-import generation fences, deleted/paused state and status receipts passed.");
    }
}
