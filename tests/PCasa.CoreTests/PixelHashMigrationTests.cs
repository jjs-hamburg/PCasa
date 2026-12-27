using System.Security.Cryptography;
using PCasa.App.Data;
using PCasa.App.Services;

internal static class PixelHashMigrationTests
{
    public static void Run(string parent)
    {
        var root=Directory.CreateDirectory(Path.Combine(parent,"pixel-hash-migration")).FullName;
        var photos=Directory.CreateDirectory(Path.Combine(root,"photos")).FullName;
        var path=Path.Combine(photos,"existing.jpg");
        File.WriteAllText(path,"original-photo");
        var db=new LocalDatabase(Path.Combine(root,"catalog.db"));
        db.Initialize();
        var folders=new FolderRepository(db);folders.Add(photos);
        var owner=folders.GetAll().Single();
        var catalog=new ImageCatalogRepository(db);
        var pixels=SHA256.HashData(new byte[]{1,2,3});
        FolderScanner Scanner(LocalDatabase database)=>new(
            new ImageCatalogRepository(database),new TestImportMedia(root){Keywords="MigrationTest"},
            new FolderRepository(database),new BrowseThumbnailProfileRepository(database),
            ()=>new TestExifReader(),(_,_)=>pixels);
        if(Scanner(db).Scan(owner).Failed!=0)throw new Exception("Could not import pixel-hash fixture.");
        var id=catalog.GetImageId(path)??throw new Exception("Missing fixture image.");
        new FavoriteRepository(db).Set(new[]{id},true);
        var faces=new FaceCatalogRepository(db);
        faces.SetFolderEnabled(owner.Id,photos,true);
        var observation=new FaceCatalogRepository.Observation(0.1,0.1,0.5,0.5,0.9,
            Enumerable.Repeat(1f/16,256).ToArray());
        if(!faces.TryComplete(faces.TryBegin(id)!,"migration",SHA256.HashData(File.ReadAllBytes(path)),new[]{observation}))
            throw new Exception("Could not seed face observation.");
        const string pendingKey="pixel-hash-upgrade:pending";
        new DurablePackageJournal(db).Put(pendingKey,"tag-edit-v2","{}",
            SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);

        long Scalar(string sql)
        {
            using var connection=db.OpenConnection();using var command=connection.CreateCommand();
            command.CommandText=sql;return Convert.ToInt64(command.ExecuteScalar());
        }
        var originalFaces=Scalar("SELECT COUNT(*) FROM face_observations;");
        if(originalFaces==0)throw new Exception("Face preservation fixture is empty.");
        // Alpha.252 and upgraded Alpha.253/.254 catalogs could have a
        // matching v37 marker but no pixel_hashes table. Also test a
        // falsely stamped current v38 catalog with this object missing.
        foreach(var generation in new[]{37,38})
        {
            using(var connection=db.OpenConnection())
            using(var command=connection.CreateCommand())
            {
                command.CommandText="DROP TABLE pixel_hashes;";command.ExecuteNonQuery();
                command.CommandText="PRAGMA schema_version;";
                var cookie=Convert.ToInt64(command.ExecuteScalar());
                command.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key);";
                command.Parameters.AddWithValue("$key",$"catalog-schema-ready-v{generation}:{cookie}");
                command.ExecuteNonQuery();
            }
            db=new LocalDatabase(db.DatabasePath);
            db.Initialize();
            db.Initialize();
            if(new ImageCatalogRepository(db).GetImageId(path)!=id ||
                !new FavoriteRepository(db).ReadIds().Contains(id) ||
                Scalar($"SELECT COUNT(*) FROM image_tags WHERE image_id={id} AND keywords LIKE '%MigrationTest%';")!=1 ||
                Scalar("SELECT COUNT(*) FROM face_observations;")!=originalFaces ||
                !new DurablePackageJournal(db).Pending().Any(row=>row.Key==pendingKey))
                throw new Exception($"Pixel-hash upgrade v{generation} lost existing catalog information.");
            // Execute the real importer/indexing path after migration; a
            // fresh catalog alone would not have exposed the missing table.
            var changed=Path.Combine(photos,$"new-{generation}.jpg");
            File.WriteAllText(changed,$"new content {generation}");
            if(Scanner(db).ScanFile(owner,changed).Failed!=0)
                throw new Exception("Indexing with pixel fingerprints failed after migration.");
            using var verify=db.OpenConnection();using var cmd=verify.CreateCommand();
            cmd.CommandText="SELECT pixel_sha256 FROM pixel_hashes WHERE source_sha256=$source;";
            cmd.Parameters.AddWithValue("$source",SHA256.HashData(File.ReadAllBytes(changed)));
            if(cmd.ExecuteScalar() is not byte[] saved||!saved.SequenceEqual(pixels))
                throw new Exception("The actual scanner did not persist the new pixel fingerprint.");
        }
        Console.WriteLine("Pixel hash migration, matching old/current ready markers and real indexing passed.");
    }
}
