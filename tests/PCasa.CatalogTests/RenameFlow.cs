using System.IO;
using PCasa.App.Data;
using PCasa.App.Services;

internal static class RenameFlow
{
    public static void Run()
    {
        var sandbox = Path.Combine(Path.GetTempPath(),
            "PCasa-Rename-" + Guid.NewGuid().ToString("N"));
        var pictures = Path.Combine(sandbox, "Pictures");
        var albums = Path.Combine(pictures, "Albums");
        var child = Path.Combine(albums, "2018");
        Directory.CreateDirectory(child);
        var photo = Path.Combine(child, "old.jpg");
        File.WriteAllBytes(photo, [1,2,3,4]);
        try
        {
            var database = new LocalDatabase(Path.Combine(sandbox, "test.db"));
            database.Initialize();
            new FaceCatalogRepository(database).SwitchToSelectedAnalysis();
            var roots = new FolderRepository(database);
            roots.Add(pictures);
            var root = roots.GetAll().Single();
            var catalog = new ImageCatalogRepository(database);
            var thumbnail = Path.Combine(sandbox, "cached-preview.jpg");
            File.WriteAllBytes(thumbnail, [7,8,9]);
            var pack = "packed-preview-" + Guid.NewGuid().ToString("N") + ".pack";
            using (var db = database.OpenConnection())
            using (var command = db.CreateCommand())
            {
                command.CommandText = """
                    INSERT INTO photo_folders (monitored_folder_id,local_path,
                        canonical_path,display_name,indexed_utc)
                    VALUES ($root,$dir,$dir,'2018',$now);
                    INSERT INTO images (folder_id,photo_folder_id,local_path,canonical_path,
                        file_name,extension,file_size,modified_utc_ticks,width,height,
                        thumbnail_path,indexed_utc)
                    VALUES ($root,
                        (SELECT id FROM photo_folders WHERE canonical_path=$dir),
                        $image,$image,'old.jpg','.jpg',4,13579,32,24,$thumbnail,$now);
                    INSERT INTO thumbnail_entries (image_id,tier,pack_file,byte_offset,
                        byte_length,pixel_width,pixel_height,source_modified_utc_ticks)
                    VALUES ((SELECT id FROM images WHERE canonical_path=$image),
                        384,$pack,0,9,32,24,13579);
                    INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks)
                    VALUES ((SELECT id FROM images WHERE canonical_path=$image),'retain-me',13579);
                    INSERT INTO image_exif(image_id,source_modified_utc_ticks,source_file_size,exif_json,gps_latitude,gps_longitude)
                    VALUES ((SELECT id FROM images WHERE canonical_path=$image),13579,4,'{}',53.5,10.25);
                    INSERT INTO face_people(id,tag_key,tag) VALUES(99,'RETAIN PERSON','Retain person');
                    INSERT INTO face_analysis(image_id,model_key,pixel_fingerprint,completed_utc)
                    VALUES ((SELECT id FROM images WHERE canonical_path=$image),'retain-model',zeroblob(32),$now);
                    INSERT INTO face_observations(id,image_id,person_id,x,y,width,height,detection_score,embedding,assignment_state)
                    VALUES(99,(SELECT id FROM images WHERE canonical_path=$image),99,.1,.1,.2,.2,.9,zeroblob(1024),1);
                    INSERT INTO created_photo_directories(monitored_folder_id,local_path,created_utc)
                    VALUES($root,$albums,$now);
                    """;
                command.Parameters.AddWithValue("$root", root.Id);
                command.Parameters.AddWithValue("$dir", child);
                command.Parameters.AddWithValue("$image", photo);
                command.Parameters.AddWithValue("$thumbnail", thumbnail);
                command.Parameters.AddWithValue("$albums", albums);
                command.Parameters.AddWithValue("$pack", pack);
                command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
                command.ExecuteNonQuery();
            }
            long id;
            using (var db = database.OpenConnection())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT id FROM images WHERE local_path=$path";
                cmd.Parameters.AddWithValue("$path", photo);
                id = Convert.ToInt64(cmd.ExecuteScalar());
            }
            // Simulate a process crash after Directory.Move but BEFORE the
            // SQLite catalog rebase: the new startup recovery must finish
            // exactly that interrupted transaction without reimporting files.
            var renamedAlbums = Path.Combine(pictures, "Renamed");
            var renamedChild = Path.Combine(renamedAlbums, "2018");
            var renamedPendingPath = Path.Combine(renamedChild, "old.jpg");
            var taskOrder = new SchedulerTaskOrderStore(database);
            var prior = roots.AcceptAutomaticChange($"automatic:{root.Id}:ScanFile:{photo}",
                new BackgroundFolderChange(root.Id, photo, BackgroundFolderChangeKind.ScanFile, false, true)
                { Origins = AutomaticChangeOrigin.ExifSource });
            // A destination watcher receipt can race with the rename. Both
            // observations must survive as one fresh revision at the new path.
            var duplicate = roots.AcceptAutomaticChange($"automatic:{root.Id}:ScanFile:{renamedPendingPath}",
                new BackgroundFolderChange(root.Id, renamedPendingPath, BackgroundFolderChangeKind.ScanFile, false)
                { Origins = AutomaticChangeOrigin.WatcherCreated });
            string oldPackage = FolderRepository.FilePackageKey(root.Id, child);
            string newPackage = FolderRepository.FilePackageKey(root.Id, renamedChild);
            taskOrder.SetPaused(oldPackage, true);

            // A legacy removal receipt for a drive/share root has no parent.
            // It must group, load and acknowledge without crashing the monitor.
            string volume = Path.GetPathRoot(pictures)!;
            var volumeNotice = roots.AcceptAutomaticChange($"automatic:{root.Id}:RemovePath:{volume}",
                new BackgroundFolderChange(root.Id, volume, BackgroundFolderChangeKind.RemovePath, false));
            if (!string.Equals(FolderRepository.FilePackageDirectory(volumeNotice.Change),volume,StringComparison.OrdinalIgnoreCase) ||
                !roots.ReadFilePackage(root.Id,volume).Files.Any(row=>row.Key==volumeNotice.Key) ||
                !roots.CompleteFilePackageMember(root.Id,volume,volumeNotice))
                throw new Exception("A root removal receipt could not be grouped and acknowledged.");

            var rename = new CatalogRenameService(database);
            var firstIntent = Guid.NewGuid().ToString("N");
            rename.PrepareDirectoryRename(firstIntent, albums, renamedAlbums,
                albums, renamedAlbums);
            Directory.Move(albums, renamedAlbums);
            var afterCrashRecovery = new CatalogRenameService(database)
                .RecoverPendingRenames();
            if (afterCrashRecovery.Applied.Count != 1 ||
                afterCrashRecovery.Applied[0].Id != firstIntent ||
                afterCrashRecovery.Unresolved.Count != 0)
                throw new Exception(
                    "Crash after physical directory move was not recovered.");
            rename.CompleteDirectoryRename(firstIntent);
            var renamedImage = Path.Combine(renamedAlbums, "2018", "old.jpg");
            VerifySameImage(database, id, renamedImage, thumbnail, pack);
            var relocatedJob = roots.ReadFilePackage(root.Id,renamedChild).Files.Single();
            if(relocatedJob.Change.Path!=renamedPendingPath||relocatedJob.Order!=prior.Order||
                relocatedJob.Revision==prior.Revision||relocatedJob.Revision==duplicate.Revision||
                !relocatedJob.Change.ForceExifRefresh||
                !relocatedJob.Change.Origins.HasFlag(AutomaticChangeOrigin.ExifSource)||
                !relocatedJob.Change.Origins.HasFlag(AutomaticChangeOrigin.WatcherCreated)||
                roots.ReadFilePackage(root.Id,child).Files.Count!=0||
                !taskOrder.ReadPaused().Contains(newPackage)||taskOrder.ReadPaused().Contains(oldPackage)||
                !roots.CompleteFilePackageMember(root.Id,renamedChild,relocatedJob))
                throw new Exception("Same-owner rename lost or left stale automatic work / pause.");
            taskOrder.SetPaused(newPackage,false);
            using (var db = database.OpenConnection())
            using (var q = db.CreateCommand())
            {
                q.CommandText = "SELECT COUNT(*) FROM created_photo_directories WHERE local_path=$path";
                q.Parameters.AddWithValue("$path", renamedAlbums);
                if (Convert.ToInt32(q.ExecuteScalar()) != 1)
                    throw new Exception("Created subdirectory path lost on rename.");
            }

            // Rename the MONITORED ROOT too, preserving its root ID and
            // every cached thumbnail without re-indexing.
            var rootRenamed = Path.Combine(sandbox, "MyPictures");
            var rootIntent = Guid.NewGuid().ToString("N");
            rename.PrepareDirectoryRename(rootIntent, pictures, rootRenamed,
                pictures, rootRenamed);
            Directory.Move(pictures, rootRenamed);
            rename.RebaseDirectory(pictures, rootRenamed, pictures, rootRenamed,
                rootIntent);
            // Simulate a crash AFTER the SQLite commit but BEFORE Undo /
            // appearance bookkeeping and final receipt deletion.
            var afterCatalogCrash = new CatalogRenameService(database)
                .RecoverPendingRenames();
            if (afterCatalogCrash.Applied.Count != 1 ||
                afterCatalogCrash.Applied[0].Id != rootIntent ||
                afterCatalogCrash.Unresolved.Count != 0)
                throw new Exception(
                    "Crash after DB commit lost the remaining rename receipt.");
            rename.CompleteDirectoryRename(rootIntent);
            if (roots.GetAll().Single().Id != root.Id ||
                !string.Equals(roots.GetAll().Single().LocalPath, rootRenamed,
                    StringComparison.OrdinalIgnoreCase))
                throw new Exception("Monitored root identity did not survive rename.");
            renamedImage = Path.Combine(rootRenamed, "Renamed", "2018", "old.jpg");
            VerifySameImage(database, id, renamedImage, thumbnail, pack);

            // A crash BEFORE Directory.Move must leave the filesystem and
            // existing catalog paths intact; the orphan intent is removed.
            var neverMoved = Path.Combine(rootRenamed, "BeforeMove");
            var notRenamed = Path.Combine(rootRenamed, "AfterMove");
            Directory.CreateDirectory(neverMoved);
            var abortIntent = Guid.NewGuid().ToString("N");
            rename.PrepareDirectoryRename(abortIntent, neverMoved, notRenamed,
                neverMoved, notRenamed);
            var beforeMoveRecovery = new CatalogRenameService(database)
                .RecoverPendingRenames();
            if (beforeMoveRecovery.Applied.Count != 0 ||
                beforeMoveRecovery.Unresolved.Count != 0 ||
                rename.PendingRenames().Count != 0 ||
                !Directory.Exists(neverMoved))
                throw new Exception(
                    "Crash before physical rename did not safely discard the pending receipt.");

            // An offline/unverified pair of paths MUST retain its receipt.
            var unreachableSource = Path.Combine(sandbox, "MissingSource");
            var unreachableTarget = Path.Combine(sandbox, "MissingTarget");
            var unresolvedIntent = Guid.NewGuid().ToString("N");
            rename.PrepareDirectoryRename(unresolvedIntent, unreachableSource,
                unreachableTarget, unreachableSource, unreachableTarget);
            var unresolvedRecovery = new CatalogRenameService(database)
                .RecoverPendingRenames();
            if (unresolvedRecovery.Unresolved.Count != 1 ||
                unresolvedRecovery.Unresolved[0].Id != unresolvedIntent ||
                rename.PendingRenames().Count != 1)
                throw new Exception(
                    "Unreachable rename endpoints were silently forgotten.");
            // Simulate restored source access: the operation was never moved,
            // so a subsequent startup should now safely clear the receipt.
            Directory.CreateDirectory(unreachableSource);
            var restoredRecovery = new CatalogRenameService(database)
                .RecoverPendingRenames();
            if (restoredRecovery.Unresolved.Count != 0 ||
                rename.PendingRenames().Count != 0)
                throw new Exception(
                    "Restored source was not recognized as an unexecuted rename.");

            // A file rename reuses the production relocation journal and
            // catalog scan session; the same image ID and cache survive it.
            var destination = Path.Combine(Path.GetDirectoryName(renamedImage)!, "new.jpg");
            var liveRoot = roots.GetAll().Single();
            var intent = Guid.NewGuid().ToString("N");
            catalog.BeginRelocationIntent(intent, id, renamedImage, destination, liveRoot.Id);
            File.Move(renamedImage, destination);
            if (!catalog.RelocateImage(id, renamedImage, destination, liveRoot,
                    relocationIntentId: intent))
                throw new Exception("The catalog rejected a same-folder file rename.");
            VerifySameImage(database, id, destination, thumbnail, pack);
            if (catalog.PendingRelocationIds().Count != 0)
                throw new Exception("Completed file rename left an unresolved move intent.");

            // A stale catalog row with the requested canonical name must
            // never be silently discarded during a non-overwriting rename.
            var collisionPath=Path.Combine(Path.GetDirectoryName(destination)!,"collision.jpg");
            long collisionId;
            using(var db=database.OpenConnection())
            using(var cmd=db.CreateCommand())
            {
                cmd.CommandText="""
                    INSERT INTO images(folder_id,photo_folder_id,local_path,canonical_path,
                        file_name,extension,file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                    SELECT folder_id,photo_folder_id,$target,$target,'collision.jpg','.jpg',
                        file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc
                    FROM images WHERE id=$id;
                    INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks)
                    SELECT id,'preserve-conflict',13579 FROM images WHERE local_path=$target;
                    SELECT id FROM images WHERE local_path=$target;
                    """;
                cmd.Parameters.AddWithValue("$target",collisionPath);
                cmd.Parameters.AddWithValue("$id",id);
                collisionId=Convert.ToInt64(cmd.ExecuteScalar());
            }
            if(collisionId==id||!catalog.HasRelocationTargetConflict(id,collisionPath,liveRoot))
                throw new Exception("Rename conflict preflight did not protect the other catalog identity.");
            var conflictIntent="image:rename:"+Guid.NewGuid().ToString("N");
            catalog.BeginRelocationIntent(conflictIntent,id,destination,collisionPath,liveRoot.Id);
            // Simulate a conflict encountered after the physical move; the
            // catalog must retain both identities and its durable receipt.
            File.Move(destination,collisionPath);
            if(catalog.RelocateImage(id,destination,collisionPath,liveRoot,
                   relocationIntentId:conflictIntent)||
               catalog.RelocateImage(id,destination,collisionPath,liveRoot,
                   relocationIntentId:conflictIntent,replaceCatalogImageId:id))
                throw new Exception("Unapproved relocation erased a conflicting image.");
            var recovery=catalog.RecoverRelocations(roots.GetAll(),onlyOperationId:conflictIntent);
            if(recovery.Unresolved!=1||recovery.Recovered!=0||
               !catalog.PendingRelocationIds().Contains(conflictIntent)||
               !File.ReadAllBytes(collisionPath).SequenceEqual(new byte[]{1,2,3,4}))
                throw new Exception("Recovery did not preserve the conflict and physical original.");
            using(var db=database.OpenConnection())
            using(var check=db.CreateCommand())
            {
                check.CommandText="""
                    SELECT COUNT(*) FROM image_tags WHERE
                        (image_id=$source AND keywords='retain-me')
                        OR (image_id=$conflict AND keywords='preserve-conflict');
                    """;
                check.Parameters.AddWithValue("$source",id);
                check.Parameters.AddWithValue("$conflict",collisionId);
                if(Convert.ToInt32(check.ExecuteScalar())!=2)
                    throw new Exception("Unapproved relocation lost metadata.");
            }
            // Only an explicitly authorized replacement of the precise
            // target ID may resolve that collision. Restore the fixture path.
            if(!catalog.RelocateImage(id,destination,collisionPath,liveRoot,
                relocationIntentId:conflictIntent,replaceCatalogImageId:collisionId))
                throw new Exception("Explicit target-ID replacement failed.");
            VerifySameImage(database,id,collisionPath,thumbnail,pack);
            var restoreIntent=Guid.NewGuid().ToString("N");
            catalog.BeginRelocationIntent(restoreIntent,id,collisionPath,destination,liveRoot.Id);
            File.Move(collisionPath,destination);
            if(!catalog.RelocateImage(id,collisionPath,destination,liveRoot,relocationIntentId:restoreIntent))
                throw new Exception("Conflict fixture could not restore its original path.");
            VerifySameImage(database,id,destination,thumbnail,pack);
            Console.WriteLine("PASS: Rename conflicts preserve originals and catalog metadata, including recovery; only an explicitly approved target ID may be replaced.");

            // Move a directory to a DIFFERENT parent within the monitored
            // source, using the same receipt and ID-preserving transaction.
            var moveSource=Path.GetDirectoryName(destination)!;
            var moveParent=Path.Combine(rootRenamed,"Other");Directory.CreateDirectory(moveParent);
            var moveTarget=Path.Combine(moveParent,Path.GetFileName(moveSource));
            var moveKey=Guid.NewGuid().ToString("N");
            rename.PrepareDirectoryRename(moveKey,moveSource,moveTarget,moveSource,moveTarget);
            Directory.Move(moveSource,moveTarget);
            var moved=rename.RecoverPendingRenames();
            if(moved.Applied.Count!=1||moved.Applied[0].Id!=moveKey)
                throw new Exception("Cross-parent move was not recovered.");
            rename.CompleteDirectoryRename(moveKey);
            destination=Path.Combine(moveTarget,"new.jpg");
            VerifySameImage(database,id,destination,thumbnail,pack);

            // Verified copy publishes all files and empty children, keeps
            // source untouched, and can recover a lost publication receipt.
            Directory.CreateDirectory(Path.Combine(moveTarget,"Empty"));
            File.WriteAllText(Path.Combine(moveTarget,"notes.txt"),"retain all files");
            var copyTarget=Path.Combine(rootRenamed,"CopyTarget");
            var copyKey="folder:copy:"+Guid.NewGuid().ToString("N");
            bool interrupted=false;
            try
            {
                FolderTreeCopyService.Materialize(moveTarget,copyTarget,copyKey,false,
                    ()=>throw new InvalidOperationException("Simulated interruption after publication"),default);
            }
            catch(InvalidOperationException){interrupted=true;}
            if(!interrupted||!Directory.Exists(copyTarget)||!File.Exists(destination))
                throw new Exception("Copy interruption did not preserve both trees.");
            bool acknowledged=false;
            FolderTreeCopyService.Materialize(moveTarget,copyTarget,copyKey,false,()=>acknowledged=true,default);
            if(!acknowledged||!File.ReadAllBytes(Path.Combine(copyTarget,"new.jpg")).SequenceEqual(File.ReadAllBytes(destination))||
               File.ReadAllText(Path.Combine(copyTarget,"notes.txt"))!="retain all files"||
               !Directory.Exists(Path.Combine(copyTarget,"Empty"))||
               Directory.EnumerateFiles(copyTarget).Count()!=2||
               (File.GetAttributes(copyTarget)&(FileAttributes.Hidden|FileAttributes.System))!=0)
                throw new Exception("Folder copy did not publish its verified complete tree.");
            FolderTreeCopyService.Materialize(moveTarget,copyTarget,copyKey,true,
                ()=>throw new Exception("Published copy must not replay"),default);
            bool collision=false;
            try
            {
                FolderTreeCopyService.Materialize(moveTarget,copyTarget,"folder:copy:"+Guid.NewGuid().ToString("N"),false,()=>{},default);
            }
            catch(IOException){collision=true;}
            if(!collision||!File.Exists(destination))
                throw new Exception("Folder copy overwrote a pre-existing directory.");
            VerifySameImage(database,id,destination,thumbnail,pack);

            // Exercise the cross-volume protocol using two actual catalog
            // owners. The disk test uses two directories on the CI volume;
            // it deliberately executes the copy/quarantine branch anyway.
            var otherRootPath=Path.Combine(sandbox,"SecondSource");
            Directory.CreateDirectory(otherRootPath);
            roots.Add(otherRootPath);
            var otherRoot=roots.GetAll().Single(r=>r.LocalPath==otherRootPath);
            var crossTarget=Path.Combine(otherRootPath,"Transferred");
            var crossKey="folder:move:"+Guid.NewGuid().ToString("N");
            _=new SchedulerTaskOrderStore(database);
            var priorOwner=roots.GetAll().Single(r=>r.LocalPath==rootRenamed);
            var accepted=roots.AcceptAutomaticChange($"automatic:{priorOwner.Id}:ScanFile:{destination}",
                new BackgroundFolderChange(priorOwner.Id,destination,BackgroundFolderChangeKind.ScanFile,Recursive:false));
            var held=FolderTreeCopyService.QuarantinePath(moveTarget,crossKey);
            rename.PrepareDirectoryRename(crossKey,moveTarget,crossTarget,moveTarget,crossTarget);
            bool published=false;
            FolderTreeCopyService.Materialize(moveTarget,crossTarget,crossKey,false,()=>published=true,default);
            if(!published||!CatalogRenameService.HasUncommittedMove(database,moveTarget)||
                !CatalogRenameService.HasUncommittedMove(database,crossTarget))
                throw new Exception("Transfer receipt did not protect both catalog scopes.");
            FolderTreeCopyService.VerifyTrees(moveTarget,crossTarget,default);
            Directory.Move(moveTarget,held);
            FolderTreeCopyService.VerifyTrees(held,crossTarget,default);
            var interruptedMove=rename.RecoverPendingRenames();
            if(interruptedMove.Applied.Count!=0||interruptedMove.Unresolved.All(r=>r.Id!=crossKey))
                throw new Exception("Legacy startup recovery consumed the cross-volume move receipt.");
            rename.RebaseDirectory(moveTarget,crossTarget,moveTarget,crossTarget,crossKey,otherRoot.Id);
            destination=Path.Combine(crossTarget,"new.jpg");
            VerifySameImage(database,id,destination,thumbnail,pack);
            var rebased=roots.GetPendingAutomaticChanges().Single(row=>row.Change.Path==destination);
            if(rebased.Order!=accepted.Order||rebased.Change.MonitoredFolderId!=otherRoot.Id||
               rebased.Revision==accepted.Revision||rebased.Key!=$"automatic:{otherRoot.Id}:ScanFile:{destination}")
                throw new Exception("Accepted watcher work did not follow its moved image.");
            using(var db=database.OpenConnection())using(var check=db.CreateCommand())
            {
                check.CommandText="SELECT COUNT(*) FROM images i JOIN photo_folders f ON f.id=i.photo_folder_id WHERE i.id=$id AND i.folder_id=$owner AND f.monitored_folder_id=$owner";
                check.Parameters.AddWithValue("$id",id);check.Parameters.AddWithValue("$owner",otherRoot.Id);
                if(Convert.ToInt32(check.ExecuteScalar())!=1)throw new Exception("Cross-owner move lost catalog ownership.");
            }
            // Never remove a nonidentical source. Even after an interruption
            // midway through cleanup, verified remaining entries can resume.
            File.WriteAllText(Path.Combine(crossTarget,"notes.txt"),"different");
            bool mismatch=false;
            try{FolderTreeCopyService.RemoveVerifiedSource(held,crossTarget,default);}
            catch(IOException){mismatch=true;}
            if(!mismatch||!File.Exists(Path.Combine(held,"notes.txt")))
                throw new Exception("Cleanup removed an unverified original.");
            File.WriteAllText(Path.Combine(crossTarget,"notes.txt"),"retain all files");
            FolderTreeCopyService.RemoveVerifiedSource(held,crossTarget,default);
            rename.CompleteDirectoryRename(crossKey);
            if(Directory.Exists(held)||Directory.Exists(moveTarget)||!Directory.Exists(crossTarget))
                throw new Exception("Cross-owner cleanup did not complete.");
            VerifySameImage(database,id,destination,thumbnail,pack);
            AssertThumbnailCacheCleanup(sandbox);
            Console.WriteLine(
                "PASS: Folder moves preserve identity across owners; staged copy, interrupted transfer, and verified cleanup retain data.");
        }
        finally
        {
            try { Directory.Delete(sandbox, true); }
            catch (IOException) { }
        }
    }

    private static void AssertThumbnailCacheCleanup(string sandbox)
    {
        if(!OperatingSystem.IsWindows())return;
        var source=Path.Combine(sandbox,"cache-cleanup-source");
        var target=Path.Combine(sandbox,"cache-cleanup-target");
        var child=Path.Combine(source,"nested");
        Directory.CreateDirectory(child);
        var cache=Path.Combine(child,"Thumbs.db");
        var photo=Path.Combine(child,"photo.jpg");
        File.WriteAllBytes(cache,[1,2,3]);
        File.WriteAllBytes(photo,[4,5,6]);
        string key="folder:move:"+Guid.NewGuid().ToString("N");
        FolderTreeCopyService.CacheCleanupDirectory[] pending;
        using(var locked=new FileStream(cache,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            var entries=FolderTreeCopyService.PlanProgressiveCopy(source,key,default);
            if(entries.Any(FolderTreeCopyService.IsThumbnailCache))
                throw new Exception("Cache appeared in the copy manifest.");
            FolderTreeCopyService.Materialize(source,target,key,false,()=>{},default);
            if(File.Exists(Path.Combine(target,"nested","Thumbs.db"))||
                !FolderTreeCopyService.VerifyTreesIgnoringThumbnailCache(source,target,default))
                throw new Exception("Cache affected verified copy.");
            pending=FolderTreeCopyService.RemoveVerifiedSourceIgnoringThumbnailCache(source,target,default);
            if(pending.Length!=2||File.Exists(photo)||!File.Exists(cache)||
                !File.ReadAllBytes(Path.Combine(target,"nested","photo.jpg")).SequenceEqual(new byte[]{4,5,6}))
                throw new Exception("Locked cache blocked verified source cleanup or lost data.");
            pending=FolderTreeCopyService.RetryThumbnailCacheCleanup(pending,default);
            if(pending.Length!=2)throw new Exception("Locked cache cleanup was forgotten.");
        }
        // Reload the exact serialized identities, just as a durable recipe
        // does after process restart.
        pending=System.Text.Json.JsonSerializer.Deserialize<FolderTreeCopyService.CacheCleanupDirectory[]>(
            System.Text.Json.JsonSerializer.Serialize(pending))!;
        if(FolderTreeCopyService.RetryThumbnailCacheCleanup(pending,default).Length!=0||Directory.Exists(source))
            throw new Exception("Released cache and empty parent folders were not removed.");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(child,"new.txt"),"new user data");
        FolderTreeCopyService.RetryThumbnailCacheCleanup(pending,default);
        if(!File.Exists(Path.Combine(child,"new.txt")))
            throw new Exception("Cache retry deleted unrelated user data.");
    }

    private static void VerifySameImage(LocalDatabase database, long id,
        string expectedPath, string thumb, string pack)
    {
        using var db = database.OpenConnection();
        using var c = db.CreateCommand();
        c.CommandText = """
            SELECT i.id, i.local_path, i.thumbnail_path, i.file_size, i.modified_utc_ticks,
                   t.pack_file, tg.keywords, x.gps_latitude,x.gps_longitude,
                   f.id,f.person_id,f.assignment_state,a.model_key,hex(a.pixel_fingerprint)
            FROM images i
            JOIN thumbnail_entries t ON t.image_id=i.id AND t.tier=384
            JOIN image_tags tg ON tg.image_id=i.id
            JOIN image_exif x ON x.image_id=i.id
            JOIN face_analysis a ON a.image_id=i.id
            JOIN face_observations f ON f.image_id=i.id
            WHERE i.id=$id;
            """;
        c.Parameters.AddWithValue("$id", id);
        using var r = c.ExecuteReader();
        if (!r.Read() || r.GetInt64(0) != id ||
            !string.Equals(r.GetString(1), expectedPath,
                StringComparison.OrdinalIgnoreCase) ||
            r.GetString(2) != thumb || r.GetInt64(3) != 4 ||
            r.GetInt64(4) != 13579 || r.GetString(5) != pack ||
            r.GetString(6) != "retain-me" || r.GetDouble(7)!=53.5 || r.GetDouble(8)!=10.25 ||
            r.GetInt64(9)!=99 || r.GetInt64(10)!=99 || r.GetInt64(11)!=1 ||
            r.GetString(12)!="retain-model" || r.GetString(13)!=new string('0',64) ||
            !File.Exists(expectedPath))
            throw new Exception("Rename/Move replaced the image identity, annotations or cached content.");
    }
}
