using System.IO.Compression;
using PCasa.App.Data;
using PCasa.App.Services;

// Exercise the real portable archive implementation and scheduler against
// isolated roots, with no writes to the executing user's PCasa profile.
internal static class DatabaseBackupSettingsTests
{
    private sealed class InlineProgress(Action<DatabaseBackupProgress> report)
        : IProgress<DatabaseBackupProgress>
    {
        public void Report(DatabaseBackupProgress value) => report(value);
    }

    private sealed class RestoreProgress(Action<DatabaseMaintenanceOperationProgress> report)
        : IProgress<DatabaseMaintenanceOperationProgress>
    {
        public void Report(DatabaseMaintenanceOperationProgress value) => report(value);
    }

    private static void SelectiveRestorePreservesDestination(string root,string work)
    {
        var sourceDir=Directory.CreateDirectory(Path.Combine(root,"merge-source")).FullName;
        var targetDir=Directory.CreateDirectory(Path.Combine(root,"merge-target")).FullName;
        var selected=Path.Combine(root,"nas-S");
        var local=Path.Combine(root,"local-C");
        var backupDb=new LocalDatabase(Path.Combine(sourceDir,"pcasa.db"));
        var liveDb=new LocalDatabase(Path.Combine(targetDir,"pcasa.db"));
        void Seed(LocalDatabase catalog,string directory,string path,string tag,byte value)
        {
            catalog.Initialize();
            var folder=new FolderRepository(catalog);
            folder.Add(path);
            var id=folder.GetAll().Single().Id;
            var thumb=Path.Combine(Directory.CreateDirectory(Path.Combine(directory,"thumbnails")).FullName,"same.jpg");
            File.WriteAllBytes(thumb,[value]);
            File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(directory,"browse-cache")).FullName,"same.pack"),[value]);
            using var db=catalog.OpenConnection();using var cmd=db.CreateCommand();
            cmd.CommandText="""
                INSERT INTO photo_folders(id,monitored_folder_id,local_path,canonical_path,display_name,indexed_utc)
                VALUES(1,$id,$path,$path,'Photos','2026-01-01');
                INSERT INTO images(id,folder_id,photo_folder_id,local_path,canonical_path,file_name,extension,file_size,
                    modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES(1,$id,1,$image,$image,'photo.jpg','.jpg',1,1,1,1,$thumb,'2026-01-01');
                UPDATE images SET content_sha256=$sourceHash WHERE id=1;
                INSERT INTO pixel_hashes(source_sha256,pixel_sha256) VALUES($sourceHash,$pixelHash);
                INSERT INTO image_tags VALUES(1,$tag,1);
                INSERT INTO image_favorites VALUES(1);
                INSERT INTO thumbnail_entries(image_id,tier,pack_file,byte_offset,byte_length,pixel_width,pixel_height,source_modified_utc_ticks)
                VALUES(1,384,'same.pack',0,1,1,1,1);
                INSERT INTO face_people(id,tag_key,tag) VALUES(1,$tag,$tag);
                INSERT INTO face_analysis VALUES(1,'test',X'01','2026-01-01');
                INSERT INTO face_observations(id,image_id,person_id,x,y,width,height,detection_score,embedding,assignment_state)
                VALUES(1,1,1,0,0,0.5,0.5,1,X'0102',1);
                INSERT INTO face_external_links VALUES(1,'gedcom','tree',$tag);
                """;
            cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$path",path);
            cmd.Parameters.AddWithValue("$image",Path.Combine(path,"photo.jpg"));cmd.Parameters.AddWithValue("$thumb",thumb);
            cmd.Parameters.AddWithValue("$tag",tag);
            cmd.Parameters.AddWithValue("$sourceHash",Enumerable.Repeat(value,32).ToArray());
            cmd.Parameters.AddWithValue("$pixelHash",Enumerable.Repeat((byte)(value+1),32).ToArray());
            cmd.ExecuteNonQuery();
        }
        Seed(backupDb,sourceDir,selected,"NasPerson",7);
        new FolderRepository(backupDb).Add(local);
        Seed(liveDb,targetDir,local,"LocalPerson",9);
        var source=new DatabaseMaintenance(sourceDir,sourceDir,work);
        var target=new DatabaseMaintenance(targetDir,targetDir,work);
        var zip=Path.Combine(root,"selective.zip");
        source.Backup(zip);
        var choices=source.InspectBackup(zip).Select(f=>new DatabaseMaintenance.FolderChoice(
            f.Id,f.LocalPath,f.CanonicalPath,f.LocalPath,f.LocalPath==selected)).ToArray();
        target.Restore(zip,choices);
        if(target.ReadSummary().Images!=2||target.ReadSummary().Roots!=2)
            throw new Exception("Selective restore replaced an unselected destination root.");
        using var db=liveDb.OpenConnection();using var check=db.CreateCommand();
        check.CommandText="""
            SELECT i.id,i.local_path,i.thumbnail_path,t.pack_file,p.tag,l.external_id,
                EXISTS(SELECT 1 FROM image_favorites f WHERE f.image_id=i.id), h.pixel_sha256
            FROM images i JOIN pixel_hashes h ON h.source_sha256=i.content_sha256 JOIN thumbnail_entries t ON t.image_id=i.id
            JOIN face_observations o ON o.image_id=i.id JOIN face_people p ON p.id=o.person_id
            JOIN face_external_links l ON l.person_id=p.id
            JOIN image_tags k ON k.image_id=i.id AND k.keywords=p.tag
            ORDER BY i.id;
            """;
        using var rows=check.ExecuteReader();
        foreach(var (path,tag,value) in new[]{(local,"LocalPerson",(byte)9),(selected,"NasPerson",(byte)7)})
        {
            if(!rows.Read()||rows.GetString(1)!=Path.Combine(path,"photo.jpg")||
                rows.GetString(4)!=tag||rows.GetString(5)!=tag||rows.GetInt32(6)!=1||
                !((byte[])rows.GetValue(7)).SequenceEqual(Enumerable.Repeat((byte)(value+1),32))||
                !File.ReadAllBytes(rows.GetString(2)).SequenceEqual(new[]{value})||
                !File.ReadAllBytes(Path.Combine(targetDir,"browse-cache",rows.GetString(3))).SequenceEqual(new[]{value})||
                (path==local&&(rows.GetInt64(0)!=1||rows.GetString(3)!="same.pack")))
                throw new Exception("Selective restore lost source/destination metadata, IDs or preview bytes.");
        }
        if(rows.Read())throw new Exception("Unexpected image after selective restore.");
        rows.Dispose();check.Dispose();db.Dispose();
        var catalogOnly=Path.Combine(root,"catalog-only.zip");
        source.Backup(catalogOnly,includeGalleryPreviews:false);
        if(source.InspectBackupDetails(catalogOnly).HasGalleryPreviews||!source.InspectBackupDetails(zip).HasGalleryPreviews)
            throw new Exception("Preview availability did not follow archived entries.");
        using(var archive=ZipFile.OpenRead(catalogOnly))
            if(archive.Entries.Any(e=>e.FullName.StartsWith("thumbnails/")||e.FullName.StartsWith("browse-cache/")))
                throw new Exception("Catalog-only backup included preview files.");
        foreach(var archive in new[]{catalogOnly,zip})
        {
            var withoutPreviews=Directory.CreateDirectory(Path.Combine(root,"without-"+Path.GetFileNameWithoutExtension(archive))).FullName;
            var destinationDb=new LocalDatabase(Path.Combine(withoutPreviews,"pcasa.db"));
            Seed(destinationDb,withoutPreviews,local,"LocalPerson",9);
            var maintenance=new DatabaseMaintenance(withoutPreviews,withoutPreviews,work);
            if(!maintenance.Restore(archive,choices,includeGalleryPreviews:archive==catalogOnly))
                throw new Exception("Missing or unchecked previews did not request regeneration.");
            using var connection=destinationDb.OpenConnection();using var verify=connection.CreateCommand();
            verify.CommandText="""
                SELECT i.thumbnail_path, (SELECT count(*) FROM thumbnail_entries t WHERE t.image_id=i.id),
                    EXISTS(SELECT 1 FROM image_favorites f WHERE f.image_id=i.id),
                    EXISTS(SELECT 1 FROM face_observations o WHERE o.image_id=i.id),
                    EXISTS(SELECT 1 FROM image_tags k WHERE k.image_id=i.id AND k.keywords=$tag)
                FROM images i WHERE i.local_path=$path;
                """;
            verify.Parameters.AddWithValue("$tag","NasPerson");
            verify.Parameters.AddWithValue("$path",Path.Combine(selected,"photo.jpg"));
            using(var donor=verify.ExecuteReader())
                if(!donor.Read()||donor.GetString(0)!=""||donor.GetInt32(1)!=0||
                    donor.GetInt32(2)!=1||donor.GetInt32(3)!=1||donor.GetInt32(4)!=1)
                    throw new Exception("Regenerating previews lost catalog metadata or retained stale preview references.");
            verify.Parameters["$tag"].Value="LocalPerson";
            verify.Parameters["$path"].Value=Path.Combine(local,"photo.jpg");
            using(var retained=verify.ExecuteReader())
                if(!retained.Read()||retained.GetInt32(1)!=1||!File.ReadAllBytes(retained.GetString(0)).SequenceEqual(new byte[]{9}))
                    throw new Exception("Regeneration affected an unrelated destination preview.");
        }
    }

    private static void RawLinkRestore(string root,string work)
    {
        var sourceDir=Directory.CreateDirectory(Path.Combine(root,"raw-link-source")).FullName;
        var targetDir=Directory.CreateDirectory(Path.Combine(root,"raw-link-target")).FullName;
        var splitDir=Directory.CreateDirectory(Path.Combine(root,"raw-link-split")).FullName;
        var raw=Path.Combine(root,"R");
        var jpg=Path.Combine(root,"S");
        var local=Path.Combine(root,"C");
        var sourceDb=new LocalDatabase(Path.Combine(sourceDir,"pcasa.db"));
        var liveDb=new LocalDatabase(Path.Combine(targetDir,"pcasa.db"));
        var splitDb=new LocalDatabase(Path.Combine(splitDir,"pcasa.db"));
        long Seed(LocalDatabase catalog,string monitored,string directory,string name)
        {
            var folders=new FolderRepository(catalog);
            var monitoredId=folders.GetAll().FirstOrDefault(f=>f.LocalPath==monitored)?.Id;
            if(monitoredId is null)
            {
                folders.Add(monitored);
                monitoredId=folders.GetAll().Single(f=>f.LocalPath==monitored).Id;
            }
            using var db=catalog.OpenConnection();using var cmd=db.CreateCommand();
            cmd.CommandText="""
                INSERT INTO photo_folders(monitored_folder_id,local_path,canonical_path,display_name,indexed_utc)
                VALUES($root,$dir,$dir,'Photos','2026-01-01') ON CONFLICT(canonical_path) DO NOTHING;
                INSERT INTO images(folder_id,photo_folder_id,local_path,canonical_path,file_name,extension,file_size,
                    modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES($root,(SELECT id FROM photo_folders WHERE canonical_path=$dir),
                    $path,$path,$name,$ext,1,1,1,1,'','2026-01-01') RETURNING id;
                """;
            cmd.Parameters.AddWithValue("$root",monitoredId.Value);
            cmd.Parameters.AddWithValue("$dir",directory);
            cmd.Parameters.AddWithValue("$path",Path.Combine(directory,name));
            cmd.Parameters.AddWithValue("$name",name);
            cmd.Parameters.AddWithValue("$ext",Path.GetExtension(name));
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
        foreach(var db in new[]{sourceDb,liveDb,splitDb})db.Initialize();
        var rawId=Seed(sourceDb,raw,raw,"Photo.ARW");
        var outputId=Seed(sourceDb,jpg,jpg,"photo.jpg");
        var cameraJpeg=Seed(sourceDb,raw,raw,"photo.jpg");
        var jpegOriginal=Seed(sourceDb,raw,raw,"edited.jpg");
        Seed(sourceDb,jpg,jpg,"edited.jpg");
        var undeveloped=Seed(sourceDb,raw,raw,"untouched.jpg");
        Seed(sourceDb,raw,Path.Combine(raw,"child"),"child.jpg");
        Seed(sourceDb,jpg,jpg,"photo.tif");
        var unmatchedOutput=Seed(sourceDb,jpg,jpg,"unmatched.jpg");
        Seed(sourceDb,jpg,Path.Combine(jpg,"child"),"photo.jpg");
        Seed(sourceDb,raw,raw,"ambiguous.arw");
        Seed(sourceDb,raw,raw,"ambiguous.cr2");
        Seed(sourceDb,jpg,jpg,"ambiguous.jpg");
        Seed(sourceDb,local,local,"PC.jpg");
        var localId=Seed(liveDb,local,local,"Notebook.jpg");
        Seed(splitDb,local,local,"Notebook.jpg");
        bool IsRaw(string name)=>Path.GetExtension(name).Equals(".arw",StringComparison.OrdinalIgnoreCase)||name.EndsWith(".cr2");
        bool IsOutput(string name)=>name.EndsWith(".jpg")||name.EndsWith(".tif");
        // Both a real previous schema and an incorrectly stamped current schema
        // must be upgraded without replacing catalog identities or queued requests.
        var journal=new DurablePackageJournal(sourceDb);
        journal.Put("schema35-preserved","tag-edit-v2","{}",SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan);
        foreach(var version in new[]{36,37})
        {
            using(var db=sourceDb.OpenConnection())
            using(var cmd=db.CreateCommand())
            {
                cmd.CommandText="ALTER TABLE photo_folders DROP COLUMN is_raw_original; PRAGMA schema_version;";
                cmd.ExecuteNonQuery();
                cmd.CommandText="PRAGMA schema_version;";
                var cookie=Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key);";
                cmd.Parameters.AddWithValue("$key",$"catalog-schema-ready-v{version}:{cookie}");
                cmd.ExecuteNonQuery();
            }
            sourceDb.Initialize();
            sourceDb.Initialize();
            if(Image(sourceDb,Path.Combine(raw,"Photo.ARW"))!=rawId||
                !journal.Pending().Any(row=>row.Key=="schema35-preserved"))
                throw new Exception("Folder role migration lost catalog identity or a durable request.");
        }
        bool IsMarked(LocalDatabase catalog,string path)
        {
            using var db=catalog.OpenConnection();using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT is_raw_original FROM photo_folders WHERE local_path=$path;";
            cmd.Parameters.AddWithValue("$path",path);
            return Convert.ToInt32(cmd.ExecuteScalar())==1;
        }
        var repo=new MediaDerivationRepository(sourceDb);
        using(var cancelled=new CancellationTokenSource())
        {
            try
            {
                repo.PlanDevelopedFolders(raw,jpg,IsRaw,IsOutput,(done,total)=>{if(done==1)cancelled.Cancel();},cancelled.Token);
                throw new Exception("RAW links did not honor cancellation.");
            }
            catch(OperationCanceledException){}
            if(repo.Related(rawId).Count!=0||IsMarked(sourceDb,raw))throw new Exception("Cancelled RAW links leaked a partial transaction.");
        }
        var result=repo.PlanDevelopedFolders(raw,jpg,IsRaw,IsOutput);
        if(result.Pairs.Count!=3||result.Unmatched!=1||result.Ambiguous!=1||
            repo.Related(rawId).Count!=0||
            !IsMarked(sourceDb,raw)||IsMarked(sourceDb,jpg)||IsMarked(sourceDb,Path.Combine(raw,"child")))
            throw new Exception("RAW folder planning created links without verified XMP or failed exact matching.");
        // Simulate XMP that has actually been verified by the shared import
        // reader; planning itself must never create a catalog-only relation.
        var imageRepository=new ImageCatalogRepository(sourceDb);
        void Observe(long id,params string[] values)
        {
            string path;
            using(var db=sourceDb.OpenConnection())using(var cmd=db.CreateCommand())
            {
                cmd.CommandText="SELECT canonical_path FROM images WHERE id=$id;";
                cmd.Parameters.AddWithValue("$id",id);
                path=(string)cmd.ExecuteScalar()!;
            }
            var json=System.Text.Json.JsonSerializer.Serialize(new Dictionary<string,string[]>
                {["XMP-dc:Relation"]=values});
            using var session=imageRepository.CreateScanSession();
            session.SaveExif(path,1,1,new ImageExifData(json,null,null,null,null,null,null));
        }
        string Uuid(long id)=>id.ToString("x32");
        foreach(var source in result.Pairs.Select(x=>x.Source).Distinct())
            Observe(source,"urn:pcasa:asset:"+Uuid(source));
        foreach(var pair in result.Pairs)
            Observe(pair.Output,"urn:pcasa:asset:"+Uuid(pair.Output),"urn:pcasa:raw:uuid:"+Uuid(pair.Source));
        if(repo.Related(rawId).Count!=2||repo.Related(outputId).Single().ImageId!=rawId||
            repo.Related(cameraJpeg).Count!=0||repo.Related(jpegOriginal).Count!=1||repo.Related(undeveloped).Count!=0||
            repo.PlanDevelopedFolders(raw,jpg,IsRaw,IsOutput).Pairs.Count!=3)
            throw new Exception("Verified portable RAW links or repeated folder planning failed.");
        var cache=new BrowseCacheRepository(sourceDb);
        foreach(var entries in new[]{cache.GetPresentationEntries(384,new[]{jpegOriginal,undeveloped,outputId,cameraJpeg}),
            cache.GetGalleryProjection(384)})
        {
            var developed=entries.Single(row=>row.ImageId==jpegOriginal);
            var plain=entries.Single(row=>row.ImageId==undeveloped);
            if(!developed.IsRawDeveloped||plain.IsRawDeveloped||
                entries.Single(row=>row.ImageId==cameraJpeg).IsRawDeveloped)
                throw new Exception("Stored RAW provenance differs between sparse and full gallery reads.");
        }
        // Archive a faithful preceding-schema donor with both portable and
        // old catalog-only identities. Restore must not resurrect the latter.
        using(var con=sourceDb.OpenConnection())
        using(var cmd=con.CreateCommand())
        {
            cmd.CommandText="""
                DROP VIEW image_derivation_status;
                DROP TRIGGER derivation_portable_identity_insert;
                DROP TRIGGER derivation_portable_identity_update;
                ALTER TABLE derivation_assets ADD COLUMN raw_developed INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE derivation_assets ADD COLUMN panorama_used INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE derivation_assets ADD COLUMN publication_key TEXT;
                CREATE VIEW image_derivation_status AS
                SELECT image_id,(raw_developed << 4)|(panorama_used << 5)|(panorama_result << 6) AS flags
                FROM derivation_assets WHERE image_id IS NOT NULL;
                INSERT INTO derivation_assets(image_id,identity_key,raw_developed) VALUES($source,'manual:legacy-source',1);
                INSERT INTO derivation_assets(image_id,identity_key,panorama_result) VALUES($output,'output:legacy-result',1);
                INSERT INTO media_derivations SELECT a.id,b.id,1 FROM derivation_assets a,derivation_assets b
                    WHERE a.image_id=$source AND b.image_id=$output;
                """;
            cmd.Parameters.AddWithValue("$source",undeveloped);
            cmd.Parameters.AddWithValue("$output",unmatchedOutput);
            cmd.ExecuteNonQuery();
            cmd.Parameters.Clear();
            cmd.CommandText="PRAGMA schema_version;";
            var cookie=Convert.ToInt64(cmd.ExecuteScalar());
            cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key);";
            cmd.Parameters.AddWithValue("$key","catalog-schema-ready-v36:"+cookie);
            cmd.ExecuteNonQuery();
        }
        var backup=new DatabaseMaintenance(sourceDir,sourceDir,work);
        var target=new DatabaseMaintenance(targetDir,targetDir,work);
        var split=new DatabaseMaintenance(splitDir,splitDir,work);
        var archive=Path.Combine(root,"raw-links.zip");
        backup.Backup(archive);
        var roots=backup.InspectBackup(archive);
        DatabaseMaintenance.FolderChoice[] Select(params string[] paths)=>roots.Select(f=>
            new DatabaseMaintenance.FolderChoice(f.Id,f.LocalPath,f.CanonicalPath,f.LocalPath,paths.Contains(f.LocalPath))).ToArray();
        long Image(LocalDatabase catalog,string path)
        {
            using var db=catalog.OpenConnection();using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT id FROM images WHERE local_path=$path;";
            cmd.Parameters.AddWithValue("$path",path);
            return Convert.ToInt64(cmd.ExecuteScalar()??throw new Exception("Expected image missing: "+path));
        }
        void VerifyLinks(LocalDatabase catalog)
        {
            var r=Image(catalog,Path.Combine(raw,"Photo.ARW"));
            var j=Image(catalog,Path.Combine(jpg,"photo.jpg"));
            var links=new MediaDerivationRepository(catalog);
            var e=Image(catalog,Path.Combine(raw,"edited.jpg"));
            if(links.Related(r).Count!=2||links.Related(j).Single().ImageId!=r||
                links.Related(e).Single().ImageId!=Image(catalog,Path.Combine(jpg,"edited.jpg"))||
                !IsMarked(catalog,raw)||IsMarked(catalog,jpg)||IsMarked(catalog,Path.Combine(raw,"child")))
                throw new Exception("Cross-root RAW relationships were not restored.");
            using var db=catalog.OpenConnection();using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT flags FROM image_derivation_status WHERE image_id=$id;";
            cmd.Parameters.AddWithValue("$id",r);
            if((Convert.ToInt32(cmd.ExecuteScalar())&16)==0)throw new Exception("RAW developed marker missing.");
            var legacySource=Image(catalog,Path.Combine(raw,"untouched.jpg"));
            var legacyOutput=Image(catalog,Path.Combine(jpg,"unmatched.jpg"));
            if(links.Related(legacySource).Count!=0 || links.Related(legacyOutput).Count!=0)
                throw new Exception("Restoring a previous-schema donor resurrected a catalog-only link.");
            cmd.CommandText="SELECT COUNT(*) FROM derivation_assets WHERE image_id IN ($legacySource,$legacyOutput);";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$legacySource",legacySource);
            cmd.Parameters.AddWithValue("$legacyOutput",legacyOutput);
            if(Convert.ToInt32(cmd.ExecuteScalar())!=0)
                throw new Exception("Restored legacy status was not removed.");

        }
        target.Restore(archive,Select(raw,jpg));
        VerifyLinks(liveDb);
        if(Image(liveDb,Path.Combine(local,"Notebook.jpg"))!=localId)
            throw new Exception("Selective RAW restore replaced an unrelated local image.");
        var previous=Path.Combine(targetDir,"restore-previous");
        var priorDb=new LocalDatabase(Path.Combine(previous,"pcasa.db"));
        if(Image(priorDb,Path.Combine(local,"Notebook.jpg"))!=localId)
            throw new Exception("Previous catalog missing after successful restore.");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        split.Restore(archive,Select(raw));
        if(new MediaDerivationRepository(splitDb).Related(Image(splitDb,Path.Combine(raw,"Photo.ARW"))).Count!=0)
            throw new Exception("Excluded output unexpectedly created a live link.");
        split.Restore(archive,Select(jpg));
        VerifyLinks(splitDb);
        // A second successful publication replaces the single recovery version.
        target.Restore(archive,Select(raw,jpg));
        if(Image(priorDb,Path.Combine(raw,"Photo.ARW"))<=0 ||
            Directory.GetFiles(previous).Count(f=>Path.GetFileName(f)=="pcasa.db")!=1)
            throw new Exception("Previous database was not replaced with the immediate predecessor.");
        VerifyLinks(liveDb);
        var moved=Path.Combine(root,"R-moved");
        new CatalogRenameService(liveDb).RebaseDirectory(raw,moved,raw,moved);
        if(!IsMarked(liveDb,moved)||new MediaDerivationRepository(liveDb)
            .Related(Image(liveDb,Path.Combine(moved,"edited.jpg"))).Single().ImageId!=
                Image(liveDb,Path.Combine(jpg,"edited.jpg")))
            throw new Exception("Moving the original folder lost its role or JPEG development pair.");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    public static async Task Run(string parent)
    {
        var root = Path.Combine(parent, "backup-settings-regression");
        var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        var profile = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
        var targetProfile = Directory.CreateDirectory(Path.Combine(root, "target-profile")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var database = new LocalDatabase(Path.Combine(data, "pcasa.db"));
        database.Initialize();
        var original = Directory.CreateDirectory(Path.Combine(root, "photos")).FullName;
        new FolderRepository(database).Add(original);
        var service = new DatabaseMaintenance(data, profile, work);
        var restored = new DatabaseMaintenance(target, targetProfile, work);
        const string program = "{\"Theme\":\"Light\"}";
        const string external = "{\"Programs\":[]}";
        const string raw = "{\"RawExtension\":\".jpg\"}";
        const string undo = "{\"MaximumVersionsPerImage\":8}";
        const string localValue = "{\"Local\":true}";
        const string mergedAppearance = "{\"Local\":true,\"Theme\":\"Light\"}";
        File.WriteAllText(Path.Combine(profile, "appearance.json"), program);
        File.WriteAllText(Path.Combine(profile, "external-editors.json"), external);
        File.WriteAllText(Path.Combine(profile, "raw-output.json"), raw);
        File.WriteAllText(Path.Combine(data, "undo-options.json"), undo);
        File.WriteAllText(Path.Combine(profile, "carddav.json"), "{\"ProtectedPassword\":\"never-export\"}");
        File.WriteAllText(Path.Combine(profile, "session.json"), "{}");
        foreach(var name in new[]{"scan-settings.json","raw-preview-cache.json","ui-settings.json","folder-tree.json"})
            File.WriteAllText(Path.Combine(profile,name),"{}");

        var previews = Directory.CreateDirectory(Path.Combine(data, "thumbnails")).FullName;
        var browse = Directory.CreateDirectory(Path.Combine(data, "browse-cache")).FullName;
        File.WriteAllBytes(Path.Combine(previews, "stored.jpg"), new byte[65536]);
        File.WriteAllBytes(Path.Combine(browse, "stored.pack"), new byte[65536]);
        var archive = Path.Combine(root, "both.zip");
        var both = new DatabaseMaintenance.SettingsSelection(true, true);
        service.Backup(archive, settings: both);
        var info = service.InspectBackupDetails(archive);
        if (info.AvailableSettings != both || info.Folders.Count != 1)
            throw new Exception("Backup settings discovery failed.");
        using (var zip = ZipFile.OpenRead(archive))
        {
            foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("thumbnails/") || e.FullName.StartsWith("browse-cache/")))
                if (entry.CompressedLength != entry.Length)
                    throw new Exception("Already encoded previews must use ZIP storage without compression.");
            var names = zip.Entries.Select(entry => entry.FullName).ToHashSet();
            if (!names.Contains("settings/program/appearance.json") ||
                !names.Contains("settings/program/undo-options.json") ||
                !names.Contains("settings/external/external-editors.json") ||
                !names.Contains("settings/external/raw-output.json") ||
                names.Any(name => name.Contains("carddav", StringComparison.OrdinalIgnoreCase) ||
                                  name.Contains("session.json", StringComparison.OrdinalIgnoreCase) ||
                                  name.EndsWith("scan-settings.json")||name.EndsWith("raw-preview-cache.json")||
                                  name.EndsWith("ui-settings.json")||name.EndsWith("folder-tree.json")))
                throw new Exception("Backup violated the settings allowlist.");
        }
        if (DatabaseMaintenance.CompareLocation(true,"volume:A","volume:a") != DatabaseMaintenance.RestoreLocation.Matching ||
            DatabaseMaintenance.CompareLocation(true,"unc:server1","unc:server2") != DatabaseMaintenance.RestoreLocation.Different ||
            DatabaseMaintenance.CompareLocation(true,null,"volume:A") != DatabaseMaintenance.RestoreLocation.Unknown ||
            DatabaseMaintenance.CompareLocation(false,"volume:A","volume:A") != DatabaseMaintenance.RestoreLocation.Matching)
            throw new Exception("Restore location identity comparison failed.");
        // Availability and identity are UI defaults, not restore permissions.
        // An explicitly selected missing target must pass mapping validation.
        var offlineTarget = Path.Combine(root,"not-created-restore-target");
        var offlineChoices = info.Folders.Select(folder => new DatabaseMaintenance.FolderChoice(
            folder.Id, folder.LocalPath, folder.CanonicalPath, offlineTarget, true)).ToArray();
        if(offlineChoices.Length==1)
            DatabaseMaintenance.ValidateRestoreChoices(info.Folders,offlineChoices);
        var choices = info.Folders.Select(folder => new DatabaseMaintenance.FolderChoice(
            folder.Id, folder.LocalPath, folder.CanonicalPath, folder.LocalPath, true)).ToArray();

        // Each checkbox is independent in both directions. CardDAV and
        // absent optional settings always keep the destination value.
        foreach (var selection in new DatabaseMaintenance.SettingsSelection[] {
            default, new(true, false), new(false, true), both })
        {
            var selectedArchive = Path.Combine(root,
                $"settings-{selection.ProgramSettings}-{selection.ExternalPrograms}.zip");
            service.Backup(selectedArchive, settings: selection);
            if (service.InspectBackupDetails(selectedArchive).AvailableSettings != selection)
                throw new Exception("Backup ignored independent settings selection.");

            File.WriteAllText(Path.Combine(targetProfile, "appearance.json"), localValue);
            File.WriteAllText(Path.Combine(targetProfile, "external-editors.json"), localValue);
            File.WriteAllText(Path.Combine(targetProfile, "raw-output.json"), localValue);
            File.WriteAllText(Path.Combine(targetProfile, "carddav.json"), localValue);
            File.WriteAllText(Path.Combine(targetProfile, "viewer-settings.json"), localValue);
            File.WriteAllText(Path.Combine(target, "undo-options.json"), localValue);

            restored.Restore(archive, choices, settings: selection);
            if (restored.ReadSummary().Roots != 1 ||
                File.ReadAllText(Path.Combine(targetProfile, "appearance.json")) !=
                    (selection.ProgramSettings ? mergedAppearance : localValue) ||
                File.ReadAllText(Path.Combine(target, "undo-options.json")) !=
                    (selection.ProgramSettings ? undo : localValue) ||
                File.ReadAllText(Path.Combine(targetProfile, "external-editors.json")) !=
                    (selection.ExternalPrograms ? external : localValue) ||
                File.ReadAllText(Path.Combine(targetProfile, "raw-output.json")) !=
                    (selection.ExternalPrograms ? raw : localValue) ||
                File.ReadAllText(Path.Combine(targetProfile, "carddav.json")) != localValue ||
                File.ReadAllText(Path.Combine(targetProfile, "viewer-settings.json")) != localValue)
                throw new Exception("Restore ignored settings selection or modified an excluded preference.");
        }

        var excluded = Directory.CreateDirectory(Path.Combine(root,"excluded")).FullName;
        new FolderRepository(database).Add(excluded);
        var partialArchive = Path.Combine(root,"partial.zip");
        service.Backup(partialArchive);
        var partialChoices = service.InspectBackup(partialArchive).Select(f=>new DatabaseMaintenance.FolderChoice(
            f.Id,f.LocalPath,f.CanonicalPath,f.LocalPath,f.LocalPath==original)).ToArray();
        restored.Restore(partialArchive,partialChoices);
        if(restored.ReadSummary().Roots!=1 ||
            File.Exists(Path.Combine(target,"thumbnails","stored.jpg")) ||
            File.Exists(Path.Combine(target,"browse-cache","stored.pack")) ||
            !File.Exists(Path.Combine(previews,"stored.jpg")))
            throw new Exception("Partial restore retained excluded cache bytes or affected the source.");

        // Catalog-only archives retain no settings and do not clear any
        // destination settings even if requested by a newer client.
        var oldArchive = Path.Combine(root, "settings-False-False.zip");
        restored.Restore(oldArchive, choices, settings: both);
        if (File.ReadAllText(Path.Combine(targetProfile, "external-editors.json")) != external ||
            File.ReadAllText(Path.Combine(targetProfile, "appearance.json")) != mergedAppearance)
            throw new Exception("Catalog-only backup modified settings.");

        // A granular archive strips runtime navigation state and can
        // restore a single preference group without replacing the catalog.
        var granularArchive=Path.Combine(root,"granular-settings.zip");
        File.WriteAllText(Path.Combine(profile,"appearance.json"),
            """{"Theme":"Dark","InfoRenameTemplates":{"Person":"{Personen}"},"SelectedTreePath":"source","LastVisibleImageId":42,"Language":"en","DuplicateScope":1}""");
        File.WriteAllText(Path.Combine(profile,"carddav.json"),
            """{"Enabled":false,"SyncMinutes":30,"ProtectedPassword":"never-export"}""");
        File.WriteAllText(Path.Combine(profile,"viewer-settings.json"),"""{"Zoom":true}""");
        service.Backup(granularArchive,settings:DatabaseMaintenance.SettingsSelection.Granular(
            new[]{"Darstellung","Namensvorlagen","CardDAV (Synchronisation)"}));
        using(var z=ZipFile.OpenRead(granularArchive))
        {
            if(z.GetEntry("settings/program/viewer-settings.json") is null)
                throw new Exception("Display settings omitted viewer preferences.");
            using var appearance=System.Text.Json.JsonDocument.Parse(z.GetEntry("settings/program/appearance.json")!.Open());
            if(appearance.RootElement.TryGetProperty("SelectedTreePath",out _)||
                appearance.RootElement.TryGetProperty("LastVisibleImageId",out _)||
                appearance.RootElement.TryGetProperty("Language",out _)||
                appearance.RootElement.TryGetProperty("DuplicateScope",out _))
                throw new Exception("Granular backup exported session state.");
            using var carddav=System.Text.Json.JsonDocument.Parse(z.GetEntry("settings/program/carddav.json")!.Open());
            if(carddav.RootElement.TryGetProperty("ProtectedPassword",out _))
                throw new Exception("Granular backup exported a Windows-bound credential.");
        }
        var available=service.InspectBackupDetails(granularArchive).AvailableCategories!;
        if(!available.ToHashSet().SetEquals(new[]{"Darstellung","Namensvorlagen","CardDAV (Synchronisation)"}))
            throw new Exception("Granular settings discovery did not preserve category identity.");
        File.WriteAllText(Path.Combine(targetProfile,"appearance.json"),
            """{"Theme":"Light","InfoRenameTemplates":{},"SelectedTreePath":"destination"}""");
        var dbBefore=File.ReadAllBytes(Path.Combine(target,"pcasa.db"));
        restored.Restore(granularArchive,Array.Empty<DatabaseMaintenance.FolderChoice>(),
            settings:DatabaseMaintenance.SettingsSelection.Granular(new[]{"Namensvorlagen"}),restoreCatalog:false);
        using(var local=System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(targetProfile,"appearance.json"))))
        {
            if(local.RootElement.GetProperty("Theme").GetString()!="Light"||
               local.RootElement.GetProperty("SelectedTreePath").GetString()!="destination"||
               local.RootElement.GetProperty("InfoRenameTemplates").GetProperty("Person").GetString()!="{Personen}"||
               !dbBefore.SequenceEqual(File.ReadAllBytes(Path.Combine(target,"pcasa.db"))))
                throw new Exception("Settings-only restore modified an unchecked preference or catalog.");
        }
        File.WriteAllText(Path.Combine(profile,"appearance.json"),program);
        File.WriteAllText(Path.Combine(targetProfile,"appearance.json"),program);
        File.WriteAllText(Path.Combine(profile,"carddav.json"),"{\"ProtectedPassword\":\"never-export\"}");

        // Corrupt settings are not treated as damaged derived thumbnails.
        // Unchecked settings can be ignored, but selected settings must fail
        // before any catalog or target profile is published.
        var malformed = Path.Combine(root, "bad-settings.zip");
        File.Copy(archive, malformed);
        using (var zip = ZipFile.Open(malformed, ZipArchiveMode.Update))
        {
            zip.GetEntry("settings/program/appearance.json")!.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("settings/program/appearance.json").Open());
            writer.Write("not-json");
        }
        try
        {
            restored.Restore(malformed, choices, rebuildDamagedPreviews: true, settings: both);
            throw new Exception("Invalid selected settings were published.");
        }
        catch (System.Text.Json.JsonException) { }
        if (restored.ReadSummary().Roots != 1 ||
            File.ReadAllText(Path.Combine(targetProfile, "appearance.json")) != program ||
            File.ReadAllText(Path.Combine(targetProfile, "carddav.json")) != localValue)
            throw new Exception("Invalid settings changed the destination.");
        restored.Restore(malformed, choices, settings: new(false, true));

        // A legacy independently registered nested root has its own rules,
        // images and face policy. Consolidate only ownership, not the data.
        var nested = Directory.CreateDirectory(Path.Combine(original, "AI")).FullName;
        var skipped = Path.Combine(nested,"Skip");
        var kept = Path.Combine(skipped,"Keep");
        var repository = new FolderRepository(database);
        repository.Add(nested);
        var parentId = repository.GetAll().Single(x => x.LocalPath == original).Id;
        var nestedId = repository.GetAll().Single(x => x.LocalPath == nested).Id;
        using (var db = database.OpenConnection())
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO excluded_folders VALUES($parent,$nested,'2026-01-01');
                INSERT INTO excluded_folders VALUES($child,$skip,'2026-01-01');
                INSERT INTO included_folders VALUES($child,$keep,'2026-01-01');
                INSERT INTO photo_folders(id,monitored_folder_id,local_path,canonical_path,display_name,indexed_utc)
                VALUES(123,$child,$keep,$keep,'Keep','2026-01-01');
                INSERT INTO images(id,folder_id,photo_folder_id,local_path,canonical_path,file_name,extension,file_size,
                    modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES(456,$child,123,$image,$image,'photo.jpg','.jpg',1,123,1,1,'','2026-01-01');
                INSERT INTO image_tags VALUES(456,'PreserveMe',123);
                INSERT INTO face_folder_rules VALUES($child,$nested,1);
                INSERT INTO face_analysis(image_id,model_key,pixel_fingerprint,completed_utc)
                VALUES(456,'test',X'010203','2026-01-01');
                """;
            cmd.Parameters.AddWithValue("$parent",parentId);
            cmd.Parameters.AddWithValue("$child",nestedId);
            cmd.Parameters.AddWithValue("$nested",nested);
            cmd.Parameters.AddWithValue("$skip",skipped);
            cmd.Parameters.AddWithValue("$keep",kept);
            cmd.Parameters.AddWithValue("$image",Path.Combine(kept,"photo.jpg"));
            cmd.ExecuteNonQuery();
        }
        void VerifyConsolidated(LocalDatabase catalog,string path)
        {
            var folders = new FolderRepository(catalog);
            var owner = folders.GetAll().Single(x => x.LocalPath == path);
            if(folders.GetAll().Count!=2 ||
                folders.GetExcludedPaths(owner.Id).Single()!=Path.Combine(path,"AI","Skip") ||
                folders.GetIncludedPaths(owner.Id).Single()!=Path.Combine(path,"AI","Skip","Keep"))
                throw new Exception("Nested monitoring rules were not consolidated correctly.");
            using var db = catalog.OpenConnection();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT (SELECT COUNT(*) FROM images WHERE id=456 AND folder_id=$owner AND photo_folder_id=123)
                    +(SELECT COUNT(*) FROM photo_folders WHERE id=123 AND monitored_folder_id=$owner)
                    +(SELECT COUNT(*) FROM image_tags WHERE image_id=456 AND keywords='PreserveMe')
                    +(SELECT COUNT(*) FROM face_analysis WHERE image_id=456)
                    +(SELECT COUNT(*) FROM face_folder_rules WHERE monitored_folder_id=$owner AND enabled=1);
                """;
            cmd.Parameters.AddWithValue("$owner",owner.Id);
            if(Convert.ToInt32(cmd.ExecuteScalar())!=5)
                throw new Exception("Consolidation lost photo IDs, tags, or face data.");
        }

        // Construct an Alpha.225-style archive with the three old roots.
        // The new backup path intentionally no longer writes this topology.
        var legacyCopy = Path.Combine(root,"legacy-nested.db");
        using (var source = database.OpenConnection())
        using (var destination = new Microsoft.Data.Sqlite.SqliteConnection("Data Source="+legacyCopy))
        {
            destination.Open();
            source.BackupDatabase(destination);
        }
        var legacyArchive = Path.Combine(root,"legacy-nested.zip");
        using (var zip = ZipFile.Open(legacyArchive,ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(legacyCopy,"pcasa.db");
            using var manifest = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            manifest.Write("{\"Format\":\"PCasa-local-backup\",\"Version\":1}");
        }
        var nestedArchive = Path.Combine(root, "nested.zip");
        service.Backup(nestedArchive);
        var nestedFolders = service.InspectBackup(nestedArchive);
        if(nestedFolders.Count!=2 || repository.GetAll().Count!=3)
            throw new Exception("Backup failed to flatten only its own snapshot.");
        var nestedChoices = nestedFolders.Select(f => new DatabaseMaintenance.FolderChoice(
            f.Id,f.LocalPath,f.CanonicalPath,f.LocalPath,true)).ToArray();
        restored.Restore(nestedArchive,nestedChoices);
        var restoredDb = new LocalDatabase(Path.Combine(target,"pcasa.db"));
        VerifyConsolidated(restoredDb,original);

        var legacyFolders = service.InspectBackup(legacyArchive);
        var legacyChoices = legacyFolders.Select(f => new DatabaseMaintenance.FolderChoice(
            f.Id,f.LocalPath,f.CanonicalPath,f.LocalPath,true)).ToArray();
        DatabaseMaintenance.ValidateRestoreChoices(legacyFolders,legacyChoices);
        restored.Restore(legacyArchive,legacyChoices);
        VerifyConsolidated(restoredDb,original);

        var movedRoot = Directory.CreateDirectory(Path.Combine(root,"remapped")).FullName;
        var movedChild = Path.Combine(movedRoot,"AI");
        var remappedHierarchy = legacyChoices.Select(c => c with {
            TargetPath = c.OriginalPath == original ? movedRoot :
                c.OriginalPath == nested ? movedChild : c.TargetPath }).ToArray();
        restored.Reset(); // isolate archive-only path remapping from selective merge
        restored.Restore(legacyArchive,remappedHierarchy);
        VerifyConsolidated(restoredDb,movedRoot);
        var conflict = remappedHierarchy.Select(c => c.OriginalPath == excluded
            ? c with { TargetPath = movedChild } : c).ToArray();
        var phases = new List<string>();
        try
        {
            restored.Restore(legacyArchive,conflict,new RestoreProgress(value => phases.Add(value.Phase)));
            throw new Exception("New collision was accepted.");
        }
        catch(InvalidDataException) {}
        if(phases.Contains("Datenbank und Vorschaudaten entpacken") || restored.ReadSummary().Roots!=2)
            throw new Exception("Invalid restore extracted previews or modified the destination.");

        var manager = new FolderManagerSelectionService(database);
        if(!manager.ConsolidateExistingRoots() || manager.ConsolidateExistingRoots())
            throw new Exception("Existing root consolidation was not idempotent.");
        VerifyConsolidated(database,original);

        // A new broader selection must also absorb an already registered
        // child, not start a second independent inventory.
        var broad = Directory.CreateDirectory(Path.Combine(root,"broad")).FullName;
        var narrow = Path.Combine(broad,"narrow");
        repository.Add(narrow);
        var broaderChoices = repository.GetAll().Select(f => new FolderManagerRootChoice(
            f.LocalPath,repository.GetExcludedPaths(f.Id),f.ServerSyncEnabled,
            repository.GetIncludedPaths(f.Id))).Append(new FolderManagerRootChoice(
                broad,new[]{narrow},false)).ToArray();
        if(!manager.Apply(new FolderManagerSelection(broaderChoices,true)) ||
            repository.GetAll().Any(f => f.LocalPath==narrow) ||
            !repository.GetAll().Any(f=>f.LocalPath==broad))
            throw new Exception("Adding a parent retained a redundant child root.");

        SelectiveRestorePreservesDestination(root,work);
        RawLinkRestore(root,work);
        
        var oldBytes = File.ReadAllBytes(archive);
        await using var scheduler = new PCasaScheduler();
        scheduler.EnableDurablePackages(database);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string key = "database:backup:regression";
        var completion = await scheduler.AdmitDatabaseBackupAsync(key, archive, token =>
        {
            service.Backup(archive, new InlineProgress(progress =>
            {
                scheduler.ReportProgress(key, progress.Phase, progress.ProcessedFiles,
                    progress.TotalFiles, archive);
                if (progress.Phase != "Sicherungsarchiv prüfen") return;
                entered.TrySetResult();
                if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("Backup cancellation was not delivered.");
                token.ThrowIfCancellationRequested();
            }), token, both);
            return Task.CompletedTask;
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var job = scheduler.Snapshot().Single(s => s.Key == key);
            if (job.State != SchedulerJobState.Running ||
                job.WorkKind != SchedulerWorkKind.DatabaseBackup || !job.SessionWrite ||
                !Directory.EnumerateFiles(root, "both.zip.part-*").Any())
                throw new Exception("Backup not owned by the active scheduler identity.");
        }
        finally
        {
            if (!await scheduler.CancelActiveTaskAsync(key).WaitAsync(TimeSpan.FromSeconds(30)))
                throw new Exception("Could not cancel the active backup.");
        }
        try
        {
            await completion;
            throw new Exception("Canceled backup was marked successful.");
        }
        catch (OperationCanceledException) { }
        if (!File.ReadAllBytes(archive).SequenceEqual(oldBytes) ||
            Directory.EnumerateFiles(root, "*.part-*").Any() ||
            Directory.EnumerateFileSystemEntries(work).Any())
            throw new Exception("Cancel left temporary artifacts or damaged an earlier backup.");
        Console.WriteLine("PASS: optional settings round trips, no CardDAV, verified backup cancellation and cleanup.");
    }
}




