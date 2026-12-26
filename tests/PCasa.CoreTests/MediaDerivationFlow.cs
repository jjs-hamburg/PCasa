using System.Security.Cryptography;
using PCasa.App.Data;
using PCasa.App.Services;

internal static class MediaDerivationFlow
{
    internal static void Run(string directory)
    {
        var workspace=Path.Combine(directory,"derivation-flow");
        var pictures=Path.Combine(workspace,"pictures");
        Directory.CreateDirectory(pictures);
        var db=new LocalDatabase(Path.Combine(workspace,"catalog.db"));
        db.Initialize();
        db.Initialize();
        var roots=new FolderRepository(db);
        roots.Add(pictures);
        var root=roots.GetAll().Single();
        var catalog=new ImageCatalogRepository(db);
        var scanner=new FolderScanner(catalog,new TestImportMedia(workspace),roots,
            new BrowseThumbnailProfileRepository(db),()=>new TestExifReader());
        var relations=new MediaDerivationRepository(db);
        string FileAt(string name,byte n)
        {
            var path=Path.Combine(pictures,name);
            File.WriteAllBytes(path,new byte[]{n,2,3});
            return path;
        }
        long Import(string path)
        {
            scanner.ScanFile(root,path);
            return catalog.GetImageId(path) ?? throw new Exception("Derivation import failed: "+path);
        }
        static string Hash(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        static void Require(bool condition,string message)
        {
            if(!condition)throw new Exception("Media derivation: "+message);
        }
        var a=FileAt("a.arw",1);
        var b=FileAt("b.arw",2);
        var jpeg=FileAt("developed.jpg",3);
        var panorama=FileAt("panorama.jpg",4);
        var aid=Import(a);var bid=Import(b);var jid=Import(jpeg);var pid=Import(panorama);
        PortableExif(jid,jpeg,"urn:pcasa:asset:10000000000000000000000000000001","urn:pcasa:raw:sha256:"+Hash(a));
        string[] panoramaXmp=["urn:pcasa:asset:10000000000000000000000000000002","urn:pcasa:panorama",
            "urn:pcasa:panorama:sha256:"+Hash(a),"urn:pcasa:panorama:sha256:"+Hash(b)];
        PortableExif(pid,panorama,panoramaXmp);
        PortableExif(pid,panorama,panoramaXmp);
        Require(relations.Related(aid).Count==2 && relations.Related(pid).Count==2,"typed, idempotent bidirectional links");
        var browse=new BrowseCacheRepository(db);
        foreach(var index in new[]{browse.GetGalleryProjection(384),browse.GetGalleryIndex(384)})
        {
            var entries=index.ToDictionary(x=>x.ImageId);
            Require(entries[aid].IsRawDeveloped && entries[aid].IsPanoramaSource &&
                !entries[bid].IsRawDeveloped && entries[bid].IsPanoramaSource &&
                entries[pid].IsPanoramaResult && !entries[jid].IsPanoramaResult,"independent flags in both projections");
        }
        // A live count reads only the changed folder, using the same rows,
        // flags and date parsing as the complete gallery projection.
        var photoFolderId=catalog.GetImagePhotoFolderId(aid)!.Value;
        var subfolder=Path.Combine(pictures,"other");
        Directory.CreateDirectory(subfolder);
        var other=Path.Combine(subfolder,"other.jpg");
        File.WriteAllBytes(other,new byte[]{9,2,3});
        var otherId=Import(other);
        var otherFolderId=catalog.GetImagePhotoFolderId(otherId)!.Value;
        var scoped=browse.GetGalleryProjectionForFolders(192,[photoFolderId]);
        Require(scoped.Select(x=>x.ImageId).ToHashSet().SetEquals([aid,bid,jid,pid]) &&
            scoped.Single(x=>x.ImageId==aid).IsRawDeveloped &&
            scoped.Single(x=>x.ImageId==pid).IsPanoramaResult,
            "changed-folder projection agrees with full projection and excludes other folder");
        Require(browse.GetGalleryProjectionForFolders(192,[otherFolderId]).Single().ImageId==otherId &&
            browse.GetGalleryProjectionForFolders(192,[]).Count==0,
            "folder projection handles one or zero folders");
        bool removalPublished=false;
        void ObserveRemoval(long changed)
        {
            if(changed==otherFolderId)
                removalPublished=catalog.GetImageId(other) is null;
        }
        CatalogChanges.PhotoFolderChanged+=ObserveRemoval;
        try
        {
            File.Delete(other);
            Require(new CatalogRemovalService(db).DetachImage(otherId,other),"remove changed folder's final image");
            Require(removalPublished && browse.GetGalleryProjectionForFolders(192,[otherFolderId]).Count==0,
                "after-commit removal notification and empty folder projection");
        }
        finally{CatalogChanges.PhotoFolderChanged-=ObserveRemoval;}
        var moved=Path.Combine(pictures,"renamed.jpg");
        File.Move(jpeg,moved);
        var mid=Import(moved);
        Require(relations.Related(mid).Any(x=>x.ImageId==aid && x.IsSource),"confirmed add-first move");
        new CatalogRemovalService(db).RemovePath(root.Id,jpeg,deferCleanup:true);
        var copy=Path.Combine(pictures,"copy.jpg");
        File.Copy(moved,copy);
        var cid=Import(copy);
        Require(relations.Related(cid).Count==0,"identical copy must not steal relationship");
        File.Delete(copy);
        new CatalogRemovalService(db).DetachImage(cid,copy);
        var movedAgain=Path.Combine(pictures,"moved-again.jpg");
        File.Move(moved,movedAgain);
        new CatalogRemovalService(db).RemovePath(root.Id,moved,deferCleanup:true);
        var mid2=Import(movedAgain);
        Require(relations.Related(mid2).Any(x=>x.ImageId==aid),"delete-first move");
        File.Delete(movedAgain);
        Require(new CatalogRemovalService(db).DetachImage(mid2,movedAgain),"explicit removal");
        Require(relations.Related(aid).Count==1 &&
            !browse.GetGalleryProjection(384).Single(x=>x.ImageId==aid).IsRawDeveloped,"delete link resets live status");
        var outside=Path.Combine(workspace,"outside.jpg");
        File.WriteAllBytes(outside,new byte[]{5,2,3});
        Require(relations.Related(bid).Count==1,"unmonitored output has no navigation target");
        var later=Path.Combine(pictures,"later.jpg");
        File.Move(outside,later);
        var lid=Import(later);
        PortableExif(lid,later,"urn:pcasa:asset:10000000000000000000000000000003","urn:pcasa:raw:sha256:"+Hash(b));
        Require(relations.Related(lid).Any(x=>x.ImageId==bid),"later import binds unique verified output");
        // Multiple panorama exports without a proven source grouping are
        // panorama results, not evidence that any selected input was used.
        var unknownSource=Import(FileAt("unassigned.arw",10));
        var firstPanorama=FileAt("group-one.jpg",11);
        var secondPanorama=FileAt("group-two.jpg",12);
        var firstId=Import(firstPanorama);
        var secondId=Import(secondPanorama);
        PortableExif(firstId,firstPanorama,"urn:pcasa:asset:10000000000000000000000000000004","urn:pcasa:panorama");
        PortableExif(secondId,secondPanorama,"urn:pcasa:asset:10000000000000000000000000000005","urn:pcasa:panorama");
        PortableExif(firstId,firstPanorama,"urn:pcasa:asset:10000000000000000000000000000004","urn:pcasa:panorama");
        Require(relations.Related(firstId).Count==0 && relations.Related(secondId).Count==0 &&
            relations.Related(unknownSource).Count==0,"no invented panorama source relations");
        foreach(var index in new[]{browse.GetGalleryProjection(384),browse.GetGalleryIndex(384)})
        {
            var entries=index.ToDictionary(x=>x.ImageId);
            Require(entries[firstId].IsPanoramaResult && entries[secondId].IsPanoramaResult &&
                !entries[unknownSource].IsPanoramaSource,"independent flags for unassigned panoramas");
        }
        // A fresh catalog may receive the output before either original.
        // SaveExif is the same transaction used by normal import/inventory.
        void PortableExif(long id,string path,params string[] values)
        {
            string canonical;
            using(var con=db.OpenConnection())
            using(var cmd=con.CreateCommand())
            {
                cmd.CommandText="SELECT canonical_path FROM images WHERE id=$id;";
                cmd.Parameters.AddWithValue("$id",id);
                canonical=(string)cmd.ExecuteScalar()!;
            }
            var info=new FileInfo(path);
            var json=System.Text.Json.JsonSerializer.Serialize(new Dictionary<string,string[]>
                {["XMP-dc:Relation"]=values});
            using var scan=catalog.CreateScanSession();
            scan.SaveExif(canonical,info.LastWriteTimeUtc.Ticks,info.Length,new ImageExifData(json,null,null,null,null,null,null));
        }
        var portableOutput=FileAt("portable-output.jpg",30);
        var portableOutputId=Import(portableOutput);
        var uuid="0123456789abcdef0123456789abcdef";
        var outUuid="fedcba9876543210fedcba9876543210";
        var hash=Hash(b);
        PortableExif(portableOutputId,portableOutput,"https://example.test/other",
            "urn:pcasa:asset:"+outUuid,"urn:pcasa:raw:uuid:"+uuid,
            "urn:pcasa:panorama:sha256:"+hash,"urn:pcasa:panorama");
        Require(relations.Related(portableOutputId).Count==1 &&
            relations.Related(portableOutputId).Single().ImageId==bid,"hash link before UUID source");
        var portableSource=FileAt("portable-original.jpg",31);
        var portableSourceId=Import(portableSource);
        PortableExif(portableSourceId,portableSource,"urn:pcasa:asset:"+uuid);
        Require(relations.Related(portableOutputId).Any(x=>x.ImageId==portableSourceId),"late UUID source resolves");
        var secondSource=FileAt("portable-second-original.png",34);
        var secondSourceId=Import(secondSource);
        var secondOutput=FileAt("portable-second-output.jpg",35);
        var secondOutputId=Import(secondOutput);
        PortableExif(secondOutputId,secondOutput,"urn:pcasa:asset:10000000000000000000000000000006",
            "urn:pcasa:raw:sha256:"+Hash(secondSource));
        Require(relations.Related(secondOutputId).Any(x=>x.ImageId==secondSourceId&&x.IsSource),
            "second independent non-RAW original is linked");
        // Request an intentionally unbuilt tier. The status projection must
        // still return both JPEG and PNG originals without a packed thumbnail.
        var linked=browse.GetPresentationEntries(999,[portableSourceId,secondSourceId,secondOutputId],orderByPath:false)
            .ToDictionary(x=>x.ImageId);
        Require(linked.Count==3&&linked[portableSourceId].IsRawDeveloped&&linked[secondSourceId].IsRawDeveloped&&
            !linked[portableSourceId].IsRaw&&!linked[secondSourceId].IsRaw&&!linked[secondOutputId].IsRawDeveloped&&
            linked.Values.All(x=>x.ByteLength==0),"format-independent links survive missing packed thumbnails");

        var duplicate=FileAt("portable-copy.jpg",32);
        var duplicateId=Import(duplicate);
        PortableExif(duplicateId,duplicate,"urn:pcasa:asset:"+uuid);
        Require(relations.Related(duplicateId).Count==0 && relations.Related(portableSourceId).Count==1,
            "copied UUID cannot steal a live endpoint");
        PortableExif(portableOutputId,portableOutput,"urn:pcasa:asset:"+outUuid,
            "urn:pcasa:raw:uuid:"+uuid,"urn:pcasa:panorama:sha256:"+hash);
        Require(relations.Related(portableOutputId).Count==2,"idempotent portable import");
        // A portable reference remains detached when an endpoint is deleted.
        File.Delete(portableOutput);
        Require(new CatalogRemovalService(db).DetachImage(portableOutputId,portableOutput),
            "portable output removed");
        Require(relations.Related(portableSourceId).Count==0 &&
            !browse.GetGalleryProjection(384).Single(x=>x.ImageId==portableSourceId).IsRawDeveloped,
            "detached portable reference is inactive");
        portableOutput=FileAt("portable-output-restored.jpg",33);
        portableOutputId=Import(portableOutput);
        PortableExif(portableOutputId,portableOutput,"urn:pcasa:asset:"+outUuid,
            "urn:pcasa:raw:uuid:"+uuid,"urn:pcasa:panorama:sha256:"+hash);
        Require(relations.Related(portableSourceId).Count==1 &&
            browse.GetGalleryProjection(384).Single(x=>x.ImageId==portableSourceId).IsRawDeveloped,
            "same UUID restores connection despite changed bytes");
        var legacySource=Import(FileAt("legacy-source.arw",40));
        var legacyOutput=Import(FileAt("legacy-output.jpg",41));
        var journal=new DurablePackageJournal(db);
        journal.Put("schema37-preserved","tag-edit-v2","{}",SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan);
        foreach(var version in new[]{36,37})
        {
            using(var con=db.OpenConnection())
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
                    INSERT INTO derivation_assets(image_id,identity_key,raw_developed,panorama_used)
                    VALUES($source,'source:legacy',1,1);
                    INSERT INTO derivation_assets(image_id,identity_key,panorama_result,publication_key)
                    VALUES($output,'output:legacy',1,'legacy');
                    INSERT INTO media_derivations
                    SELECT a.id,b.id,1 FROM derivation_assets a,derivation_assets b WHERE a.image_id=$source AND b.image_id=$output;
                    INSERT INTO media_derivations
                    SELECT a.id,b.id,2 FROM derivation_assets a,derivation_assets b WHERE a.image_id=$portable AND b.image_id=$output;
                    """;
                cmd.Parameters.AddWithValue("$source",legacySource);
                cmd.Parameters.AddWithValue("$output",legacyOutput);
                cmd.Parameters.AddWithValue("$portable",portableSourceId);
                cmd.ExecuteNonQuery();
                cmd.Parameters.Clear();
                cmd.CommandText="PRAGMA schema_version;";
                var cookie=Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key);";
                cmd.Parameters.AddWithValue("$key",$"catalog-schema-ready-v{version}:{cookie}");
                cmd.ExecuteNonQuery();
            }
            db.Initialize();db.Initialize();
            var index=browse.GetGalleryProjection(384);
            Require(relations.Related(portableSourceId).Count==1 &&
                index.Single(x=>x.ImageId==portableSourceId).IsRawDeveloped &&
                !index.Single(x=>x.ImageId==portableSourceId).IsPanoramaSource &&
                journal.Pending().Any(x=>x.Key=="schema37-preserved"),
                "schema repair preserves portable endpoints and jobs");
            Require(relations.Related(legacySource).Count==0 && relations.Related(legacyOutput).Count==0 &&
                !index.Single(x=>x.ImageId==legacySource).IsRawDeveloped &&
                !index.Single(x=>x.ImageId==legacyOutput).IsPanoramaResult,
                "old catalog-only links and historic status removed, images retained");
            using var con2=db.OpenConnection();using var cmd2=con2.CreateCommand();
            cmd2.CommandText="SELECT COUNT(*) FROM pragma_table_info('derivation_assets') WHERE name IN ('raw_developed','panorama_used','publication_key');";
            Require(Convert.ToInt32(cmd2.ExecuteScalar())==0,"obsolete columns removed");
            cmd2.CommandText="INSERT INTO derivation_assets(identity_key) VALUES('manual:invalid');";
            bool rejected=false;
            try{cmd2.ExecuteNonQuery();}catch(Microsoft.Data.Sqlite.SqliteException){rejected=true;}
            Require(rejected,"legacy identity cannot be reintroduced");
        }
        Console.WriteLine("Media derivation regression checks passed.");
    }
}
