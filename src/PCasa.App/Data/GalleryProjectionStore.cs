using Microsoft.Data.Sqlite;
using PCasa.App.Models;

namespace PCasa.App.Data;

/// <summary>
/// Derived catalog only. Source tables remain authoritative. SQLite triggers
/// keep every affected image in the same transaction as its source mutation.
/// No native file, thumbnail bytes, or scheduler work is involved.
/// </summary>
internal static class GalleryProjectionStore
{
    private const string ReadColumns = """
        SELECT gp.image_id,gp.photo_folder_id,pixel_width,pixel_height,file_name,
               has_gps | (has_tags << 1) | (is_raw << 2) | (has_import_error << 3) | COALESCE(d.flags,0),
               file_size,modified_ticks,created_ticks,
               CASE WHEN capture_ticks IS NULL THEN capture_date END,
               original_width,original_height,capture_ticks,packed_revision
        """;

    // Keep the full scan on the tier/image primary key. A folder join
    // here can drive the scan through the folder index and sort the entire
    // catalog. Folder roles are read once in the same snapshot instead.
    internal const string ReadSql = ReadColumns + """

        FROM gallery_projection gp LEFT JOIN image_derivation_status d ON d.image_id=gp.image_id
        WHERE gp.tier=$tier ORDER BY gp.image_id;
        """;

    internal const string ReadFoldersSql = ReadColumns + """

        FROM gallery_projection gp INDEXED BY idx_gallery_projection_folder
        LEFT JOIN image_derivation_status d ON d.image_id=gp.image_id
        WHERE gp.tier=$tier AND gp.photo_folder_id IN (SELECT value FROM json_each($folders));
        """;

    private const string CreateSourceViewSql = """
            CREATE VIEW gallery_projection_source AS
            SELECT p.tier AS tier, i.id AS image_id, i.photo_folder_id AS photo_folder_id,
                COALESCE(te.pixel_width,i.width) AS pixel_width,
                COALESCE(te.pixel_height,i.height) AS pixel_height,
                i.file_name AS file_name,
                CASE WHEN x.gps_latitude IS NOT NULL AND x.gps_longitude IS NOT NULL THEN 1 ELSE 0 END AS has_gps,
                CASE WHEN t.keywords IS NOT NULL AND LENGTH(TRIM(t.keywords)) > 0 THEN 1 ELSE 0 END AS has_tags,
                CASE WHEN LOWER(i.extension) IN ('.arw','.nef','.nrw','.cr2','.cr3','.dng',
                     '.raf','.rw2','.orf','.pef','.srw','.crw') THEN 1 ELSE 0 END AS is_raw,
                i.file_size AS file_size, i.modified_utc_ticks AS modified_ticks,
                i.created_utc_ticks AS created_ticks,
                COALESCE(NULLIF(TRIM(x.date_time_original),''), CASE WHEN json_valid(x.exif_json) THEN
                    COALESCE(json_extract(x.exif_json,'$."ExifIFD:DateTimeOriginal"'),
                             json_extract(x.exif_json,'$."EXIF:DateTimeOriginal"'),
                             json_extract(x.exif_json,'$.DateTimeOriginal')) END) AS capture_date,
                i.width AS original_width, i.height AS original_height,
                CASE WHEN i.import_error IS NOT NULL THEN 1 ELSE 0 END AS has_import_error,
                CASE WHEN te.image_id IS NULL THEN 0
                    WHEN te.cache_revision=0 THEN -te.rowid ELSE te.cache_revision END AS packed_revision
            FROM gallery_projection_tiers p
            CROSS JOIN images i
            CROSS JOIN photo_folders pf ON pf.id=i.photo_folder_id
            LEFT JOIN thumbnail_entries te ON te.image_id=i.id
                AND te.tier=p.tier AND te.source_modified_utc_ticks=i.modified_utc_ticks
            LEFT JOIN image_exif x ON x.image_id=i.id
                AND x.source_modified_utc_ticks=i.modified_utc_ticks
                AND x.source_file_size=i.file_size
            LEFT JOIN image_tags t ON t.image_id=i.id
            WHERE i.photo_folder_id IS NOT NULL;
        """;

    internal static void Initialize(SqliteConnection connection)
    {
        using var check = connection.CreateCommand();
        check.CommandText = """
            SELECT EXISTS(SELECT 1 FROM catalog_migrations
                WHERE migration_key='gallery-projection-v3')
            AND EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='gallery_projection')
            AND EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='gallery_projection_tiers')
            AND EXISTS(SELECT 1 FROM sqlite_master WHERE type='view' AND name='gallery_projection_source');
            """;
        if (Convert.ToInt32(check.ExecuteScalar()) != 0)
        {
            // Existing compact rows and pack receipts stay intact. Change only
            // the view and tag flags; no thumbnail or filesystem rebuild.
            check.CommandText = "SELECT EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key='gallery-tag-identity-v1');";
            if (Convert.ToInt32(check.ExecuteScalar()) != 0) return;
            using var upgrade = connection.BeginTransaction();
            using var patch = connection.CreateCommand();
            patch.Transaction = upgrade;
            patch.CommandText = "DROP VIEW gallery_projection_source;" + CreateSourceViewSql;
            patch.ExecuteNonQuery();
            patch.CommandText = """
                UPDATE gallery_projection SET has_tags=CASE WHEN EXISTS(
                    SELECT 1 FROM image_tags t WHERE t.image_id=gallery_projection.image_id
                      AND LENGTH(TRIM(t.keywords))>0) THEN 1 ELSE 0 END
                WHERE has_tags <> CASE WHEN EXISTS(
                    SELECT 1 FROM image_tags t WHERE t.image_id=gallery_projection.image_id
                      AND LENGTH(TRIM(t.keywords))>0) THEN 1 ELSE 0 END;
                INSERT INTO catalog_migrations(migration_key) VALUES('gallery-tag-identity-v1');
                """;
            patch.ExecuteNonQuery();
            upgrade.Commit();
            return;
        }

        using var tx = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        // v1 was an intermediate candidate; if present, discard only its
        // derived tables and triggers. Source data and thumbnail packs stay.
        cmd.CommandText = """
            DROP TRIGGER IF EXISTS gp_images_insert;
            DROP TRIGGER IF EXISTS gp_images_update;
            DROP TRIGGER IF EXISTS gp_images_delete;
            DROP TRIGGER IF EXISTS gp_image_exif_insert;
            DROP TRIGGER IF EXISTS gp_image_exif_update;
            DROP TRIGGER IF EXISTS gp_image_exif_delete;
            DROP TRIGGER IF EXISTS gp_image_tags_insert;
            DROP TRIGGER IF EXISTS gp_image_tags_update;
            DROP TRIGGER IF EXISTS gp_image_tags_delete;
            DROP TRIGGER IF EXISTS gp_thumbnail_insert;
            DROP TRIGGER IF EXISTS gp_thumbnail_update;
            DROP TRIGGER IF EXISTS gp_thumbnail_delete;
            DROP TRIGGER IF EXISTS gp_thumbnail_revision_insert;
            DROP TRIGGER IF EXISTS gp_thumbnail_revision_update;
            DROP TRIGGER IF EXISTS gp_folder_insert;
            DROP TRIGGER IF EXISTS gp_folder_update;
            DROP TRIGGER IF EXISTS gp_folder_delete;
            DROP VIEW IF EXISTS gallery_projection_source;
            DROP TABLE IF EXISTS gallery_projection;
            DROP TABLE IF EXISTS gallery_projection_tiers;
            CREATE TABLE gallery_projection_tiers(tier INTEGER PRIMARY KEY);
            CREATE TABLE gallery_projection(
                tier INTEGER NOT NULL,
                image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                photo_folder_id INTEGER NOT NULL,
                pixel_width INTEGER NOT NULL,
                pixel_height INTEGER NOT NULL,
                file_name TEXT NOT NULL,
                has_gps INTEGER NOT NULL,
                has_tags INTEGER NOT NULL,
                is_raw INTEGER NOT NULL,
                file_size INTEGER NOT NULL,
                modified_ticks INTEGER NOT NULL,
                created_ticks INTEGER,
                capture_date TEXT,
                original_width INTEGER NOT NULL,
                original_height INTEGER NOT NULL,
                has_import_error INTEGER NOT NULL,
                packed_revision INTEGER NOT NULL,
                -- Persist exact canonical wall-clock dates; unusual formats
                -- keep the established .NET parser as a compatibility fallback.
                capture_ticks INTEGER GENERATED ALWAYS AS (
                    CASE WHEN length(capture_date)=19
                    AND capture_date GLOB '[0-9][0-9][0-9][0-9]:[0-9][0-9]:[0-9][0-9] [0-9][0-9]:[0-9][0-9]:[0-9][0-9]'
                    AND substr(capture_date,1,4)<>'0000'
                    AND substr(capture_date,12,2) BETWEEN '00' AND '23'
                    AND substr(capture_date,15,2) BETWEEN '00' AND '59'
                    AND substr(capture_date,18,2) BETWEEN '00' AND '59'
                    AND date(substr(capture_date,1,4)||'-'||substr(capture_date,6,2)||'-'||substr(capture_date,9,2)||substr(capture_date,11),'+0 days')=
                        substr(capture_date,1,4)||'-'||substr(capture_date,6,2)||'-'||substr(capture_date,9,2)
                    THEN (unixepoch(substr(capture_date,1,4)||'-'||substr(capture_date,6,2)||'-'||substr(capture_date,9,2)||substr(capture_date,11))+62135596800)*10000000
                    ELSE NULL END
                ) STORED,
                PRIMARY KEY(tier,image_id)
            ) WITHOUT ROWID;
            CREATE INDEX idx_gallery_projection_image ON gallery_projection(image_id);
            CREATE INDEX idx_gallery_projection_folder ON gallery_projection(photo_folder_id);

            """;
        cmd.ExecuteNonQuery();

        cmd.CommandText = CreateSourceViewSql;
        cmd.ExecuteNonQuery();

        // Delete/insert, rather than INSERT OR REPLACE, so the outer
        // statement's conflict policy cannot silently skip a refresh.
        void Trigger(string name, string operation, string table, string body)
        {
            cmd.CommandText = $"CREATE TRIGGER {name} AFTER {operation} ON {table} BEGIN {body} END;";
            cmd.ExecuteNonQuery();
        }
        static string Refresh(string predicate) =>
            $"DELETE FROM gallery_projection WHERE {predicate}; " +
            $"INSERT INTO gallery_projection SELECT * FROM gallery_projection_source WHERE {predicate};";

        Trigger("gp_images_insert", "INSERT", "images", Refresh("image_id=NEW.id"));
        Trigger("gp_images_update", "UPDATE OF id,photo_folder_id,file_name,extension,file_size,modified_utc_ticks,created_utc_ticks,width,height,import_error", "images",
            Refresh("image_id IN (OLD.id,NEW.id)"));
        Trigger("gp_images_delete", "DELETE", "images", "DELETE FROM gallery_projection WHERE image_id=OLD.id;");

        foreach (var table in new[] { "image_exif", "image_tags" })
        {
            Trigger("gp_" + table + "_insert", "INSERT", table, Refresh("image_id=NEW.image_id"));
            var columns = table == "image_exif"
                ? "image_id,source_modified_utc_ticks,source_file_size,exif_json,date_time_original,gps_latitude,gps_longitude"
                : "image_id,keywords";
            Trigger("gp_" + table + "_update", "UPDATE OF " + columns, table,
                Refresh("image_id IN (OLD.image_id,NEW.image_id)"));
            Trigger("gp_" + table + "_delete", "DELETE", table, Refresh("image_id=OLD.image_id"));
        }
        // A compact row carries a stable packed-content receipt, not the
        // physical pack path. Existing rows have a distinct negative rowid;
        // every new/replaced span gets a fresh negative 62-bit nonce.
        // Metadata-only updates leave this identity alone. No pack bytes
        // need reading during an index reload.
        const string renew="""
            UPDATE thumbnail_entries SET cache_revision=-(4611686018427387904+abs(random()%4611686018427387903))
            WHERE image_id=NEW.image_id AND tier=NEW.tier;
            """;
        Trigger("gp_thumbnail_revision_insert","INSERT","thumbnail_entries",renew);
        Trigger("gp_thumbnail_revision_update","UPDATE OF pack_file,byte_offset,byte_length,pixel_width,pixel_height","thumbnail_entries",renew);
        Trigger("gp_thumbnail_insert", "INSERT", "thumbnail_entries",
            Refresh("image_id=NEW.image_id AND tier=NEW.tier"));
        Trigger("gp_thumbnail_update", "UPDATE OF image_id,tier,pixel_width,pixel_height,source_modified_utc_ticks,cache_revision", "thumbnail_entries",
            Refresh("(image_id=OLD.image_id AND tier=OLD.tier) OR (image_id=NEW.image_id AND tier=NEW.tier)"));
        Trigger("gp_thumbnail_delete", "DELETE", "thumbnail_entries",
            Refresh("image_id=OLD.image_id AND tier=OLD.tier"));

        Trigger("gp_folder_insert", "INSERT", "photo_folders", Refresh("photo_folder_id=NEW.id"));
        Trigger("gp_folder_update", "UPDATE OF id", "photo_folders",
            Refresh("photo_folder_id IN (OLD.id,NEW.id)"));
        Trigger("gp_folder_delete", "DELETE", "photo_folders",
            "DELETE FROM gallery_projection WHERE photo_folder_id=OLD.id;");

        cmd.CommandText = "SELECT tiers_csv FROM browse_cache_settings WHERE id=1;";
        var csv = cmd.ExecuteScalar() as string;
        var tiers = BrowseThumbnailProfile.Normalize((csv ?? "384")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var tier) ? tier : 0)).Tiers;
        SynchronizeTiers(connection, tx, tiers);
        cmd.CommandText = """
            INSERT OR IGNORE INTO catalog_migrations(migration_key) VALUES('gallery-projection-v3');
            INSERT OR IGNORE INTO catalog_migrations(migration_key) VALUES('gallery-tag-identity-v1');
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    // Profile changes add only the new tier and remove only obsolete tiers.
    // All of this commits together with the existing profile configuration.
    internal static void SynchronizeTiers(SqliteConnection connection, SqliteTransaction tx,
        IReadOnlyList<int> tiers)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT tier FROM gallery_projection_tiers;";
        var existing = new HashSet<int>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) existing.Add(reader.GetInt32(0));

        cmd.Parameters.AddWithValue("$tier", 0);
        foreach (var obsolete in existing.Except(tiers))
        {
            cmd.Parameters["$tier"].Value = obsolete;
            cmd.CommandText = """
                DELETE FROM gallery_projection WHERE tier=$tier;
                DELETE FROM gallery_projection_tiers WHERE tier=$tier;
                """;
            cmd.ExecuteNonQuery();
        }
        foreach (var added in tiers.Except(existing))
        {
            cmd.Parameters["$tier"].Value = added;
            cmd.CommandText = """
                INSERT INTO gallery_projection_tiers(tier) VALUES($tier);
                INSERT INTO gallery_projection SELECT * FROM gallery_projection_source WHERE tier=$tier;
                """;
            cmd.ExecuteNonQuery();
        }
    }
}


