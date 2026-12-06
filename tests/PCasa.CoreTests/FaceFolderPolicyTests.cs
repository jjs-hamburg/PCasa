using PCasa.App.Data;
using Microsoft.Data.Sqlite;
using PCasa.App.Services;

internal static class FaceFolderPolicyTests
{
    public static async Task Run(string parent)
    {
        CheckOneTimeCleanup(parent);
        var db = new LocalDatabase(Path.Combine(parent,"face-policy.db"));
        db.Initialize();
        db.Initialize();
        var root = Path.Combine(parent,"face-photos");
        var disabled = Path.Combine(root,"Album");
        var exception = Path.Combine(disabled,"Keep");
        var sibling = Path.Combine(root,"Albums");
        Directory.CreateDirectory(root);
        var folders = new FolderRepository(db);
        folders.Add(root);
        var id = folders.GetAll().Single().Id;
        var faces = new FaceCatalogRepository(db);
        Check(!faces.ReadPolicy().IsEnabled(root),"Default must be off");
        faces.SetFolderEnabled(id,root,true);
        faces.SetFolderEnabled(id,exception,true);
        var before = faces.ReadPolicy();
        Check(before.IsEnabled(disabled) && before.IsEnabled(sibling),"Inheritance");
        using (var c = db.OpenConnection())
        {
            Exec(c,"INSERT INTO face_people(id,tag_key,tag) VALUES(1,'ANNA','Anna'),(2,NULL,NULL),(3,NULL,NULL)");
            Exec(c,"INSERT INTO face_external_links VALUES(1,'gedcom','tree','P1')");
            AddImage(c,id,1,Path.Combine(disabled,"a.jpg"),1);
            AddImage(c,id,2,Path.Combine(disabled,"b.jpg"),2);
            AddImage(c,id,3,Path.Combine(exception,"c.jpg"),3);
            AddImage(c,id,4,Path.Combine(sibling,"d.jpg"),1);
            AddImage(c,id,5,Path.Combine(disabled,"empty.jpg"),null);
            Exec(c,"INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks) VALUES(1,'Anna',1)");
            Exec(c,"INSERT INTO face_rejected_assignments VALUES(2,1)");
        }
        // A reconnect releases failures below the exact catalog path, not
        // adjacent sibling names, and needs no existing source directories.
        using (var c=db.OpenConnection())
            Exec(c,"INSERT INTO face_source_failures VALUES(1,1,1,'now',0,'offline'),(3,1,1,'now',0,'offline'),(4,1,1,'now',0,'offline')");
        Check(faces.ReleaseSourceFailures(disabled)==2,"Reconnect releases exact subtree, including nested directory");
        using (var c=db.OpenConnection())
        {
            Check(Count(c,"face_source_failures")==1,"Adjacent sibling failure must survive reconnect");
            Exec(c,"DELETE FROM face_source_failures");
        }
        Check(faces.SetFolderEnabled(id,disabled,false)==3,"Must remove both faces and no-face receipt");
        var after = new FaceCatalogRepository(db).ReadPolicy();
        Check(after.HasEnabledAtOrBelow(disabled), "Disabled parent with enabled child is eligible for recursive analysis");
        Check(!after.HasEnabledAtOrBelow(Path.Combine(disabled,"NoException")), "Disabled leaf is not eligible");
        Check(after.Revision>before.Revision && !after.IsEnabled(disabled) &&
            after.IsEnabled(exception) && after.IsEnabled(sibling),"Child overrides, boundary, restart");
        using (var c = db.OpenConnection())
        {
            Check(Count(c,"face_analysis")==2 && Count(c,"face_observations")==2,"Unrelated results survive");
            Check(Count(c,"face_people")==2 && Count(c,"face_external_links")==1 &&
                Count(c,"face_rejected_assignments")==0 && Count(c,"image_tags")==1,"Only orphan unknowns and face relations removed");
            Check(Count(c,"images")==5,"Never delete catalog photos");
            Exec(c,"DELETE FROM images WHERE id=3");
            Check(Count(c,"face_people")==1 && Count(c,"face_analysis")==1,"Image deletion cascades");
        }
        faces.SetFolderEnabled(id,disabled,true);
        Check(faces.ReadPolicy().IsEnabled(disabled),"Re-enable");
        using (var c=db.OpenConnection())
            Check(Count(c,"face_analysis")==1,"Re-enable must not resurrect data");

        var pending=faces.Pending(0,2);
        Check(pending.Select(x=>x.ImageId).SequenceEqual(new long[]{1,2}),"Bounded pending page");
        Check(faces.Pending(2,2).Select(x=>x.ImageId).SequenceEqual(new long[]{5}),"Keyset skips completed images");
        var stale=pending[0];
        faces.SetFolderEnabled(id,disabled,false);
        faces.SetFolderEnabled(id,disabled,true);
        var pixelHash=new byte[32];
        var sample=new FaceCatalogRepository.Observation(0.1,0.1,0.5,0.5,0.9,new float[]{0.1f,0.2f});
        Check(!faces.TryComplete(stale,"test",pixelHash,new[]{sample}),"Reject result across disable/re-enable");
        var ticket=faces.TryBegin(1)!;
        Check(faces.TryComplete(ticket,"test",pixelHash,new[]{sample}),"Commit one observation");
        Check(!faces.TryComplete(ticket,"test",pixelHash,new[]{sample}),"Duplicate analysis cannot overwrite");
        var empty=faces.TryBegin(2)!;
        Check(faces.TryComplete(empty,"test",pixelHash,Array.Empty<FaceCatalogRepository.Observation>()),"Commit zero-face receipt");
        Check(faces.TryBegin(2) is null,"Zero-face result is complete");
        var changed=faces.TryBegin(5)!;
        using(var c=db.OpenConnection())
            Exec(c,"UPDATE images SET modified_utc_ticks=2 WHERE id=5");
        Check(!faces.TryComplete(changed,"test",pixelHash,new[]{sample}),"Reject stale source");
        var canceled=faces.TryBegin(5)!;
        try
        {
            faces.TryComplete(canceled,"test",pixelHash,new[]{sample},new CancellationToken(true));
            throw new Exception("Canceled analysis succeeded");
        }
        catch(OperationCanceledException) { }
        Check(faces.TryBegin(5) is not null,"Canceled analysis remains pending");
        using(var c=db.OpenConnection())
            Check(Count(c,"face_analysis")==3 && Count(c,"face_observations")==2,"No partial or duplicate results");

        // Use the production durable scheduler and a deterministic model
        // adapter. No inference runtime or source files are required here.
        Check(faces.Pending(0,64,sibling,false).Count==0,"Scoped pending excludes other folders");
        Check(faces.Pending(0,64,disabled,false).Single().ImageId==5,"Exact folder scope");
        var inference=new FakeInference();
        await using(var scheduler=new PCasaScheduler())
        {
            scheduler.EnableDurablePackages(db);
            var jobs=new FaceAnalysisScheduler(scheduler,faces,inference);
            await jobs.EnqueueAsync(sibling,false,true).WaitAsync(TimeSpan.FromSeconds(10));
            Check(inference.Calls==0,"Unrelated folder not analyzed");
            await jobs.EnqueueAsync(disabled,false,true).WaitAsync(TimeSpan.FromSeconds(10));
            Check(inference.Calls==1 && faces.TryBegin(5) is null,"P0 durable backfill");
            await jobs.EnqueueAsync(disabled,false,true).WaitAsync(TimeSpan.FromSeconds(10));
            Check(inference.Calls==1,"Replay skips zero-face receipt");
            // An already analyzed photo must run the detector again even
            // when the pixel digest is identical. A zero-face receipt does
            // not prevent a later explicit request.
            inference.Result=new[]{sample};
            await jobs.EnqueueSelectedAsync(new[]{2L,2L}).WaitAsync(TimeSpan.FromSeconds(10));
            Check(inference.Calls==2&&new FacePersonOperations(db).ImageFaces(2).Count==1,
                "Forced analysis replaces the old zero-face result on identical pixels");
            var ops=new FacePersonOperations(db);
            var person=ops.Register("Manual name");
            var f=ops.ImageFaces(2).Single();
            ops.Assign(new[]{new FacePersonOperations.Selection(f.Id,f.PersonId,f.State)},person);
            inference.Result=new[]{sample,sample with {X=.65,Width=.25}};
            await jobs.EnqueueSelectedAsync(new[]{2L}).WaitAsync(TimeSpan.FromSeconds(10));
            var rerun=ops.ImageFaces(2);
            Check(inference.Calls==3&&rerun.Count==2&&rerun.All(x=>x.Id!=f.Id&&x.State==FaceAssignmentState.Automatic)&&
                ops.FindRegistered("Manual name")==person,
                "Forced analysis resets even matched manual faces but retains the registered person");
            var request=DateTime.UtcNow.ToString("O");
            var manual=faces.TryBegin(2,request)!;
            Check(faces.TryComplete(manual,"test",pixelHash,inference.Result),"Manual receipt commits");
            Check(faces.TryBegin(2,request) is null&&!faces.TryComplete(manual,"test",pixelHash,inference.Result),
                "Durable retry cannot repeat a completed selected-image request");
            Check(new DurablePackageJournal(db).Pending().Count==0,"No residual scheduler jobs");
        }
        faces.SetFolderEnabled(id,disabled,false);
        await using(var scheduler=new PCasaScheduler())
        {
            scheduler.EnableDurablePackages(db);
            var jobs=new FaceAnalysisScheduler(scheduler,faces,inference);
            await jobs.EnqueueAsync(disabled,false,true);
            await jobs.EnqueueSelectedAsync(new[]{2L});
            Check(inference.Calls==3,"Disabled scope never admitted");
        }

        // Staging is a pure projection: closing the manager without OK
        // does not change policy revision or discard face data.
        var persisted=faces.ReadPolicy();
        var staged=new Dictionary<string,bool>(StringComparer.OrdinalIgnoreCase)
        { [root]=false, [sibling]=true };
        var projection=persisted.WithOverrides(staged);
        Check(!projection.IsEnabled(root)&&projection.IsEnabled(sibling),
            "Staged rules use inheritance and explicit exceptions");
        Check(faces.ReadPolicy().Revision==persisted.Revision&&
            faces.ReadPolicy().IsEnabled(root),"Staging has no database effects");
        using(var c=db.OpenConnection())
            Check(Count(c,"face_analysis")==1,"Cancel leaves face results intact");
        var manager=new FolderManagerSelectionService(db);
        var choice=new FolderManagerSelection(new[]{new FolderManagerRootChoice(root,Array.Empty<string>(),false)},true);
        Check(manager.Apply(choice with {FaceRules=staged}),"Face-only selection is a change");
        Check(!faces.ReadPolicy().IsEnabled(root)&&faces.ReadPolicy().IsEnabled(sibling),
            "Final selection persisted");
        using(var c=db.OpenConnection())
            Check(Count(c,"face_analysis")==1,"Batch rule application preserves enabled child results");
        Check(!manager.Apply(choice with {FaceRules=staged}),"Identical selection is a no-op");
        staged[sibling]=false;
        Check(manager.Apply(choice with {FaceRules=staged}),"Disable last analyzed folder");
        using(var c=db.OpenConnection())
            Check(Count(c,"face_analysis")==0&&Count(c,"images")==4,
                "Accepted face rule removes only analysis, never images");
        // The earlier inheritance test explicitly enabled Album/Keep.
        // Its last image was deleted, but its rule deliberately survives.
        // First verify the disabled-directory exception with that rule
        // still present, then test a catalog with no enabled rules at all.
        var revisionBeforeManualAnalysis=faces.ReadPolicy().Revision;
        Check(faces.ReadPolicy().IsEnabled(exception)&&!faces.ReadPolicy().IsEnabled(disabled),
            "Empty child retains its explicit rule");
        await using(var scheduler=new PCasaScheduler())
        {
            scheduler.EnableDurablePackages(db);
            var jobs=new FaceAnalysisScheduler(scheduler,faces,inference);
            await jobs.EnqueueSelectedAsync(new[]{2L},allowDisabledFolder:true).WaitAsync(TimeSpan.FromSeconds(10));
            Check(inference.Calls==4,"Explicit disabled-folder selection runs inference");
            Check(faces.ReadPolicy().Revision==revisionBeforeManualAnalysis&&!faces.ReadPolicy().IsEnabled(disabled)&&faces.ReadPolicy().IsEnabled(exception),
                "Explicit selected-image exception does not change any folder rule");
            Check(new FacePersonOperations(db).ImageFaces(2).Count==2,"Manual disabled-folder result is visible");
            Check(faces.Pending(0,64).Count==0,"Manual exception never enables automatic admission");
            faces.SetFolderEnabled(id,disabled,false);
            Check(new FacePersonOperations(db).ImageFaces(2).Count==2,"Manual result survives disabled-folder cleanup");
            faces.SetFolderEnabled(id,exception,false);
            var allDisabled=faces.ReadPolicy();
            Check(!allDisabled.HasEnabledRules,"All explicit enabled rules are now disabled");
            await jobs.EnqueueSelectedAsync(new[]{5L},allowDisabledFolder:true).WaitAsync(TimeSpan.FromSeconds(10));
            Check(inference.Calls==5,"Explicit selection works even with no enabled folder rules");
            Check(faces.ReadPolicy().Revision==allDisabled.Revision&&!faces.ReadPolicy().HasEnabledRules,
                "Manual analysis never changes the folder policy");
            Check(new FacePersonOperations(db).ImageFaces(5).Count==2&&faces.Pending(0,64).Count==0,
                "Manual results are published without automatic admission");
            Check(new FacePersonOperations(db).ImageFaces(2).Count==2,"Previous manual result survived all-folder disable");
        }
    }

    private static void CheckOneTimeCleanup(string parent)
    {
        var db=new LocalDatabase(Path.Combine(parent,"face-cleanup.db"));db.Initialize();
        var root=Path.Combine(parent,"face-cleanup-photos");Directory.CreateDirectory(root);
        var folders=new FolderRepository(db);folders.Add(root);var owner=folders.GetAll().Single().Id;
        var catalog=new FaceCatalogRepository(db);
        using(var c=db.OpenConnection())
        {
            Exec(c,"INSERT INTO face_people(id,tag_key,tag) VALUES(1,'ANNA','Anna'),(2,NULL,NULL),(3,NULL,NULL)");
            Exec(c,"INSERT INTO face_ignored_people VALUES(3)");
            Exec(c,"INSERT INTO face_external_links VALUES(1,'gedcom','tree','P1')");
            for(int i=1;i<=6;i++)AddImage(c,owner,i,Path.Combine(root,i+".jpg"),i<=2?1:i<=4?2:3);
            // Named confirmed, named pending, unknown automatic, unknown
            // corrected, legacy ignored group, individually ignored.
            Exec(c,"UPDATE face_observations SET assignment_state=1 WHERE id=1; UPDATE face_observations SET assignment_state=2 WHERE id=4; UPDATE face_observations SET assignment_state=3,person_id=NULL WHERE id=6");
            Exec(c,"INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks) VALUES(1,'Anna',1)");
            Exec(c,"INSERT INTO face_vector_buckets VALUES(3,'test',0,1)");
        }
        catalog.SwitchToSelectedAnalysis();
        Check(catalog.ClearUnassignedOnce()==3,"Remove unknown and pending only");
        using(var c=db.OpenConnection())
        {
            Check(Count(c,"face_observations")==3&&Count(c,"face_people")==2,"Keep confirmed and both ignored forms");
            Check(Count(c,"face_analysis")==6&&Count(c,"images")==6&&Count(c,"image_tags")==1&&Count(c,"face_external_links")==1,"Keep receipts, photos, tags and links");
            Check(Count(c,"face_vector_buckets")==0,"Removed observations cascade to vectors");
            Exec(c,"INSERT INTO face_people(id,tag_key,tag) VALUES(4,NULL,NULL)");
            AddImage(c,owner,7,Path.Combine(root,"7.jpg"),4);
        }
        Check(new FaceCatalogRepository(db).ClearUnassignedOnce()==0,"Cleanup must not repeat after restart");
        using(var c=db.OpenConnection())Check(Count(c,"face_observations")==4,"New unknown survives restart");
    }

    private sealed class FakeInference : IFaceInference
    {
        public int Calls { get; private set; }
        public IReadOnlyList<FaceCatalogRepository.Observation> Result {get;set;}=Array.Empty<FaceCatalogRepository.Observation>();
        public FaceInferenceResult Analyze(FaceCatalogRepository.AnalysisTicket source,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            return new FaceInferenceResult("test",new byte[32],Result);
        }
    }

    private static void AddImage(SqliteConnection c,long root,long id,string path,long? person)
    {
        using var cmd=c.CreateCommand();
        cmd.CommandText="""
            INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
            VALUES($id,$root,$path,$path,$name,'.jpg',1,1,100,100,'','now');
            INSERT INTO face_analysis VALUES($id,'test',X'01','now');
            """;
        cmd.Parameters.AddWithValue("$id",id);
        cmd.Parameters.AddWithValue("$root",root);
        cmd.Parameters.AddWithValue("$path",path);
        cmd.Parameters.AddWithValue("$name",Path.GetFileName(path));
        cmd.ExecuteNonQuery();
        if (person is null) return;
        cmd.Parameters.Clear();
        cmd.CommandText="""
            INSERT INTO face_observations(id,image_id,person_id,x,y,width,height,detection_score,embedding)
            VALUES($id,$id,$person,0.1,0.1,0.5,0.5,0.9,X'01020304');
            """;
        cmd.Parameters.AddWithValue("$id",id);
        cmd.Parameters.AddWithValue("$person",person.Value);
        cmd.ExecuteNonQuery();
    }
    private static void Exec(SqliteConnection c,string sql)
    {
        using var cmd=c.CreateCommand();
        cmd.CommandText=sql;
        cmd.ExecuteNonQuery();
    }
    private static int Count(SqliteConnection c,string table)
    {
        using var cmd=c.CreateCommand();
        cmd.CommandText="SELECT COUNT(*) FROM "+table;
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
    private static void Check(bool condition,string description)
    {
        if (!condition) throw new Exception("Face policy: "+description);
    }
}
