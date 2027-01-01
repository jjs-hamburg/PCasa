using PCasa.App.Data;
using PCasa.App.Services;

internal static class PersonCatalogUpgradeTests
{
    internal static void Run(string parent)
    {
        VerifyFavoriteFolders(parent);
        var root=Path.Combine(parent,"person-upgrade");Directory.CreateDirectory(root);
        var path=Path.Combine(root,"catalog.db");
        var db=new LocalDatabase(path);db.Initialize();
        var folders=new FolderRepository(db);folders.Add(root);
        var owner=folders.GetAll().Single().Id;
        var catalog=new FaceCatalogRepository(db);catalog.SetFolderEnabled(owner,root,true);
        using(var c=db.OpenConnection())
        for(int i=1;i<=5;i++)
        {
            using var cmd=c.CreateCommand();
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                    file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES($id,$owner,$path,$path,$name,'.jpg',1,1,100,100,'','now');
                """;
            cmd.Parameters.AddWithValue("$id",i);cmd.Parameters.AddWithValue("$owner",owner);
            cmd.Parameters.AddWithValue("$path",Path.Combine(root,i+".jpg"));
            cmd.Parameters.AddWithValue("$name",i+".jpg");cmd.ExecuteNonQuery();
        }
        // Upgrade both the real prior ready receipt and a falsely-current
        // restored receipt; never let the fast path omit favorite storage.
        foreach(var marker in new[]{"catalog-schema-ready-v30:","catalog-schema-ready-v33:"})
        {
            using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="DROP TABLE image_favorites";cmd.ExecuteNonQuery();
                cmd.CommandText="PRAGMA schema_version";
                var cookie=Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key)";
                cmd.Parameters.AddWithValue("$key",marker+cookie);cmd.ExecuteNonQuery();
            }
            db=new LocalDatabase(path);db.Initialize();db.Initialize();
            var favorite=new FavoriteRepository(db);
            Check(favorite.ReadIds().Count==0,"Favorite migration creates empty storage");
            favorite.Set(new[]{1L,2L,999999L},true);
            favorite.Set(new[]{1L},true);
            Check(favorite.ReadIds().SetEquals(new[]{1L,2L}),"Favorite insert idempotent and only existing IDs");
            favorite.Set(new[]{2L},false);
            db.Initialize();
            Check(new FavoriteRepository(new LocalDatabase(path)).ReadIds().SetEquals(new[]{1L}),"Favorite persists across catalog initialization");
        }
        var v=Enumerable.Repeat(1f/16,256).ToArray();
        for(int i=1;i<=2;i++)
        {
            var vector=i==1?v:v.Select(x=>-x).ToArray();
            Check(catalog.TryComplete(catalog.TryBegin(i)!,"test",new byte[32],
                new[]{new FaceCatalogRepository.Observation(.1,.1,.5,.5,.9,vector)}),"Seed faces");
        }
        var ops=new FacePersonOperations(db);
        var people=ops.People(known:false);
        var named=ops.Register("Anna","Anna",null,people.Single(p=>ops.ImageIds(p.Id).Contains(1L)).Id);
        var unknown=people.Single(p=>p.Id!=named).Id;
        new PersonTagOperations(db).Set("Zora",true);
        var tagOnly=ops.People(known:true).Single(p=>p.Tag=="Zora").Id;
        new PersonTagOperations(db).Set("Åse; Øst",true);
        var unicode=ops.People(known:true).Single(p=>p.Tag=="Åse; Øst").Id;
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="""
                INSERT INTO image_tags VALUES(1,'Anna',1);
                INSERT INTO image_tags VALUES(2,'Anna Maria',1);
                INSERT INTO image_tags VALUES(3,' anna '||char(10)||'Zora',1);
                INSERT INTO image_tags VALUES(4,'Zora'||char(13)||char(10)||'Åse; Øst',1);
                INSERT INTO image_tags VALUES(5,'Zoraya'||char(10)||'Anna Maria',1);
                DROP TABLE face_ignored_people;
                """;
            cmd.ExecuteNonQuery();
            // The old application stored a ready key with the exact current
            // SQLite schema cookie. Merely changing the cookie is insufficient.
            cmd.CommandText="PRAGMA schema_version";
            var cookie=Convert.ToInt64(cmd.ExecuteScalar());
            cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key)";
            cmd.Parameters.AddWithValue("$key","alpha81-schema-ready-v6:"+cookie);
            cmd.ExecuteNonQuery();
        }
        db=new LocalDatabase(path);db.Initialize();db.Initialize();
        // Recreate the actual Alpha.113 -> Alpha.114 failure: the old
        // ready marker matches the SQLite cookie, but the new table does not
        // exist. Also test a restored catalog with a falsely current marker.
        foreach(var marker in new[]{"catalog-schema-ready-v14:","catalog-schema-ready-v15:","catalog-schema-ready-v16:","catalog-schema-ready-v17:"})
        {
            using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="DROP TABLE face_generated_tags; DROP TABLE face_manual_tags; DROP TABLE automatic_file_package_progress; DROP TABLE metadata_hash_verification;";cmd.ExecuteNonQuery();
                cmd.CommandText="PRAGMA schema_version";
                var cookie=Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key)";
                cmd.Parameters.AddWithValue("$key",marker+cookie);cmd.ExecuteNonQuery();
            }
            db=new LocalDatabase(path);db.Initialize();db.Initialize();
            using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('face_generated_tags','face_manual_tags','automatic_file_package_progress','metadata_hash_verification')";
                Check(Convert.ToInt32(cmd.ExecuteScalar())==4,"Upgrade restores missing provenance, verification and file package tables");
                cmd.CommandText="SELECT COUNT(*) FROM face_observations";
                Check(Convert.ToInt32(cmd.ExecuteScalar())==2,"Upgrade preserves existing detected faces");
            }
            // Real tag intent, not just a schema existence assertion.
            // Use an ordinary existing keyword, so no unrelated fixture
            // changes or durable writes are needed.
            var tags=new TagCatalogOperations(db,_=>null);
            tags.QueueTagEdits(new[]{5L},new[]{("Zoraya",false)});
            Check(tags.GetKeywordsForSelection(new[]{5L})[5L].Contains("Zoraya"),"Tag transaction succeeds on upgraded catalog");
        }
        // Alpha.138 has a valid v19 ready marker but lacks the per-photo
        // removal fence. A restored v20 catalog may be falsely stamped too.
        foreach(var marker in new[]{"catalog-schema-ready-v19:","catalog-schema-ready-v20:"})
        {
            using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="DROP TABLE face_manual_removals;";cmd.ExecuteNonQuery();
                cmd.CommandText="PRAGMA schema_version";
                var cookie=Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key)";
                cmd.Parameters.AddWithValue("$key",marker+cookie);cmd.ExecuteNonQuery();
            }
            db=new LocalDatabase(path);db.Initialize();db.Initialize();
            var upgraded=new FaceCatalogRepository(db);
            Check(upgraded.TryBegin(5,DateTime.UtcNow.ToString("O"),true) is not null,
                "Manual analysis can start on an upgraded catalog");
            using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="SELECT COUNT(*) FROM face_observations";
                Check(Convert.ToInt32(cmd.ExecuteScalar())==2,"Upgrade preserves previously recognized faces");
                cmd.CommandText="SELECT COUNT(*) FROM face_manual_removals";
                Check(Convert.ToInt32(cmd.ExecuteScalar())==0,"Upgrade creates the missing removal fence");
            }
        }
        // Alpha.145 -> Alpha.146: a valid v21 ready marker skipped the
        // new request ownership schema. Also simulate a falsely stamped
        // v22 restore missing either table or its index independently.
        const string requestKey="face:analysis:upgrade-regression";
        var requested=DateTime.UtcNow.ToString("O");
        var recipe=new FaceAnalysisScheduler.Recipe(null,false,catalog.ReadPolicy().Revision,true,new[]{5L},requested,true,OwnedResults:true);
        var payload=System.Text.Json.JsonSerializer.Serialize(recipe);
        var upgradeJournal=new DurablePackageJournal(db);
        upgradeJournal.Put(requestKey,FaceAnalysisScheduler.RecipeType,payload,
            SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan);
        upgradeJournal.Defer(requestKey,0,"SQLite Error 1: no such table: face_analysis_request");
        var previousFaces=ops.ImageFaces(1).Concat(ops.ImageFaces(2)).Select(f=>f.Id).ToArray();
        foreach(var (marker,drop) in new[]{
            ("catalog-schema-ready-v21:","DROP TABLE face_analysis_request; DROP TABLE face_request_results;"),
            ("catalog-schema-ready-v22:","DROP TABLE face_analysis_request;"),
            ("catalog-schema-ready-v22:","DROP TABLE face_request_results;"),
            ("catalog-schema-ready-v22:","DROP INDEX idx_face_analysis_request_key;")})
        {
            using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
            {
                cmd.CommandText=drop;cmd.ExecuteNonQuery();
                cmd.CommandText="PRAGMA schema_version";
                var cookie=Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key)";
                cmd.Parameters.AddWithValue("$key",marker+cookie);cmd.ExecuteNonQuery();
            }
            db=new LocalDatabase(path);db.Initialize();db.Initialize();
            using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('face_analysis_request','face_request_results')";
                Check(Convert.ToInt32(cmd.ExecuteScalar())==2,"Upgrade creates both request tables");
                cmd.CommandText="SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_face_analysis_request_key' AND tbl_name='face_analysis_request'";
                Check(Convert.ToInt32(cmd.ExecuteScalar())==1,"Upgrade creates request ownership index");
            }
            var restoredJournal=new DurablePackageJournal(db);
            var pending=restoredJournal.Pending().Single(j=>j.Key==requestKey);
            Check(pending.Payload==payload&&pending.State=="deferred"&&pending.CompletedSteps==0,
                "Upgrade preserves the failed request identity, selected photos and cursor");
            Check(restoredJournal.OpenFaceReviewRequests().Any(j=>j.Key==requestKey)&&
                restoredJournal.FaceReviewRequestDetails(requestKey).RemainingImages==1,
                "Open requests and counters work after migration");
            var restoredOps=new FacePersonOperations(db);
            Check(restoredOps.ImageFaces(1).Concat(restoredOps.ImageFaces(2)).Select(f=>f.Id).SequenceEqual(previousFaces),
                "Upgrade preserves existing face identities");
        }
        // Exercise the real read and publication path, not just table checks.
        var requestCatalog=new FaceCatalogRepository(db);
        var requestTicket=requestCatalog.TryBegin(5,requested,true);
        Check(requestTicket is not null&&requestCatalog.TryComplete(requestTicket,"test",new byte[32],
            Array.Empty<FaceCatalogRepository.Observation>(),requestKey:requestKey),
            "Failed manual request can publish after upgrading");
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="SELECT COUNT(*) FROM face_analysis_request WHERE image_id=5 AND package_key=$key";
            cmd.Parameters.AddWithValue("$key",requestKey);
            Check(Convert.ToInt32(cmd.ExecuteScalar())==1,"Exact request owner recorded");
            cmd.CommandText="SELECT COUNT(*) FROM face_request_results WHERE image_id=5 AND package_key=$key AND detected_count=0";
            Check(Convert.ToInt32(cmd.ExecuteScalar())==1,"Detection receipt recorded for zero faces");
        }
        new DurablePackageJournal(db).SetState(requestKey,"completed",1);
        Check(!new DurablePackageJournal(db).OpenFaceReviewRequests().Any(j=>j.Key==requestKey),
            "Recovered zero-face request leaves open work");
        var filter=new FacePersonFilter(db);
        Check(filter.Letters(false,includeRegisteredWithoutFaces:true).ContainsKey("Z")&&
            filter.Letters(false,includeRegisteredWithoutFaces:true).ContainsKey("?"),"Upgrade keeps tag-only and unknown identities");
        Check(new PersonTagOperations(db).ReadTags().SetEquals(new[]{"Anna","Zora","Åse; Øst"}),"Preserve classifications");
        Check(filter.ImageIds(new[]{named},includePersonTags:true).SetEquals(new long[]{1,3}),"Exact person tags without duplicate/prefix");
        Check(filter.Page("A",false,0,includeRegisteredWithoutFaces:true).Single(p=>p.PersonId==named).ImageCount==2,"Tile counts exact tags");
        Check(filter.ImageIds(new[]{tagOnly,unknown},includePersonTags:true).SetEquals(new long[]{3,4})&&filter.ImageIds(new[]{unknown},reviewOnly:true).SetEquals(new[]{2L}),"Normal person gallery excludes unknown proposals");
        var all=filter.Page("*",false,0,includeRegisteredWithoutFaces:true,registryOnly:true,limit:int.MaxValue);
        Check(all.Select(p=>p.PersonId).ToHashSet().SetEquals(new[]{named,tagOnly,unicode}),"All named people, without review-only groups");
        var mirrored=filter.SelectedTiles(new[]{named,tagOnly},false,0,false);
        Check(mirrored.Count==2&&mirrored.All(t=>t.ImageCount==2),"Folder selection mirror has exact per-person counts");
        var tagTile=filter.Page("Z",false,0,includeRegisteredWithoutFaces:true).Single();
        Check(tagTile.PersonId==tagOnly&&tagTile.FaceId==0&&tagTile.ImageCount==2,"Tag-only tile and count");
        Check(filter.ImageIds(new[]{unicode},includePersonTags:true).SetEquals(new long[]{4}),"Exact Unicode punctuation tag");
        Check(filter.ImageIds(new[]{named},pendingOnly:true,includePersonTags:true).SetEquals(new long[]{1}),"Pending review excludes tag-only photos");
        // A photo included via a manual tag can contain a face assigned to
        // somebody else. Photo-level correction must still expose that face.
        Check(filter.ImageIds(new[]{tagOnly},includePersonTags:true).Contains(3L),"Tag-only photo belongs to selected person");
        Check(ops.SelectedFaces(new[]{2L},new[]{named}).Count==0&&
            ops.SelectedFaces(new[]{2L},Array.Empty<long>()).Single().PersonId==unknown,
            "Photo-level correction exposes other identities independently of the gallery person filter");
        new FacePersonOperations(db).SetPersonIgnored(tagOnly,true);
        Check(filter.Page("Z",false,0,includeRegisteredWithoutFaces:true,registryOnly:true).Single().PersonId==tagOnly&&filter.ImageIds(new[]{tagOnly},includePersonTags:true,registryDirectory:true).SetEquals(new[]{3L,4L}),"Classified tag remains in the complete register even when face suggestions are ignored");
        Check(filter.Letters(false,includeRegisteredWithoutFaces:true).ContainsKey("Z")&&
            filter.ImageIds(new[]{tagOnly},includePersonTags:true).SetEquals(new long[]{3,4})&&
            filter.ImageIds(new[]{tagOnly},ignoredPeopleOnly:true,includePersonTags:true).SetEquals(new long[]{3,4}),"Ignoring recognition does not hide ordinary person tags");
        new FacePersonOperations(db).SetPersonIgnored(tagOnly,false);
        new PersonTagOperations(db).Set("Zora",false);
        Check(!filter.Letters(false,includeRegisteredWithoutFaces:true).ContainsKey("Z"),"Opted-out tag-only person hidden");
        // Verify even a falsely stamped current schema repairs missing tables.
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="DROP TABLE face_ignored_people;";cmd.ExecuteNonQuery();
            cmd.CommandText="PRAGMA schema_version";
            var cookie=Convert.ToInt64(cmd.ExecuteScalar());
            cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key)";
            cmd.Parameters.AddWithValue("$key","catalog-schema-ready-v17:"+cookie);cmd.ExecuteNonQuery();
        }
        db.Initialize();
        Check(filter.ImageIds(new[]{named},includePersonTags:true).SetEquals(new long[]{1,3}),"Repair falsely stamped schema");

        // Actual SQLite roundtrip of a previously linked, unhydrated profile.
        var register=new PersonRegister(db);
        var link=new PersonRegister.Link("carddav","test-book","test-uid");register.SetLink(named,link);
        var store=new PersonContactStore(db);var oldProfile=store.Read(named);
        var vcard=CardDavVCard.Parse("BEGIN:VCARD\r\nVERSION:3.0\r\nUID:test-uid\r\nFN:Anna\r\nN:;Anna;;;\r\nEMAIL;CHARSET=UTF-8:anna@example.invalid\r\nTEL;TYPE=HOME:123\r\nADR;TYPE=HOME:;;Example Street;City;;12345;Germany\r\nBDAY:1990-01-02\r\nEND:VCARD\r\n");
        var fields=vcard.ContactFields();var merged=ContactProfile.Merge(oldProfile.Values,oldProfile.Remote,fields,true);
        var hydrated=oldProfile with {Source=link.SourceKey,ExternalId=link.ExternalId,ReadVersion=1,Values=merged.Local,Remote=fields};
        Check(store.Linked(link.SourceKey).Single()==(named,link.ExternalId),"Existing link resolves without new identity");
        Check(store.Write(named,hydrated,register.Read(named),null),"First linked profile is committed with existing name/link fence");
        var persisted=new PersonContactStore(new LocalDatabase(path)).Read(named);
        Check(persisted.ReadVersion==1&&ContactProfile.Scalar(persisted.Values,"EMAIL")=="anna@example.invalid"&&
            ContactProfile.Scalar(persisted.Values,"TEL")=="123"&&ContactProfile.Get(persisted.Values,"ADR")[0].Parts[2]=="Example Street"&&
            ContactProfile.Scalar(persisted.Values,"BDAY")=="1990-01-02","Existing linked contact data survives reopen");
        Check(!store.Write(named,hydrated,register.Read(named),null),"Stale contact draft cannot erase newer data");
        Check(!store.Write(long.MaxValue,oldProfile),"External data cannot create PCasa persons");
        register.RemoveLink(named,link);
        var singleBounds=filter.ReviewBounds(new[]{unknown})[2L].Single();
        Check(!singleBounds.ShowInGallery&&singleBounds.Width>0,"Single-face viewer bounds retained without adding gallery marker");

        // A named automatic suggestion appears in the question-mark
        // directory without pulling ordinary tagged images into review.
        var review=filter.Page("?",false,0,reviewQueue:true);
        Check(review.Count==2&&review.Any(p=>p.PersonId==named&&p.Tag=="Anna")&&
            review.Any(p=>p.PersonId==unknown&&p.Tag is null),"Unified review queue");
        Check(filter.ImageIds(new[]{named},includePersonTags:true,reviewOnly:true).SetEquals(new[]{1L}),"Review excludes metadata-only images");
        var partialVector=v.Select(x=>-x).ToArray();
        catalog=new FaceCatalogRepository(db);
        Check(catalog.TryComplete(catalog.TryBegin(3)!,"test",new byte[32],
            new[]{new FaceCatalogRepository.Observation(.1,.1,.5,.5,.9,partialVector)}),"Seed partial naming");
        var before=filter.ImageIds(new[]{unknown},reviewOnly:true);
        Check(before.SetEquals(new[]{2L,3L}),"Unknown group before partial naming");
        var namedTarget=new FacePersonOperations(db,tagConfirmed:true).NameSelected(unknown,new[]{2L},"Berta","Berta","",default);
        Check(filter.ImageIds(new[]{unknown},reviewOnly:true).SetEquals(new[]{3L}),"Partial naming retains source group");
        Check(filter.ImageIds(new[]{namedTarget},reviewOnly:true).Count==0&&
            filter.ImageIds(new[]{namedTarget},includePersonTags:true).SetEquals(new[]{2L}),"Confirmed image exits review");
        // Preserve manual naming, ignored identity and all face IDs during
        // the one-time rebuild, and make the receipt idempotent.
        var confirmedFace=new FacePersonOperations(db).Faces(namedTarget).Single();
        var regroup=new FaceRegrouping(db);
        using(var cancel=new CancellationTokenSource())
        {
            cancel.Cancel();
            bool cancelled=false;try{regroup.Replay(cancel.Token);}catch(OperationCanceledException){cancelled=true;}
            Check(cancelled&&regroup.Needed()&&filter.ImageIds(new[]{unknown},reviewOnly:true).SetEquals(new[]{3L}),"Cancelled regroup rolls back");
        }
        // Both the named automatic suggestion and the remaining unknown
        // face are eligible, whereas the explicitly confirmed face is not.
        var replayed=regroup.Replay(default);
        Check(replayed==2,$"Regroup eligible count: expected 2, actual {replayed}");
        Check(!new FaceRegrouping(new LocalDatabase(path)).Needed(),"Regroup receipt persists on a fresh connection");
        Check(regroup.Replay(default)==0,"Regroup does not replay twice");
        Check(new FacePersonOperations(db).Faces(namedTarget).Any(f=>f.Id==confirmedFace.Id&&f.State==FaceAssignmentState.Confirmed),"Replay preserves confirmed identity");
        var journal=new DurablePackageJournal(db);
        journal.Put("test:external","external-commit-v1","{}",SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        using(var writer=db.OpenConnection())using(var tx=writer.BeginTransaction())
        {
            using var cmd=writer.CreateCommand();cmd.Transaction=tx;
            cmd.CommandText="UPDATE face_policy_state SET revision=revision+1 WHERE id=1";
            cmd.ExecuteNonQuery();
            // WAL readers must be able to check for accepted writes while a
            // different connection owns the write lock. No schema writes.
            Check(DurablePackageJournal.OpenExisting(db).HasPendingExternalWrites(),"Shutdown query under write lock");
            Check(new DurablePackageJournal(db).Pending().Any(p=>p.Key=="test:external"),"Repeated journal reader under write lock");
            tx.Rollback();
        }
        Console.WriteLine("PASS: Legacy catalog upgrade, person tags without inference, exact combined memberships and read-only journal during active writer.");
    }
    private static void VerifyFavoriteFolders(string parent)
    {
        var root=Path.Combine(parent,"favorite-folders");Directory.CreateDirectory(root);
        var source=Path.Combine(root,"physical");Directory.CreateDirectory(source);
        var other=Path.Combine(root,"virtual");Directory.CreateDirectory(other);
        var path=Path.Combine(root,"catalog.db");
        var db=new LocalDatabase(path);db.Initialize();
        var folders=new FolderRepository(db);folders.Add(root);
        var owner=folders.GetAll().Single().Id;
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="""
                INSERT INTO photo_folders(id,monitored_folder_id,local_path,canonical_path,display_name,indexed_utc)
                VALUES(1,$owner,$a,$a,'physical','now'),(2,$owner,$b,$b,'virtual','now');
                """;
            cmd.Parameters.AddWithValue("$owner",owner);
            cmd.Parameters.AddWithValue("$a",source);cmd.Parameters.AddWithValue("$b",other);
            cmd.ExecuteNonQuery();
            for(int id=1;id<=4;id++)
            {
                var name=id+".jpg";var directory=id<=2?source:other;
                var file=Path.Combine(directory,name);File.WriteAllText(file,"photo "+id);
                cmd.Parameters.Clear();
                cmd.CommandText="""
                    INSERT INTO images(id,folder_id,photo_folder_id,local_path,canonical_path,file_name,extension,file_size,
                        modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                    VALUES($id,$owner,$folder,$path,$path,$name,'.jpg',7,1,1,1,'','now')
                    """;
                cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$owner",owner);
                cmd.Parameters.AddWithValue("$folder",id<=2?1:2);
                cmd.Parameters.AddWithValue("$path",file);cmd.Parameters.AddWithValue("$name",name);
                cmd.ExecuteNonQuery();
            }
        }
        var favorite=new FavoriteRepository(db);
        Check(!favorite.HasFavoritesInFolder(1)&&!favorite.HasFavoritesInFolder(2),"Empty folders have no favorite command");
        favorite.Set(new[]{1L,3L},true);
        Check(favorite.HasFavoritesInFolder(1)&&favorite.HasFavoritesInFolder(2)&&!favorite.HasFavoritesInFolder(99999),"Favorite existence uses exact folder membership");
        favorite.Set(new[]{2L},true);
        favorite.ClearFolder(1);favorite.ClearFolder(1);
        Check(favorite.ReadIds().SetEquals(new[]{3L})&&File.Exists(Path.Combine(source,"1.jpg"))&&File.Exists(Path.Combine(source,"2.jpg")),
            "Clear folder removes all direct favorites idempotently; leaves other folder and original files intact");
        favorite.Set(new[]{1L},true);
        foreach(var marker in new[]{"catalog-schema-ready-v31:","catalog-schema-ready-v33:"})
        {
            using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="DROP TABLE favorite_folder_copies; DROP TABLE favorite_folders";cmd.ExecuteNonQuery();
                cmd.CommandText="PRAGMA schema_version";var cookie=Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key)";
                cmd.Parameters.AddWithValue("$key",marker+cookie);cmd.ExecuteNonQuery();
            }
            db=new LocalDatabase(path);db.Initialize();db.Initialize();
            favorite=new FavoriteRepository(db);
            Check(favorite.ReadIds().SetEquals(new[]{1L,3L})&&favorite.ReadFolders().Count==0,
                "Favorite folder migration preserves prior favorite IDs");
            favorite.CreateFolder(1,"Physical","-Best of");
            favorite.CreateFolder(2,"Virtual","-Best of");
            db.Initialize();
            Check(new FavoriteRepository(new LocalDatabase(path)).ReadFolders().Count==2,"Favorite definitions survive reopen");
        }
        var target=favorite.SynchronizePhysical(1,default);
        Check(File.Exists(Path.Combine(target,"1.jpg"))&&!File.Exists(Path.Combine(target,"2.jpg")),"Only favorites copied");
        // Alpha.209 has the definitions and copy receipts, but no placement column.
        // Recreate that exact schema with both its real marker and a falsely-current one.
        new DurablePackageJournal(db).Put("test:favorite-placement","favorite-folder-sync-v1","{}",SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        foreach(var marker in new[]{"catalog-schema-ready-v32:","catalog-schema-ready-v33:"})
        {
            using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="ALTER TABLE favorite_folders DROP COLUMN placement";cmd.ExecuteNonQuery();
                cmd.CommandText="PRAGMA schema_version";var cookie=Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key)";
                cmd.Parameters.AddWithValue("$key",marker+cookie);cmd.ExecuteNonQuery();
            }
            db=new LocalDatabase(path);db.Initialize();db.Initialize();
            favorite=new FavoriteRepository(db);
            Check(favorite.ReadFolders().Count==2&&favorite.ReadFolders().Values.All(f=>f.Placement=="Parallel"),
                "Placement upgrade preserves existing parallel definitions");
            Check(favorite.ReadIds().SetEquals(new[]{1L,3L})&&
                new DurablePackageJournal(db).Pending().Any(job=>job.Key=="test:favorite-placement"),
                "Placement upgrade retains favorites and durable tasks");
            Check(favorite.SynchronizePhysical(1,default)==target,"Placement upgrade retains physical copy ownership");
            Check(favorite.CreateFolder(1,"Physical","-New","Subdirectory").TargetPath==target,
                "Changing global settings cannot redirect an existing folder");
        }
        File.WriteAllText(Path.Combine(target,"unmanaged.jpg"),"unmanaged");
        favorite.Set(new[]{1L},false);favorite.Set(new[]{2L},true);
        favorite.SynchronizePhysical(1,default);
        Check(!File.Exists(Path.Combine(target,"1.jpg"))&&File.Exists(Path.Combine(target,"2.jpg"))&&
            File.Exists(Path.Combine(target,"unmanaged.jpg"))&&File.Exists(Path.Combine(source,"1.jpg")),"Update adds/removes only owned copies");
        File.WriteAllText(Path.Combine(target,"2.jpg"),"user edited");
        favorite.Set(new[]{2L},false);
        Check(!favorite.HasFavoritesInFolder(1)&&favorite.HasFavoritesInFolder(2),"Removing last favorite hides creation only in that folder");
        bool refused=false;try{favorite.SynchronizePhysical(1,default);}catch(IOException){refused=true;}
        Check(refused&&File.ReadAllText(Path.Combine(target,"2.jpg"))=="user edited","Never delete modified copies");
        var staged=favorite.MaterializeVirtual(2,Path.Combine(root,"stage"),default);
        Check(File.Exists(Path.Combine(staged,"3.jpg"))&&!File.Exists(Path.Combine(staged,"4.jpg"))&&
            !Directory.Exists(other+"-Best of"),"Virtual export copies selected originals only to staging");
        favorite.Set(new[]{3L},false);favorite.Set(new[]{4L},true);
        Check(favorite.ReadSource(2).Files.Single().Id==4,"Virtual membership is live");
        favorite.RemoveVirtualFolder(2);
        Check(!favorite.ReadFolders().ContainsKey(2)&&favorite.ReadIds().Contains(4)&&File.Exists(Path.Combine(other,"4.jpg")),
            "Removing virtual definition does not remove original or favorite");
        var nestedVirtual=favorite.CreateFolder(2,"Virtual","-Best of","Subdirectory");
        Check(nestedVirtual.Placement=="Subdirectory"&&nestedVirtual.TargetPath is null,
            "Virtual subdirectory persists placement without a physical target");
        var nestedStage=favorite.MaterializeVirtual(2,Path.Combine(root,"nested-stage"),default);
        var nestedPath=Path.Combine(other,"virtual-Best of");
        Check(Path.GetFileName(nestedStage)=="virtual-Best of"&&File.Exists(Path.Combine(nestedStage,"4.jpg"))&&
            !Directory.Exists(nestedPath),"Virtual subdirectory exports copies without creating a source child");
        // Shared virtual-export plan uses the actual favorites membership,
        // including definitions which intentionally have no physical path.
        var albums=new VirtualFolderRepository(db);
        var plan=albums.ReadPlan("favorite:2");
        Check(nestedVirtual.DisplayName=="virtual-Best of"&&plan.Folders.Single().Name==nestedVirtual.DisplayName&&
            plan.Entries.Single().ImageId==4,"Virtual favorite plan resolves a pathless definition");
        favorite.Set(new[]{3L},true);
        Check(!albums.DeleteIfUnchanged("favorite:2",plan)&&favorite.ReadFolders().ContainsKey(2),
            "Changed favorite membership prevents deletion after export");
        favorite.Set(new[]{3L},false);
        Check(albums.DeleteIfUnchanged("favorite:2",plan)&&!favorite.ReadFolders().ContainsKey(2)&&
            favorite.ReadIds().Contains(4)&&File.Exists(Path.Combine(other,"4.jpg")),
            "Shared virtual export finalization preserves source files and favorite marks");
        var nestedPhysical=favorite.CreateFolder(2,"Physical","-Best of","Subdirectory");
        Check(nestedPhysical.TargetPath==nestedPath&&nestedPhysical.Placement=="Subdirectory",
            "Physical subdirectory uses the source as parent");
        Check(favorite.SynchronizePhysical(2,default)==nestedPath&&File.Exists(Path.Combine(nestedPath,"4.jpg")),
            "Physical subdirectory copies favorites");
        favorite.Set(new[]{4L},false);favorite.SynchronizePhysical(2,default);
        Check(!File.Exists(Path.Combine(nestedPath,"4.jpg"))&&File.Exists(Path.Combine(other,"4.jpg")),
            "Subdirectory update removes only managed copies, never the originals");
        Check(!FavoriteRepository.ValidSuffix("../invalid")&&!FavoriteRepository.ValidSuffix(" ")&&
            FavoriteRepository.ValidSuffix("-Best of"),"Favorite suffix validation");
    }

    private static void Check(bool value,string label)
    {if(!value)throw new Exception("Person catalog upgrade: "+label);}
}
