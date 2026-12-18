using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

internal static class LargestThumbnailMigrationTests
{
    public static void Run(string directory)
    {
        var root=Directory.CreateDirectory(Path.Combine(directory,"largest-thumb-migration")).FullName;
        var photos=Directory.CreateDirectory(Path.Combine(root,"photos")).FullName;
        var pack=Directory.CreateDirectory(Path.Combine(root,"browse-cache")).FullName;
        var first=Path.Combine(photos,"first.jpg");
        var second=Path.Combine(photos,"second.jpg");
        File.WriteAllText(first,"first");
        File.WriteAllText(second,"second");
        var db=new LocalDatabase(Path.Combine(root,"catalog.db"));
        db.Initialize();
        var folders=new FolderRepository(db);
        folders.Add(photos);
        var catalog=new ImageCatalogRepository(db);
        var profiles=new BrowseThumbnailProfileRepository(db);
        var media=new TestImportMedia(root) { Keywords="MigrationTest" };
        var scanner=new FolderScanner(catalog,media,folders,profiles,()=>new TestExifReader());
        scanner.Scan(folders.GetAll().Single());
        var a=catalog.GetImageId(first)!.Value;
        var b=catalog.GetImageId(second)!.Value;
        var cache=new BrowseCacheRepository(db);
        if (cache.GetIndex(384).Count!=2)
            throw new Exception("Largest-thumbnail fixture did not import both previews.");
        foreach (var name in new[]{"test.pack","small-second96.pack","small-second192.pack"})
            File.WriteAllBytes(Path.Combine(pack,name),new byte[]{1});

        void Sql(string sql)
        {
            using var connection=db.OpenConnection();
            using var command=connection.CreateCommand();
            command.CommandText=sql;
            command.ExecuteNonQuery();
        }
        long Scalar(string sql)
        {
            using var connection=db.OpenConnection();
            using var command=connection.CreateCommand();
            command.CommandText=sql;
            return Convert.ToInt64(command.ExecuteScalar());
        }

        // Alpha.196 already removed obsolete rows for completed images.
        // A missing active preview may still have usable fallback rows.
        // Alpha.197 must not run a permanent migration or delete these.
        Sql($"""
            DELETE FROM catalog_migrations WHERE migration_key LIKE 'catalog-schema-ready-v%:%';
            INSERT INTO thumbnail_entries(image_id,tier,pack_file,byte_offset,byte_length,pixel_width,pixel_height,source_modified_utc_ticks)
                SELECT image_id,96,'small-second96.pack',
                       0,1,32,24,source_modified_utc_ticks FROM thumbnail_entries WHERE tier=384 AND image_id={b};
            INSERT INTO thumbnail_entries(image_id,tier,pack_file,byte_offset,byte_length,pixel_width,pixel_height,source_modified_utc_ticks)
                SELECT image_id,192,'small-second192.pack',
                       0,1,32,24,source_modified_utc_ticks FROM thumbnail_entries WHERE tier=384 AND image_id={b};
            DELETE FROM thumbnail_entries WHERE image_id={b} AND tier=384;
            """);
        var before = Scalar("SELECT request_generation FROM cache_maintenance WHERE id=1;");
        db.Initialize();
        if (!profiles.Get().Tiers.SequenceEqual(new[]{384}) ||
            Scalar("SELECT COUNT(*) FROM gallery_projection_tiers;")!=1 ||
            Scalar($"SELECT COUNT(*) FROM thumbnail_entries WHERE image_id={b} AND tier<>384;")!=2 ||
            Scalar("SELECT COUNT(*) FROM preview_cache_migrations WHERE name='largest-browse-tier-v1';")!=0 ||
            Scalar("SELECT request_generation FROM cache_maintenance WHERE id=1;")!=before)
            throw new Exception("Retired Alpha.196 migration ran again.");
        var missing=cache.GetGalleryIndex(384).Single(entry=>entry.ImageId==b);
        if (cache.GetInactiveFallbacks(missing).Count!=2)
            throw new Exception("Incomplete largest preview lost its fallback.");
        if (catalog.GetImageId(first)!=a || catalog.GetImageId(second)!=b ||
            Scalar($"SELECT COUNT(*) FROM image_tags WHERE image_id IN ({a},{b}) AND keywords='MigrationTest';")!=2 ||
            File.ReadAllText(first)!="first" || File.ReadAllText(second)!="second" || media.Decodes!=2)
            throw new Exception("Initialization changed the source or catalog identity.");
        var cleanup=new CatalogRemovalService(db,root);

        File.WriteAllBytes(Path.Combine(pack,"replacement.pack"),new byte[]{2});
        using (var write=cache.CreateWriteSession())
        {
            write.Save(b,missing.ModifiedUtcTicks,new PackedThumbnailLocation(384,"replacement.pack",0,1,32,24));
            write.MarkComplete(b,missing.ModifiedUtcTicks,profiles.Get());
            write.Commit();
        }
        if (cache.GetIndex(384).Count!=2 || Scalar("SELECT COUNT(*) FROM thumbnail_entries WHERE tier<>384;")!=0)
            throw new Exception("Successful fallback replacement did not retire old tiers.");
        cleanup.RunPendingMaintenance();
        if (Directory.EnumerateFiles(pack,"small-*.pack").Any())
            throw new Exception("Retired cache bytes were not reclaimed.");
        var generation=Scalar("SELECT request_generation FROM cache_maintenance WHERE id=1;");
        db.Initialize();
        if (Scalar("SELECT request_generation FROM cache_maintenance WHERE id=1;")!=generation ||
            cache.GetIndex(384).Count!=2)
            throw new Exception("Initialization unexpectedly requested cache cleanup.");
    }
}
