using PCasa.App.Data;
using PCasa.App.Services;
using PCasa.App.Services;

internal static class FaceReanalysisTests
{
    public static void Run(string parent)
    {
        var db=new LocalDatabase(Path.Combine(parent,"face-reanalysis.db"));
        db.Initialize();
        var root=Path.Combine(parent,"face-reanalysis");Directory.CreateDirectory(root);
        var folders=new FolderRepository(db);folders.Add(root);
        var catalog=new FaceCatalogRepository(db);
        catalog.SetFolderEnabled(folders.GetAll().Single().Id,root,true);
        using(var c=db.OpenConnection())
        using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                  file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc,content_sha256)
                VALUES(1,$owner,$path,$path,'a.jpg','.jpg',1,1,100,100,'','now',X'01');
                """;
            cmd.Parameters.AddWithValue("$owner",folders.GetAll().Single().Id);
            cmd.Parameters.AddWithValue("$path",Path.Combine(root,"a.jpg"));
            cmd.ExecuteNonQuery();
        }
        void Exec(string sql)
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();
            cmd.CommandText=sql;cmd.ExecuteNonQuery();
        }
        long Scalar(string sql)
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();
            cmd.CommandText=sql;return Convert.ToInt64(cmd.ExecuteScalar());
        }
        var a=Enumerable.Repeat(1f/16,256).ToArray();
        var b=a.Select(x=>-x).ToArray();
        FaceCatalogRepository.Observation Obs(float[] v,double x)=>new(x,0.1,0.2,0.2,0.9,v);
        var oldPixels=new byte[32];
        var people=new FacePersonOperations(db);
        Check(catalog.TryComplete(catalog.TryBegin(1)!,"test",oldPixels,new[]{Obs(a,0.1),Obs(b,0.6)}),"initial");
        var first=people.ImageFaces(1)[0];var second=people.ImageFaces(1)[1];
        people.Register("Anna",unknownGroupId:first.PersonId);
        people.Confirm(new[]{new FacePersonOperations.Selection(first.Id,first.PersonId,first.State)});
        people.Ignore(new[]{new FacePersonOperations.Selection(second.Id,second.PersonId,second.State)});
        Exec("UPDATE images SET file_size=2 WHERE id=1");
        Check(catalog.TryBegin(1) is null,"Metadata-only write must not trigger analysis");
        Exec("UPDATE images SET content_sha256=X'02',indexed_utc='next' WHERE id=1");
        Check(catalog.TryBegin(1) is null&&people.ImageFaces(1).Count==2&&
              people.ImageFaces(1)[0].Id==first.Id&&
              people.ImageIds(first.PersonId!.Value).Count==1&&
              Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='face_reanalysis'")==0,
              "Changed bytes must not schedule recognition or hide existing faces");
        var request=DateTime.UtcNow.ToString("O");
        var stale=catalog.TryBegin(1,request,allowDisabledFolder:true)!;
        Exec("UPDATE images SET content_sha256=X'03',indexed_utc='next2',width=90 WHERE id=1");
        Check(!catalog.TryComplete(stale,"test",oldPixels,Array.Empty<FaceCatalogRepository.Observation>()),
              "A running explicit analysis still rejects stale source tickets");
        Check(people.ImageFaces(1).Count==2&&people.ImageFaces(1)[0].Id==first.Id,
              "A stale inference result cannot change existing decisions");
        // Upgrade a legacy catalog carrying an automatically hidden analysis.
        const string pendingKey="face-legacy:pending";
        new DurablePackageJournal(db).Put(pendingKey,"face-analysis-v1","{}",
            SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        Exec("CREATE TABLE face_reanalysis(image_id INTEGER PRIMARY KEY REFERENCES face_analysis(image_id) ON DELETE CASCADE, revision INTEGER NOT NULL DEFAULT 1); "+
             "INSERT INTO face_reanalysis(image_id,revision) VALUES(1,7); "+
             "CREATE TRIGGER face_mark_content_change AFTER UPDATE OF content_sha256 ON images "+
             "BEGIN INSERT OR IGNORE INTO face_reanalysis(image_id,revision) VALUES(NEW.id,1); END;");
        Exec("INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES('catalog-schema-ready-v26:"+Scalar("PRAGMA schema_version")+"')");
        db.Initialize();
        db.Initialize();
        Check(new DurablePackageJournal(db).Pending().Any(row=>row.Key==pendingKey),
              "Migration preserves the durable request identity");
        Check(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='face_reanalysis'")==0&&
              Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name='face_mark_content_change'")==0&&
              people.ImageFaces(1).Count==2&&people.ImageFaces(1)[0].Id==first.Id,
              "Upgrade restores stored decisions and removes the obsolete trigger");
        Exec("UPDATE images SET content_sha256=X'04' WHERE id=1");
        Check(catalog.TryBegin(1) is null&&people.ImageFaces(1).Count==2,
              "Future revisions do not invalidate faces after upgrade");
        catalog.SetFolderEnabled(folders.GetAll().Single().Id,root,false);
        Check(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='face_reanalysis'")==0&&Scalar("SELECT COUNT(*) FROM face_vector_buckets")==0,
              "Explicit disable retains its existing cleanup contract");
        ExplicitReset(parent);
        SelectedDirectoryRebase(parent);
    }

    private static void SelectedDirectoryRebase(string parent)
    {
        var db=new LocalDatabase(Path.Combine(parent,"face-rebase.db"));
        db.Initialize();
        var root=Path.Combine(parent,"face-rebase");
        var a=Path.Combine(root,"A");
        var b=Path.Combine(root,"B");
        var target=Path.Combine(root,"B-renamed");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        var folders=new FolderRepository(db);
        folders.Add(root);
        var owner=folders.GetAll().Single().Id;
        var catalog=new FaceCatalogRepository(db);
        catalog.SwitchToSelectedAnalysis();
        using(var c=db.OpenConnection())
        using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                    file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES(1,$owner,$a,$a,'a.jpg','.jpg',1,1,100,100,'','now'),
                      (2,$owner,$b,$b,'b.jpg','.jpg',1,1,100,100,'','now');
                """;
            cmd.Parameters.AddWithValue("$owner",owner);
            cmd.Parameters.AddWithValue("$a",Path.Combine(a,"a.jpg"));
            cmd.Parameters.AddWithValue("$b",Path.Combine(b,"b.jpg"));
            cmd.ExecuteNonQuery();
        }
        var request=DateTime.UtcNow.ToString("O");
        var unaffected=catalog.TryBegin(1,request,true)!;
        var moved=catalog.TryBegin(2,request,true)!;
        Directory.Move(b,target);
        new CatalogRenameService(db).RebaseDirectory(b,target,b,target);
        var noFaces=Array.Empty<FaceCatalogRepository.Observation>();
        Check(catalog.TryComplete(unaffected,"test",new byte[32],noFaces),
            "An unrelated directory move must not invalidate a selected analysis");
        Check(!catalog.TryComplete(moved,"test",new byte[32],noFaces),
            "A moved source must reject its stale path-bound ticket");
        var fresh=catalog.TryBegin(2,request,true)!;
        Check(fresh.LocalPath==Path.Combine(target,"b.jpg")&&
            catalog.TryComplete(fresh,"test",new byte[32],noFaces),
            "The same selected request can complete for its current source");
    }

    private static void ExplicitReset(string parent)
    {
        var db=new LocalDatabase(Path.Combine(parent,"face-explicit-reset.db"));
        db.Initialize();
        var root=Path.Combine(parent,"face-explicit-reset");Directory.CreateDirectory(root);
        var folders=new FolderRepository(db);folders.Add(root);
        var owner=folders.GetAll().Single().Id;
        var catalog=new FaceCatalogRepository(db);
        var ops=new FacePersonOperations(db,tagConfirmed:true);
        var tags=new TagCatalogOperations(db,_=>null);
        for(int i=1;i<=3;i++)
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                    file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES($id,$owner,$path,$path,$name,'.jpg',1,1,100,100,'','now');
                INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks) VALUES($id,$words,1);
                """;
            cmd.Parameters.AddWithValue("$id",i);cmd.Parameters.AddWithValue("$owner",owner);
            cmd.Parameters.AddWithValue("$path",Path.Combine(root,i+".jpg"));
            cmd.Parameters.AddWithValue("$name",i+".jpg");cmd.Parameters.AddWithValue("$words",i==1?"Legacy person\nScenery":"");
            cmd.ExecuteNonQuery();
        }
        void Exec(string sql)
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.ExecuteNonQuery();
        }
        long Scalar(string sql)
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();cmd.CommandText=sql;return Convert.ToInt64(cmd.ExecuteScalar());
        }
        string Text(string sql)
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();cmd.CommandText=sql;return (string?)cmd.ExecuteScalar()??"";
        }
        FaceCatalogRepository.AnalysisTicket Ticket(long id,string request)=>catalog.TryBegin(id,request,allowDisabledFolder:true)!;
        FacePersonOperations.Selection Sel(FacePersonOperations.Face f)=>new(f.Id,f.PersonId,f.State);
        var a=Enumerable.Repeat(1f/16,256).ToArray();
        var b=a.Select(x=>-x).ToArray();
        var d=Enumerable.Range(0,256).Select(i=>i%2==0?1f/16:-1f/16).ToArray();
        var e=d.Select(x=>-x).ToArray();
        FaceCatalogRepository.Observation Obs(float[] v,double x)=>new(x,.1,.15,.15,.99,v);
        var pixels=new byte[32];
        var detected=new[]{Obs(a,.05),Obs(b,.25),Obs(d,.45),Obs(e,.65)};
        Check(catalog.TryComplete(Ticket(1,DateTime.UtcNow.ToString("O")),"test",pixels,detected),"Initial explicit analysis");
        var old=ops.ImageFaces(1).ToArray();
        var generated=ops.Register("Generated person");
        var manual=ops.Register("Manual person");
        var legacy=ops.Register("Legacy person");
        ops.Assign(new[]{Sel(old[0])},generated);
        ops.Assign(new[]{Sel(old[1])},manual);
        // Explicit manual confirmation of an already present keyword
        // supersedes the earlier exclusive face origin even without a write.
        tags.QueueTagEdit(new[]{1L},"Manual person",false);
        ops.Assign(new[]{Sel(old[2])},legacy);
        ops.Ignore(new[]{Sel(old[3])});
        Check(Scalar("SELECT COUNT(*) FROM face_generated_tags WHERE image_id=1 AND tag_key='GENERATED PERSON'")==1&&
            Scalar("SELECT COUNT(*) FROM face_generated_tags WHERE image_id=1 AND tag_key IN ('LEGACY PERSON','MANUAL PERSON')")==0,
            "Only a newly inserted exclusive face keyword is owned");
        // A genuine old reference on another selected image must not
        // determine the fresh identity of image 1.
        Check(catalog.TryComplete(Ticket(2,DateTime.UtcNow.ToString("O")),"test",pixels,new[]{Obs(a,.05)}),"Second selected reference");
        ops.Assign(new[]{Sel(ops.ImageFaces(2).Single())},generated);
        var reference=ops.ImageFaces(2).Single();
        Check(catalog.TryComplete(Ticket(3,DateTime.UtcNow.ToString("O")),"test",pixels,new[]{Obs(b,.25)}),"Unselected reference");
        ops.Assign(new[]{Sel(ops.ImageFaces(3).Single())},manual);
        var unrelated=ops.ImageFaces(3).Single();
        Exec($"INSERT INTO face_rejected_assignments(face_id,person_id) VALUES({old[0].Id},{manual})");
        Exec($"INSERT INTO face_external_links(person_id,provider,source_key,external_id) VALUES({generated},'gedcom','tree','I1')");
        // Fixture: original writes for the existing keywords are already
        // complete. Any new pending row must result from the next decision,
        // never from recognition or an identical reconfirmation.
        Exec("DELETE FROM pending_tag_edits WHERE image_id=1");
        var oldGeneration=Text("SELECT generation FROM face_explicit_reset_generation WHERE image_id=1");
        var request=DateTime.UtcNow.ToString("O");
        var ticket=Ticket(1,request);
        Check(!catalog.AllSelectedAnalysisCompleted(new[]{1L,2L},request),
            "Old analysis receipts do not satisfy the new selection");
        Check(ops.SelectedFaces(new[]{1L},Array.Empty<long>(),allPhotoFaces:true,minimumCompletedUtc:request).Count==0,
            "No old face is visible in the new request");
        try
        {
            catalog.TryComplete(ticket,"test",pixels,detected,new CancellationToken(true));
            throw new Exception("Cancellation expected");
        }
        catch(OperationCanceledException){}
        Check(ops.ImageFaces(1).Select(f=>f.Id).SequenceEqual(old.Select(f=>f.Id))&&
            tags.GetKeywordsForSelection(new[]{1L})[1].Contains("Generated person")&&
            Text("SELECT generation FROM face_explicit_reset_generation WHERE image_id=1")==oldGeneration,
            "Canceled inference leaves the old result, tags and crop generation intact");
        Check(catalog.TryComplete(ticket,"test",pixels,detected,resetScopeJson:"[1,2]"),"Fresh reset of identical pixels");
        var fresh=ops.ImageFaces(1).ToArray();
        Check(catalog.AllSelectedAnalysisCompleted(new[]{1L},request)&&
            !catalog.AllSelectedAnalysisCompleted(new[]{1L,2L},request),
            "Partial completion is not final for the full selection");
        Check(fresh.Length==4&&fresh.All(f=>f.State==FaceAssignmentState.Automatic)&&
            !fresh.Any(f=>old.Any(o=>o.Id==f.Id)),"All confirmed, corrected and ignored face records replaced");
        Check(fresh.Single(f=>f.X==.05).PersonId!=generated&&fresh.Single(f=>f.X==.25).PersonId==manual,
            "Old selected references excluded; unselected confirmed references still usable");
        Check(ops.SelectedFaces(new[]{1L},Array.Empty<long>(),reviewOnly:true,minimumCompletedUtc:request).Count==4,
            "Every fresh face is reviewable");
        Check(Scalar($"SELECT COUNT(*) FROM face_rejected_assignments WHERE face_id={old[0].Id}")==0&&
            Scalar($"SELECT COUNT(*) FROM face_vector_buckets WHERE face_id IN ({string.Join(",",old.Select(f=>f.Id))})")==0,
            "Old rejection and vector receipts cascade");
        var words=tags.GetKeywordsForSelection(new[]{1L})[1];
        Check(words.SetEquals(new[]{"Legacy person","Manual person","Generated person","Scenery"})&&
            tags.PendingEditsForImage(1).Count==0,
            "Recognition alone must not change any keyword or create a write intent");
        Check(Scalar("SELECT COUNT(*) FROM face_generated_tags WHERE image_id=1")==1&&
            Scalar("SELECT COUNT(*) FROM face_manual_tags WHERE image_id=1 AND tag_key='MANUAL PERSON'")==1,
            "Both exclusive face and manual provenance survive the reset");
        Check(ops.ImageFaces(2).Single()==reference&&ops.ImageFaces(3).Single()==unrelated&&
            ops.FindRegistered("Generated person")==generated&&
            Scalar($"SELECT COUNT(*) FROM face_external_links WHERE person_id={generated}")==1,
            "Other images, registered person and external link unchanged");
        var generation=Text("SELECT generation FROM face_explicit_reset_generation WHERE image_id=1");
        Check(generation.Length>0&&generation!=oldGeneration,"Explicit reset gets a fresh crop generation");
        Check(catalog.TryBegin(1,request,true) is null&&!catalog.TryComplete(ticket,"test",pixels,detected),
            "Interrupted job replay cannot reset a committed image again");
        // Confirm the same exclusive name and finish all four faces.
        // Neither the intermediate nor the final decision may remove and
        // recreate the existing keyword.
        ops.Assign(new[]{Sel(fresh[0])},generated);
        ops.Assign(new[]{Sel(fresh[1])},manual);
        ops.Assign(new[]{Sel(fresh[2])},legacy);
        ops.Ignore(new[]{Sel(fresh[3])});
        Check(tags.GetKeywordsForSelection(new[]{1L})[1].SetEquals(words)&&
            tags.PendingEditsForImage(1).Count==0&&
            Scalar("SELECT COUNT(*) FROM face_generated_tags WHERE image_id=1")==1,
            "Identical reassignment must produce zero source writes and retain exclusive provenance");

        Check(catalog.TryComplete(Ticket(1,DateTime.UtcNow.ToString("O")),"test",pixels,detected),
            "Second reset");
        var changed=ops.ImageFaces(1).ToArray();
        var replacement=ops.Register("Replacement person");
        ops.Assign(new[]{Sel(changed[0])},replacement);
        Check(tags.GetKeywordsForSelection(new[]{1L})[1].Contains("Generated person")&&
            !tags.PendingEditsForImage(1).Any(x=>!x.Present),
            "A partial decision cannot remove an old tag while other faces are unresolved");
        ops.Assign(new[]{Sel(changed[1])},manual);
        ops.Assign(new[]{Sel(changed[2])},legacy);
        ops.DeleteObservations(new[]{Sel(changed[3])});
        var after=tags.GetKeywordsForSelection(new[]{1L})[1];
        var intents=tags.PendingEditsForImage(1);
        Check(after.SetEquals(new[]{"Legacy person","Manual person","Replacement person","Scenery"})&&
            intents.Count==2&&intents.Any(x=>x.Tag=="Generated person"&&!x.Present)&&
            intents.Any(x=>x.Tag=="Replacement person"&&x.Present),
            "Final decision queues only the actual old/new keyword difference");
        Check(Scalar("SELECT COUNT(*) FROM face_generated_tags WHERE image_id=1 AND tag_key='REPLACEMENT PERSON'")==1&&
            Scalar("SELECT COUNT(*) FROM face_generated_tags WHERE image_id=1 AND tag_key='GENERATED PERSON'")==0,
            "Reconciliation retains only current exclusive ownership");

        var zeroRequest=DateTime.UtcNow.ToString("O");
        Check(catalog.TryComplete(Ticket(1,zeroRequest),"test",pixels,Array.Empty<FaceCatalogRepository.Observation>()),
            "Successful zero-face result also replaces previous recognition");
        Check(catalog.AllSelectedAnalysisCompleted(new[]{1L},zeroRequest)&&
            !catalog.AllSelectedAnalysisCompleted(new[]{1L,999L},zeroRequest),
            "Zero-face receipts are valid; missing source receipts are not");
        Check(ops.ImageFaces(1).Count==0&&tags.GetKeywordsForSelection(new[]{1L})[1].SetEquals(after)&&
            tags.PendingEditsForImage(1).SequenceEqual(intents)&&
            Scalar("SELECT COUNT(*) FROM face_analysis WHERE image_id=1")==1,
            "Zero-face recognition leaves all keywords and pending intents unchanged");

        // Global deletion is intentionally different from per-photo reanalysis:
        // preserve every accepted keyword, pending metadata edit, named identity and external link.
        var register=new PersonRegister(db);
        Check(register.SetPortrait(replacement,1),"Select a title image before global deletion");
        register.SetLink(replacement,new PersonRegister.Link("gedcom","test-source","test-person"));
        var beforeClear=tags.GetKeywordsForSelection(new[]{1L,2L,3L});
        var pendingBefore=tags.PendingEditsForImage(1).ToArray();
        // Scoped deletion must preserve other photos and defeat an older
        // request even if it is replayed after its original ticket disappeared.
        var scopedRequest=DateTime.UtcNow.ToString("O");
        var scopedTicket=Ticket(1,scopedRequest);
        var otherFaces=ops.ImageFaces(3).ToArray();
        catalog.ClearRecognitionData(new[]{1L});
        Check(!catalog.HasRecognitionData(new[]{1L})&&catalog.HasRecognitionData(new[]{3L})&&
            ops.ImageFaces(3).SequenceEqual(otherFaces),"Scoped deletion leaves other images unchanged");
        Check(catalog.TryBegin(1,scopedRequest,true) is null&&
            (scopedTicket is null||!catalog.TryComplete(scopedTicket,"test",pixels,detected)),
            "Scoped deletion fences older requests and tickets");
        Check(catalog.TryBegin(1,DateTime.UtcNow.AddSeconds(1).ToString("O"),true) is not null,
            "A later explicit recognition request is permitted");
        Check(register.ReadSelectedPortrait(replacement)?.ImageId==1&&
            tags.GetKeywordsForSelection(new[]{1L})[1].SetEquals(beforeClear[1])&&
            tags.PendingEditsForImage(1).SequenceEqual(pendingBefore),
            "Scoped deletion keeps accepted tags, metadata writes and selected portrait");
        var ticketBeforeClear=Ticket(2,DateTime.UtcNow.AddSeconds(1).ToString("O"));
        catalog.ClearRecognitionData();
        Check(Scalar("SELECT COUNT(*) FROM face_observations")==0&&
            Scalar("SELECT COUNT(*) FROM face_analysis")==0&&Scalar("SELECT COUNT(*) FROM face_vector_buckets")==0&&
            Scalar("SELECT COUNT(*) FROM face_generated_tags")==0&&Scalar("SELECT COUNT(*) FROM face_ignored_people")==0&&
            Scalar("SELECT COUNT(*) FROM face_people WHERE tag_key IS NULL")==0,"Global deletion removes all derived recognition");
        Check(!catalog.TryComplete(ticketBeforeClear,"test",pixels,detected),"Global deletion fences a pre-reset analysis ticket");
        var afterClear=tags.GetKeywordsForSelection(new[]{1L,2L,3L});
        Check(beforeClear.All(kv=>afterClear[kv.Key].SetEquals(kv.Value))&&
            tags.PendingEditsForImage(1).SequenceEqual(pendingBefore),"Global deletion preserves keywords and accepted metadata writes");
        Check(register.ReadSelectedPortrait(replacement)?.ImageId==1&&
            register.LinkedPeople("test-source").GetValueOrDefault("test-person")==replacement,
            "Global deletion preserves registered person title image and GEDCOM link");
        var jens=ops.Register("Jens-Jürgen");var juergen=ops.Register("Jürgen");
        Exec("UPDATE image_tags SET keywords='Jens-Jürgen'||char(10)||'Jürgen' WHERE image_id=3");
        var normal=tags.SuggestExistingTags("Jürgen");
        var names=tags.SuggestExistingTags("Jürgen",registeredPeopleOnly:true);
        Check(normal.Count>=2&&names.Count>=2&&normal[0]=="Jürgen"&&names[0]=="Jürgen"&&
            names.Contains("Jens-Jürgen"),"Person and tag suggestions share prefix-first ranking");
        Check(register.CanSetPortrait(jens,3)&&register.CanSetPortrait(juergen,3)&&
            !register.CanSetPortrait(juergen,1),"Direct title-image membership is exact and image-scoped");
    }
    private static void Check(bool condition,string reason)
    {
        if(!condition)throw new Exception("Face reanalysis: "+reason);
    }
}
