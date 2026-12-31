using System.IO;
using Microsoft.Data.Sqlite;
using PCasa.App.Models;

namespace PCasa.App.Data;

public sealed class LocalDatabase
{
    public string DatabasePath { get; }
    private readonly bool _readOnly;
    private readonly bool _offlineReadOnly;
    internal bool IsReadOnly => _readOnly;

    // One admission gate per catalog, also shared by reopened repository
    // instances. This is a transaction gate, NOT an additional job queue.
    // Never enter it while holding a SQLite write transaction or across
    // source access, inference, or original-file writes.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string,CatalogWriteGate> WriteGates=
        new(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    private static CatalogWriteGate GateForPath(string path)
        => WriteGates.GetOrAdd(Path.GetFullPath(path),_=>new CatalogWriteGate());

    private CatalogWriteGate WriteGate=>GateForPath(DatabasePath);

    // Batch repositories already own an open connection. Their write
    // transaction must participate in the SAME per-catalog gate, without
    // another LocalDatabase instance or a gate held for the whole session.
    internal static IDisposable EnterCatalogWriteForConnection(SqliteConnection connection,
        bool manual=false,CancellationToken token=default)
        =>GateForPath(connection.DataSource).Enter(manual,token);

    public IDisposable EnterCatalogWrite(bool manual=false,CancellationToken token=default)
        =>WriteGate.Enter(manual,token);
    public bool HasWaitingManualCatalogWrite=>WriteGate.HasWaitingManual;

    private sealed class CatalogWriteGate
    {
        private readonly object _sync=new();
        private int _manualWaiters;
        private bool _held;
        // Opt-in CI diagnostics: collect the acquiring call path only for
        // the isolated regression runner, with zero stack capture in normal use.
        private static readonly bool TraceWaits =
            Environment.GetEnvironmentVariable("PCASA_TRACE_WRITE_GATE") == "1";
        private string? _holderTrace;
        public bool HasWaitingManual {get{lock(_sync)return _manualWaiters>0;}}

        public IDisposable Enter(bool manual,CancellationToken token)
        {
            lock(_sync)
            {
                if(manual)_manualWaiters++;
                try
                {
                    long waitStarted=TraceWaits?Environment.TickCount64:0;
                    bool reported=false;
                    while(_held||(!manual&&_manualWaiters>0))
                    {
                        token.ThrowIfCancellationRequested();
                        if(TraceWaits&&!reported&&Environment.TickCount64-waitStarted>=5000)
                        {
                            reported=true;
                            string detail=$"[CatalogWriteGate.Wait] Manual={manual}; Thread={Environment.CurrentManagedThreadId}; "+
                                $"Held={_held}; ManualWaiters={_manualWaiters}\nOwner: {_holderTrace}\nWaiter: {Environment.StackTrace}";
                            // Diagnostic output must not hold the admission monitor.
                            ThreadPool.QueueUserWorkItem(_=>Console.Error.WriteLine(detail));
                        }
                        Monitor.Wait(_sync,25);
                    }
                    token.ThrowIfCancellationRequested();
                    _held=true;
                    if(TraceWaits)_holderTrace=$"Thread={Environment.CurrentManagedThreadId}\n{Environment.StackTrace}";
                    return new Lease(this);
                }
                finally
                {
                    if(manual){_manualWaiters--;Monitor.PulseAll(_sync);}
                }
            }
        }

        private void Release()
        {
            lock(_sync){_held=false;_holderTrace=null;Monitor.PulseAll(_sync);}
        }
        private sealed class Lease(CatalogWriteGate owner):IDisposable
        {
            private CatalogWriteGate? _owner=owner;
            public void Dispose()=>Interlocked.Exchange(ref _owner,null)?.Release();
        }
    }

    // Shared by the scanner and durable face jobs using this database.
    // Notifications never run inside the write transaction.
    public event Action<IReadOnlyCollection<long>>? FaceMembershipCommitted;

    // Analysis results are NOT person-membership changes. Zero-face results
    // and observations without a person ID still change an open review.
    public event Action<long,string?>? FaceAnalysisResultCommitted;
    internal void NotifyFaceAnalysisResultCommitted(long imageId,string? requestKey)
    {
        if(FaceAnalysisResultCommitted is not { } handlers)return;
        foreach(Action<long,string?> handler in handlers.GetInvocationList())
        {
            try{handler(imageId,requestKey);}
            catch(Exception ex){PCasa.App.Services.PCasaDiagnostics.Write("Face.AnalysisNotification",ex);}
        }
    }

    internal void NotifyFaceMembershipCommitted(IReadOnlyCollection<long> people)
    {
        if(people.Count==0||FaceMembershipCommitted is not { } handlers)return;
        foreach(Action<IReadOnlyCollection<long>> handler in handlers.GetInvocationList())
        {
            try{handler(people);}
            catch(Exception ex){PCasa.App.Services.PCasaDiagnostics.Write("Face.MembershipNotification",ex);}
        }
    }

    public LocalDatabase(string? databasePath = null, bool readOnly = false, bool offlineReadOnly = false)
    {
        if (readOnly && string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("A read-only catalog requires an explicit path.", nameof(databasePath));
        if (offlineReadOnly && !readOnly)
            throw new ArgumentException("An offline catalog must be read-only.", nameof(offlineReadOnly));
        _readOnly = readOnly;
        _offlineReadOnly = offlineReadOnly;
        DatabasePath = databasePath ?? Path.Combine(
            PCasa.App.Services.PcasaDataPaths.SharedDataRoot, "pcasa.db");

        if (!readOnly) Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!);
    }

    public SqliteConnection OpenConnection()
    {
        // The prototype can read a closed, checkpointed catalog directly
        // from read-only SMB. A live WAL cannot be shared across hosts.
        // Never bypass locking on a catalog with outstanding journal files.
        if (_offlineReadOnly)
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
                if (File.Exists(DatabasePath + suffix))
                    throw new IOException("PCasa auf dem Windows-Rechner vollständig beenden. Datenbank-Journal vorhanden: " + suffix);

        var connection = _readOnly
            ? new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = _offlineReadOnly
                    ? new Uri(Path.GetFullPath(DatabasePath)).AbsoluteUri + "?immutable=1"
                    : DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private, Pooling = false
            }.ToString())
            : new SqliteConnection($"Data Source={DatabasePath};Mode=ReadWriteCreate;Cache=Private");
        connection.Open();

        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;"
            + (_readOnly ? " PRAGMA query_only = ON;" : "");
        pragma.ExecuteNonQuery();

        return connection;
    }

    // One persistent acceptance sequence for all user jobs, including
    // monitored-root admission. Values above the legacy sequence range
    // ensure new LIFO requests precede all previously accepted defaults.
    private static void EnsureSchedulerAcceptanceSequence(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS scheduler_acceptance_sequence (
                id INTEGER PRIMARY KEY CHECK(id=1), last_value INTEGER NOT NULL);
            INSERT OR IGNORE INTO scheduler_acceptance_sequence(id,last_value)
                VALUES (1,1000000000000);
            """;
        command.ExecuteNonQuery();
    }

    internal static long NextSchedulerAcceptanceSequence(
        SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE scheduler_acceptance_sequence SET last_value=last_value+1
            WHERE id=1 RETURNING last_value;
            """;
        return Convert.ToInt64(command.ExecuteScalar()
            ?? throw new InvalidDataException("Scheduler acceptance sequence is missing."));
    }

    public void Initialize()
    {
        // Schema migrations own the catalog for their duration. Their SQL
        // helpers receive this connection and do not acquire a second gate.
        using var admission=EnterCatalogWrite(manual:true);
        using var connection = OpenConnection();

        using (var journalMode = connection.CreateCommand())
        {
            journalMode.CommandText = "PRAGMA journal_mode = WAL;";
            journalMode.ExecuteScalar();
        }

        if (HasCurrentSchema(connection)) return;

        EnsureSchedulerAcceptanceSequence(connection);
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                CREATE TABLE IF NOT EXISTS monitored_folders (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    local_path TEXT NOT NULL COLLATE NOCASE UNIQUE,
                    canonical_path TEXT NOT NULL,
                    is_network INTEGER NOT NULL CHECK (is_network IN (0, 1)),
                    server_sync_enabled INTEGER NOT NULL DEFAULT 0 CHECK (server_sync_enabled IN (0, 1)),
                    created_utc TEXT NOT NULL
                );

                -- A directory explicitly created by PCasa remains selectable
                -- even before its first image is indexed. The filesystem
                -- remains authoritative; this is a durable tree projection.
                CREATE TABLE IF NOT EXISTS created_photo_directories (
                    monitored_folder_id INTEGER NOT NULL,
                    local_path TEXT NOT NULL COLLATE NOCASE,
                    created_utc TEXT NOT NULL,
                    PRIMARY KEY (monitored_folder_id, local_path),
                    FOREIGN KEY (monitored_folder_id)
                        REFERENCES monitored_folders(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS photo_folders (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    monitored_folder_id INTEGER NOT NULL,
                    local_path TEXT NOT NULL,
                    canonical_path TEXT NOT NULL COLLATE NOCASE UNIQUE,
                    display_name TEXT NOT NULL,
                    indexed_utc TEXT NOT NULL,
                    FOREIGN KEY (monitored_folder_id) REFERENCES monitored_folders(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS images (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    folder_id INTEGER NOT NULL,
                    photo_folder_id INTEGER NULL,
                    local_path TEXT NOT NULL,
                    canonical_path TEXT NOT NULL COLLATE NOCASE UNIQUE,
                    file_name TEXT NOT NULL,
                    extension TEXT NOT NULL,
                    file_size INTEGER NOT NULL,
                    modified_utc_ticks INTEGER NOT NULL,
                    created_utc_ticks INTEGER NULL,
                    width INTEGER NOT NULL,
                    height INTEGER NOT NULL,
                    thumbnail_path TEXT NOT NULL,
                    indexed_utc TEXT NOT NULL,
                    FOREIGN KEY (folder_id) REFERENCES monitored_folders(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS image_favorites (
                    image_id INTEGER PRIMARY KEY,
                    FOREIGN KEY (image_id) REFERENCES images(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS virtual_folders (
                    id TEXT PRIMARY KEY NOT NULL,
                    parent_id TEXT REFERENCES virtual_folders(id) ON DELETE CASCADE,
                    name TEXT NOT NULL COLLATE NOCASE
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ux_virtual_folders_siblings
                    ON virtual_folders(COALESCE(parent_id,''),name COLLATE NOCASE);
                CREATE TABLE IF NOT EXISTS virtual_folder_images (
                    folder_id TEXT NOT NULL REFERENCES virtual_folders(id) ON DELETE CASCADE,
                    image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                    PRIMARY KEY(folder_id,image_id)
                );
                CREATE INDEX IF NOT EXISTS ix_virtual_folder_images_image ON virtual_folder_images(image_id);

                CREATE TABLE IF NOT EXISTS virtual_folder_pending_images (
                    folder_id TEXT NOT NULL REFERENCES virtual_folders(id) ON DELETE CASCADE,
                    canonical_path TEXT NOT NULL COLLATE NOCASE,
                    local_path TEXT NOT NULL,
                    sha256 BLOB NULL CHECK(sha256 IS NULL OR length(sha256)=32),
                    PRIMARY KEY(folder_id,canonical_path)
                );
                CREATE INDEX IF NOT EXISTS ix_virtual_pending_path ON virtual_folder_pending_images(canonical_path);
                CREATE TRIGGER IF NOT EXISTS virtual_pending_image_insert
                    AFTER INSERT ON images
                    WHEN EXISTS(SELECT 1 FROM virtual_folder_pending_images WHERE canonical_path=NEW.canonical_path)
                    BEGIN
                        INSERT OR IGNORE INTO virtual_folder_images(folder_id,image_id)
                            SELECT folder_id,NEW.id FROM virtual_folder_pending_images WHERE canonical_path=NEW.canonical_path;
                        DELETE FROM virtual_folder_pending_images WHERE canonical_path=NEW.canonical_path;
                    END;
                CREATE TRIGGER IF NOT EXISTS virtual_pending_image_relocate
                    AFTER UPDATE OF canonical_path ON images
                    WHEN EXISTS(SELECT 1 FROM virtual_folder_pending_images WHERE canonical_path=NEW.canonical_path)
                    BEGIN
                        INSERT OR IGNORE INTO virtual_folder_images(folder_id,image_id)
                            SELECT folder_id,NEW.id FROM virtual_folder_pending_images WHERE canonical_path=NEW.canonical_path;
                        DELETE FROM virtual_folder_pending_images WHERE canonical_path=NEW.canonical_path;
                    END;

                CREATE TABLE IF NOT EXISTS favorite_folders (
                    source_folder_id INTEGER PRIMARY KEY,
                    mode TEXT NOT NULL CHECK(mode IN ('Physical','Virtual')),
                    suffix TEXT NOT NULL,
                    placement TEXT NOT NULL DEFAULT 'Parallel' CHECK(placement IN ('Parallel','Subdirectory')),
                    custom_root TEXT NULL,
                    target_path TEXT NULL COLLATE NOCASE UNIQUE,
                    created INTEGER NOT NULL DEFAULT 0,
                    FOREIGN KEY(source_folder_id) REFERENCES photo_folders(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS favorite_folder_copies (
                    source_folder_id INTEGER NOT NULL,
                    file_name TEXT NOT NULL COLLATE NOCASE,
                    sha256 TEXT NOT NULL,
                    PRIMARY KEY(source_folder_id,file_name),
                    FOREIGN KEY(source_folder_id) REFERENCES favorite_folders(source_folder_id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS excluded_folders (
                    monitored_folder_id INTEGER NOT NULL,
                    local_path TEXT NOT NULL COLLATE NOCASE,
                    created_utc TEXT NOT NULL,
                    PRIMARY KEY (monitored_folder_id, local_path),
                    FOREIGN KEY (monitored_folder_id)
                        REFERENCES monitored_folders(id) ON DELETE CASCADE
                );

                -- Child exceptions to excluded_folders. Existing databases
                -- remain valid; an empty table preserves the old behavior.
                CREATE TABLE IF NOT EXISTS included_folders (
                    monitored_folder_id INTEGER NOT NULL,
                    local_path TEXT NOT NULL COLLATE NOCASE,
                    created_utc TEXT NOT NULL,
                    PRIMARY KEY (monitored_folder_id, local_path),
                    FOREIGN KEY (monitored_folder_id)
                        REFERENCES monitored_folders(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS thumbnail_entries (
                    image_id INTEGER NOT NULL,
                    tier INTEGER NOT NULL,
                    pack_file TEXT NOT NULL,
                    byte_offset INTEGER NOT NULL,
                    byte_length INTEGER NOT NULL,
                    pixel_width INTEGER NOT NULL,
                    pixel_height INTEGER NOT NULL,
                    source_modified_utc_ticks INTEGER NOT NULL,
                    PRIMARY KEY (image_id, tier),
                    FOREIGN KEY (image_id) REFERENCES images(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS browse_cache_settings (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    tiers_csv TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );

                INSERT INTO browse_cache_settings (id, tiers_csv, updated_utc)
                VALUES (1, '384', strftime('%Y-%m-%dT%H:%M:%fZ','now'))
                ON CONFLICT(id) DO NOTHING;
                """;
            command.ExecuteNonQuery();
        }

        // Additive migration: preserve old catalogs and all packed thumbnails.
        // Existing images are enriched on their next ordinary scan. Never
        // pretend that indexed_utc is the source file's creation timestamp.
        EnsureColumn(connection, "favorite_folders", "custom_root", "TEXT NULL");
        EnsureColumn(connection, "favorite_folders", "placement", "TEXT NOT NULL DEFAULT 'Parallel' CHECK(placement IN ('Parallel','Subdirectory'))");
        EnsureColumn(connection, "images", "created_utc_ticks", "INTEGER NULL");
        EnsureColumn(connection, "images", "content_sha256", "BLOB NULL");
        EnsureColumn(connection, "images", "import_error", "TEXT NULL");
        EnsureColumn(connection, "images", "import_attempt_utc", "TEXT NULL");
        EnsureColumn(connection, "images", "import_decoder_revision", "INTEGER NOT NULL DEFAULT 0");

        // One metadata row per photo, deleted by the existing image FK.
        // The complete EXIF JSON is kept alongside indexed camera/GPS fields.
        using (var exif = connection.CreateCommand())
        {
            exif.CommandText = """
                CREATE TABLE IF NOT EXISTS image_exif (
                    image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE,
                    source_modified_utc_ticks INTEGER NOT NULL,
                    source_file_size INTEGER NOT NULL,
                    exif_json TEXT NOT NULL,
                    camera_make TEXT,
                    camera_model TEXT,
                    date_time_original TEXT,
                    gps_latitude REAL,
                    gps_longitude REAL,
                    gps_altitude REAL
                );
                CREATE INDEX IF NOT EXISTS idx_image_exif_gps
                    ON image_exif(gps_latitude, gps_longitude)
                    WHERE gps_latitude IS NOT NULL AND gps_longitude IS NOT NULL;
                CREATE INDEX IF NOT EXISTS idx_image_exif_camera
                    ON image_exif(camera_make, camera_model);
                """;
            exif.ExecuteNonQuery();
        }

        // RAW originals must never be modified. A catalog-only GPS override
        // is explicitly retained in SQLite and projected back onto image_exif
        // after each source metadata rescan. No sidecars and no RAW writes.
        using (var rawGps = connection.CreateCommand())
        {
            rawGps.CommandText = """
                CREATE TABLE IF NOT EXISTS raw_gps_overrides (
                    image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE,
                    gps_latitude REAL,
                    gps_longitude REAL
                );
                CREATE TRIGGER IF NOT EXISTS raw_gps_after_exif_insert
                AFTER INSERT ON image_exif
                WHEN EXISTS(SELECT 1 FROM raw_gps_overrides WHERE image_id=NEW.image_id)
                BEGIN
                    UPDATE image_exif
                       SET gps_latitude=(SELECT gps_latitude FROM raw_gps_overrides WHERE image_id=NEW.image_id),
                           gps_longitude=(SELECT gps_longitude FROM raw_gps_overrides WHERE image_id=NEW.image_id)
                     WHERE image_id=NEW.image_id;
                END;
                CREATE TRIGGER IF NOT EXISTS raw_gps_after_exif_update
                AFTER UPDATE OF gps_latitude,gps_longitude ON image_exif
                WHEN EXISTS(SELECT 1 FROM raw_gps_overrides WHERE image_id=NEW.image_id)
                 AND (NEW.gps_latitude IS NOT
                      (SELECT gps_latitude FROM raw_gps_overrides WHERE image_id=NEW.image_id)
                   OR NEW.gps_longitude IS NOT
                      (SELECT gps_longitude FROM raw_gps_overrides WHERE image_id=NEW.image_id))
                BEGIN
                    UPDATE image_exif
                       SET gps_latitude=(SELECT gps_latitude FROM raw_gps_overrides WHERE image_id=NEW.image_id),
                           gps_longitude=(SELECT gps_longitude FROM raw_gps_overrides WHERE image_id=NEW.image_id)
                     WHERE image_id=NEW.image_id;
                END;
                """;
            rawGps.ExecuteNonQuery();
        }

        // One durable metadata index shared by scanner, sidebar and tag search.
        // FTS rows are synchronized by SQLite triggers; no second in-memory tag list.
        using (var tags = connection.CreateCommand())
        {
            tags.CommandText = """
                CREATE TABLE IF NOT EXISTS image_tags (
                    image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE,
                    keywords TEXT NOT NULL DEFAULT '',
                    source_modified_utc_ticks INTEGER NOT NULL
                );
                CREATE VIRTUAL TABLE IF NOT EXISTS image_tags_fts USING fts5(
                    keywords, content='image_tags', content_rowid='image_id',
                    tokenize='unicode61 remove_diacritics 2'
                );
                CREATE TRIGGER IF NOT EXISTS image_tags_insert AFTER INSERT ON image_tags BEGIN
                    INSERT INTO image_tags_fts(rowid, keywords)
                    VALUES (new.image_id, new.keywords);
                END;
                CREATE TRIGGER IF NOT EXISTS image_tags_delete AFTER DELETE ON image_tags BEGIN
                    INSERT INTO image_tags_fts(image_tags_fts, rowid, keywords)
                    VALUES ('delete', old.image_id, old.keywords);
                END;
                CREATE TRIGGER IF NOT EXISTS image_tags_update AFTER UPDATE ON image_tags BEGIN
                    INSERT INTO image_tags_fts(image_tags_fts, rowid, keywords)
                    VALUES ('delete', old.image_id, old.keywords);
                    INSERT INTO image_tags_fts(rowid, keywords)
                    VALUES (new.image_id, new.keywords);
                END;
                """;
            tags.ExecuteNonQuery();
        }

        // A root can be removed from the catalog immediately. Orphaned
        // thumbnails and packed-cache bytes are reclaimed later at idle.
        // This durable marker makes interrupted cleanup resume after restart.
        using (var maintenance = connection.CreateCommand())
        {
            maintenance.CommandText = """
                CREATE TABLE IF NOT EXISTS cache_maintenance (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    cleanup_pending INTEGER NOT NULL DEFAULT 0
                        CHECK (cleanup_pending IN (0, 1)),
                    request_generation INTEGER NOT NULL DEFAULT 0
                );
                INSERT INTO cache_maintenance(id, cleanup_pending)
                VALUES (1, 0) ON CONFLICT(id) DO NOTHING;
                """;
            maintenance.ExecuteNonQuery();
        }
        // Additive migration for catalogs created before maintenance requests
        // carried a generation. No existing thumbnail/catalog rows are touched.
        EnsureColumn(connection, "cache_maintenance", "request_generation",
            "INTEGER NOT NULL DEFAULT 0");

        // Durable tag intentions. SQLite is the immediate UI projection;
        // this table is the restart-safe record of edits not yet in the file.
        using (var pendingTags = connection.CreateCommand())
        {
            pendingTags.CommandText = """
                CREATE TABLE IF NOT EXISTS pending_tag_edits (
                    image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                    tag TEXT NOT NULL COLLATE NOCASE,
                    desired_present INTEGER NOT NULL CHECK(desired_present IN (0,1)),
                    revision INTEGER NOT NULL DEFAULT 1,
                    updated_utc TEXT NOT NULL,
                    PRIMARY KEY (image_id, tag)
                );
                """;
            pendingTags.ExecuteNonQuery();
        }
        // The current revision carries the identity of the accepting job.
        // Older catalogs have no such identity; retain their pending edits
        // for explicit review instead of attributing them to a new job.
        EnsureColumn(connection, "pending_tag_edits", "owner_key", "TEXT NULL");
        EnsureColumn(connection, "pending_tag_edits", "base_present", "INTEGER NULL");

        // The last used tags are shared by every sidebar opening in this local
        // catalogue, rather than being lost with the window's in-memory state.
        using (var recent = connection.CreateCommand())
        {
            recent.CommandText = """
                CREATE TABLE IF NOT EXISTS recent_tags (
                    tag TEXT PRIMARY KEY COLLATE NOCASE,
                    last_used_utc TEXT NOT NULL
                );
                """;
            recent.ExecuteNonQuery();
        }

        // Scheduler source identity survives removal of a monitored_folders row.
        // This additive migration does not change or delete existing catalog data.
        using (var sources = connection.CreateCommand())
        {
            sources.CommandText = """
                CREATE TABLE IF NOT EXISTS scheduler_sources (
                    canonical_path TEXT PRIMARY KEY COLLATE NOCASE,
                    generation INTEGER NOT NULL DEFAULT 1 CHECK (generation > 0),
                    scan_epoch INTEGER NOT NULL DEFAULT 0 CHECK (scan_epoch >= 0),
                    desired_present INTEGER NOT NULL CHECK (desired_present IN (0, 1)),
                    updated_utc TEXT NOT NULL
                );
                INSERT OR IGNORE INTO scheduler_sources
                    (canonical_path, generation, desired_present, updated_utc)
                SELECT canonical_path, 1, 1, strftime('%Y-%m-%dT%H:%M:%fZ','now')
                FROM monitored_folders;
                """;
            sources.ExecuteNonQuery();
        }
        // Manual scan epochs are independent from source membership/exclusion
        // generations. Older installations need this additive column.
        EnsureColumn(connection, "scheduler_sources", "scan_epoch",
            "INTEGER NOT NULL DEFAULT 0");

        // Durable directory checkpoints belong only to an unfinished first import.
        // Existing images and monitored folders are never modified by this migration.
        using (var checkpoints = connection.CreateCommand())
        {
            checkpoints.CommandText = """
                CREATE TABLE IF NOT EXISTS initial_scan_directories (
                    monitored_folder_id INTEGER NOT NULL,
                    local_path TEXT NOT NULL COLLATE NOCASE,
                    source_generation INTEGER NOT NULL,
                    scan_epoch INTEGER NOT NULL,
                    completed_utc TEXT NOT NULL,
                    PRIMARY KEY (monitored_folder_id, local_path),
                    FOREIGN KEY (monitored_folder_id)
                        REFERENCES monitored_folders(id) ON DELETE CASCADE
                );
                """;
            checkpoints.ExecuteNonQuery();
        }

        // Last successfully committed file in the currently unfinished directory.
        // A stable filename ordering permits restart without re-decoding prior
        // images. This is a progress hint, never authorization for pruning.
        using (var fileCursor = connection.CreateCommand())
        {
            fileCursor.CommandText = """
                CREATE TABLE IF NOT EXISTS initial_scan_file_cursors (
                    monitored_folder_id INTEGER NOT NULL,
                    local_directory TEXT NOT NULL COLLATE NOCASE,
                    last_file_name TEXT NOT NULL,
                    source_generation INTEGER NOT NULL,
                    scan_epoch INTEGER NOT NULL,
                    updated_utc TEXT NOT NULL,
                    PRIMARY KEY(monitored_folder_id, local_directory),
                    FOREIGN KEY(monitored_folder_id)
                        REFERENCES monitored_folders(id) ON DELETE CASCADE
                );
                """;
            fileCursor.ExecuteNonQuery();
        }

        // Same restart-safe receipt format for manual scans and automatic
        // reconciliation; first imports keep their existing durable receipts.
        // A row describes ONE inventory, never a permanent "already scanned"
        // flag. Success removes the entire receipt; the next fresh scan
        // starts at the first file again.
        using (var regularScan = connection.CreateCommand())
        {
            regularScan.CommandText = """
                CREATE TABLE IF NOT EXISTS automatic_change_jobs (
                    queue_order INTEGER PRIMARY KEY AUTOINCREMENT,
                    task_key TEXT NOT NULL COLLATE NOCASE UNIQUE,
                    monitored_folder_id INTEGER NOT NULL,
                    local_path TEXT NOT NULL,
                    kind INTEGER NOT NULL,
                    recursive INTEGER NOT NULL,
                    force_exif_refresh INTEGER NOT NULL,
                    revision TEXT NOT NULL,
                    FOREIGN KEY(monitored_folder_id)
                        REFERENCES monitored_folders(id) ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS idx_automatic_change_file_path
                    ON automatic_change_jobs(monitored_folder_id,kind,local_path COLLATE NOCASE);
                CREATE TABLE IF NOT EXISTS automatic_file_package_progress (
                    monitored_folder_id INTEGER NOT NULL REFERENCES monitored_folders(id) ON DELETE CASCADE,
                    directory TEXT NOT NULL COLLATE NOCASE,
                    completed INTEGER NOT NULL DEFAULT 0,
                    queue_order INTEGER NOT NULL,
                    PRIMARY KEY(monitored_folder_id,directory));
                CREATE TABLE IF NOT EXISTS pixel_hashes (
                    source_sha256 BLOB PRIMARY KEY CHECK(length(source_sha256)=32),
                    pixel_sha256 BLOB NOT NULL CHECK(length(pixel_sha256)=32)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS metadata_hash_verification (
                    image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE);
                CREATE TRIGGER IF NOT EXISTS clear_metadata_hash_verification
                    AFTER UPDATE OF content_sha256 ON images
                    WHEN NEW.content_sha256 IS NOT NULL AND length(NEW.content_sha256)=32
                    BEGIN
                        DELETE FROM metadata_hash_verification WHERE image_id=NEW.id;
                    END;
                CREATE TABLE IF NOT EXISTS scan_resume_jobs (
                    scan_key TEXT PRIMARY KEY,
                    monitored_folder_id INTEGER NOT NULL,
                    scan_root TEXT NOT NULL COLLATE NOCASE,
                    source_generation INTEGER NOT NULL,
                    scan_epoch INTEGER NOT NULL,
                    checked_count INTEGER NOT NULL DEFAULT 0,
                    started_utc TEXT NOT NULL,
                    FOREIGN KEY(monitored_folder_id)
                        REFERENCES monitored_folders(id) ON DELETE CASCADE
                );
                CREATE TABLE IF NOT EXISTS scan_resume_directories (
                    scan_key TEXT NOT NULL,
                    local_directory TEXT NOT NULL COLLATE NOCASE,
                    last_file_name TEXT,
                    completed INTEGER NOT NULL DEFAULT 0 CHECK(completed IN (0,1)),
                    PRIMARY KEY(scan_key,local_directory),
                    FOREIGN KEY(scan_key)
                        REFERENCES scan_resume_jobs(scan_key) ON DELETE CASCADE
                );
                """;
            regularScan.ExecuteNonQuery();
        }
        // Version the semantics, not the job identity. Old filename receipts
        // do not prove a complete streaming directory reconciliation.
        EnsureColumn(connection, "scan_resume_jobs", "receipt_version",
            "INTEGER NOT NULL DEFAULT 0");

        // Long-lived first-pass progress belongs to the monitored source
        // and the individual directory, NOT to a particular scan job. A
        // successful job may clear its ordinary restart receipts without
        // replaying 14,000 previously imported NAS photos next time.
        // Generation changes (folder selection/exclusions) invalidate this
        // hint. Background reconciliation remains a full inventory and is
        // never allowed to use these first-pass shortcuts.
        using (var firstPass = connection.CreateCommand())
        {
            firstPass.CommandText = """
                CREATE TABLE IF NOT EXISTS scan_directory_first_pass (
                    monitored_folder_id INTEGER NOT NULL,
                    local_directory TEXT NOT NULL COLLATE NOCASE,
                    source_generation INTEGER NOT NULL,
                    last_file_name TEXT,
                    completed INTEGER NOT NULL DEFAULT 0 CHECK(completed IN (0,1)),
                    updated_utc TEXT NOT NULL,
                    PRIMARY KEY (monitored_folder_id,local_directory),
                    FOREIGN KEY(monitored_folder_id)
                        REFERENCES monitored_folders(id) ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS idx_scan_directory_first_pass_generation
                    ON scan_directory_first_pass(monitored_folder_id,source_generation);
                CREATE TABLE IF NOT EXISTS scan_import_frontier (
                    monitored_folder_id INTEGER NOT NULL,
                    scan_root TEXT NOT NULL COLLATE NOCASE,
                    source_generation INTEGER NOT NULL,
                    pending_json TEXT NOT NULL,
                    PRIMARY KEY (monitored_folder_id,scan_root),
                    FOREIGN KEY(monitored_folder_id)
                        REFERENCES monitored_folders(id) ON DELETE CASCADE
                );
                """;
            firstPass.ExecuteNonQuery();
        }

        // One persistent completion timestamp per physical subdirectory.
        // A directory is recorded ONLY after its complete, generation-fenced
        // inventory; a root-wide cycle is finished separately, after all
        // descendants have been enumerated. Never infer completeness from
        // "last visited" or from a scan that is still running.
        using (var verified = connection.CreateCommand())
        {
            verified.CommandText = """
                CREATE TABLE IF NOT EXISTS scan_directory_verified (
                    monitored_folder_id INTEGER NOT NULL,
                    local_directory TEXT NOT NULL COLLATE NOCASE,
                    source_generation INTEGER NOT NULL,
                    verified_utc TEXT NOT NULL,
                    PRIMARY KEY(monitored_folder_id,local_directory),
                    FOREIGN KEY(monitored_folder_id)
                        REFERENCES monitored_folders(id) ON DELETE CASCADE
                );
                CREATE TABLE IF NOT EXISTS scan_root_review (
                    monitored_folder_id INTEGER PRIMARY KEY,
                    source_generation INTEGER NOT NULL,
                    last_completed_utc TEXT,
                    retry_after_utc TEXT,
                    completed_cycle INTEGER NOT NULL DEFAULT 0,
                    FOREIGN KEY(monitored_folder_id)
                        REFERENCES monitored_folders(id) ON DELETE CASCADE
                );
                CREATE TABLE IF NOT EXISTS scan_review_cycle (
                    id INTEGER PRIMARY KEY CHECK(id=1),
                    current_cycle INTEGER NOT NULL DEFAULT 1 CHECK(current_cycle>=1),
                    started_utc TEXT NOT NULL
                );
                INSERT INTO scan_review_cycle (id,current_cycle,started_utc)
                VALUES (1,1,strftime('%Y-%m-%dT%H:%M:%fZ','now'))
                ON CONFLICT(id) DO NOTHING;
                """;
            verified.ExecuteNonQuery();
        }

        // Migration of the earlier 30-day completion timestamps: adopt an
        // already finished root into the first fair review round. This runs
        // ONLY when upgrading the schema, not on every process restart;
        // otherwise a later, unfinished cycle could be marked completed.
        var firstReviewMigration =
            !ColumnExists(connection, "scan_root_review", "completed_cycle");
        EnsureColumn(connection, "scan_root_review", "completed_cycle",
            "INTEGER NOT NULL DEFAULT 0");
        // A user's Taskmanager order for complete-root reviews survives
        // restart and is shared by the same existing P4 scan dispatcher.
        // Zero means no explicit position has been assigned yet.
        EnsureColumn(connection, "scan_root_review", "queue_order",
            "INTEGER NOT NULL DEFAULT 0");
        // A user-requested promotion of an existing root-review intent is
        // persisted independently of the current process. P2 never outranks
        // the manual P0 original-file writes.
        EnsureColumn(connection, "scan_root_review", "requested_priority",
            "INTEGER NOT NULL DEFAULT 4");
        if (firstReviewMigration)
        {
            using var migrated = connection.CreateCommand();
            migrated.CommandText = """
                UPDATE scan_root_review SET completed_cycle=1
                 WHERE last_completed_utc IS NOT NULL;
                """;
            migrated.ExecuteNonQuery();
        }

        // Original write failures belong to one shared durable ledger, not
        // separate GPS and tag queues. Create the table during DB setup so
        // direct repository callers (tests/CLI) also support supersession.
        using (var writeFailures = connection.CreateCommand())
        {
            writeFailures.CommandText = """
                CREATE TABLE IF NOT EXISTS original_write_failures (
                    kind TEXT NOT NULL,
                    image_id INTEGER NOT NULL,
                    package_key TEXT NOT NULL,
                    file_path TEXT NOT NULL,
                    attempts INTEGER NOT NULL CHECK(attempts >= 0),
                    last_error TEXT NOT NULL,
                    last_attempt_utc TEXT NOT NULL,
                    resolved INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY(kind,image_id)
                );
                CREATE INDEX IF NOT EXISTS idx_original_write_failures_open
                    ON original_write_failures(resolved,kind,attempts);
                """;
            writeFailures.ExecuteNonQuery();
        }

        // One-time upgrade for folders added by older builds that never
        // initiated their first scan: do not strand an empty monitored root.
        // Completed (including intentionally empty) scans are not repeatedly
        // requeued on every startup: this runs ONLY when the column is new.
        if (!ColumnExists(connection, "monitored_folders", "initial_scan_pending"))
        {
            EnsureColumn(connection, "monitored_folders", "initial_scan_pending",
                "INTEGER NOT NULL DEFAULT 0");
            using var migrate = connection.CreateCommand();
            migrate.CommandText = """
                UPDATE monitored_folders SET initial_scan_pending = 1
                WHERE NOT EXISTS (
                    SELECT 1 FROM images i WHERE i.folder_id = monitored_folders.id);
                """;
            migrate.ExecuteNonQuery();
        }
        // Pending first imports are genuine, durable Tasks, not just a
        // transient startup loop. Their user order survives restarts and
        // does not change the confirmed per-directory scan receipts.
        if (!ColumnExists(connection, "monitored_folders", "initial_scan_queue_order"))
        {
            EnsureColumn(connection, "monitored_folders", "initial_scan_queue_order",
                "INTEGER NOT NULL DEFAULT 0");
            using var firstImportMigration = connection.CreateCommand();
            firstImportMigration.CommandText = """
                UPDATE monitored_folders SET initial_scan_queue_order=id
                 WHERE initial_scan_queue_order=0;
                """;
            firstImportMigration.ExecuteNonQuery();
        }
        EnsureColumn(connection, "monitored_folders", "initial_scan_paused",
            "INTEGER NOT NULL DEFAULT 0");
        // A user can remove a partially completed import from the task queue
        // without claiming that the source was fully imported. This durable
        // tombstone survives restart and never touches saved scan cursors.
        EnsureColumn(connection, "monitored_folders", "initial_scan_deleted",
            "INTEGER NOT NULL DEFAULT 0");
        // Existing roots start at zero. Neither this migration nor a restart
        // touches image identities, thumbnails or original metadata.
        EnsureColumn(connection, "monitored_folders", "last_check_sequence",
            "INTEGER NOT NULL DEFAULT 0");
        using (var checkSequence = connection.CreateCommand())
        {
            checkSequence.CommandText = """
                CREATE TABLE IF NOT EXISTS catalog_check_sequence (
                    id INTEGER PRIMARY KEY CHECK(id=1),
                    last_value INTEGER NOT NULL CHECK(last_value>=0)
                );
                INSERT INTO catalog_check_sequence(id,last_value) VALUES(1,0)
                    ON CONFLICT(id) DO NOTHING;
                """;
            checkSequence.ExecuteNonQuery();
        }
        EnsureColumn(connection, "images", "photo_folder_id", "INTEGER NULL");
        RemoveLegacyRelativePath(connection, "photo_folders");
        EnsureColumn(connection, "photo_folders", "is_raw_original", "INTEGER NOT NULL DEFAULT 0 CHECK(is_raw_original IN (0,1))");
        RemoveLegacyRelativePath(connection, "images");

        using var indexes = connection.CreateCommand();
        indexes.CommandText =
            """
            CREATE INDEX IF NOT EXISTS idx_photo_folders_path
                ON photo_folders(canonical_path COLLATE NOCASE);

            CREATE INDEX IF NOT EXISTS idx_images_photo_folder_name
                ON images(photo_folder_id, file_name COLLATE NOCASE);

            CREATE INDEX IF NOT EXISTS idx_images_file_name
                ON images(file_name COLLATE NOCASE);

            -- Manual file transfers and reconciliation locate an image by
            -- its full local source path. Without this index, 500K images
            -- would require a full catalog scan per moved file.
            CREATE INDEX IF NOT EXISTS idx_images_local_path
                ON images(local_path COLLATE NOCASE);

            CREATE INDEX IF NOT EXISTS idx_thumbnail_entries_tier_image
                ON thumbnail_entries(tier, image_id);

            -- Compaction finds all entries belonging to one pack. Without this
            -- index it scans the entire thumbnail table once per pack file.
            CREATE INDEX IF NOT EXISTS idx_thumbnail_entries_pack_offset
                ON thumbnail_entries(pack_file, byte_offset);

            -- Folder reconciliation limits image candidates to one monitored root.
            CREATE INDEX IF NOT EXISTS idx_images_root_local
                ON images(folder_id, local_path COLLATE NOCASE);
            """;
        indexes.ExecuteNonQuery();
        // Cache jobs are persistent: interrupted writes remain pending after restart.
        // Existing image and pack data are never reset by this migration.
        using (var jobs = connection.CreateCommand())
        {
            jobs.CommandText = """
                CREATE TABLE IF NOT EXISTS browse_cache_jobs (
                    image_id INTEGER PRIMARY KEY,
                    state TEXT NOT NULL DEFAULT 'PENDING',
                    updated_utc TEXT NOT NULL,
                    FOREIGN KEY(image_id) REFERENCES images(id) ON DELETE CASCADE
                );
                CREATE TABLE IF NOT EXISTS browse_cache_tracking (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    tiers_csv TEXT NOT NULL
                );
                CREATE TRIGGER IF NOT EXISTS pcasa_cache_image_added
                AFTER INSERT ON images BEGIN
                    INSERT OR REPLACE INTO browse_cache_jobs(image_id, state, updated_utc)
                    VALUES (NEW.id, 'PENDING', strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                END;
                CREATE TRIGGER IF NOT EXISTS pcasa_cache_image_changed
                AFTER UPDATE OF modified_utc_ticks ON images
                WHEN OLD.modified_utc_ticks <> NEW.modified_utc_ticks BEGIN
                    INSERT OR REPLACE INTO browse_cache_jobs(image_id, state, updated_utc)
                    VALUES (NEW.id, 'PENDING', strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                END;
                """;
            jobs.ExecuteNonQuery();
        }

        // Alpha.43: older PSD gallery tiers may have been built from the
        // wrong embedded Photoshop JPEG (cropped and/or unrotated), while
        // the viewer already uses our correct merged-composite decoder.
        // Invalidate ONLY existing PSD packed tiers ONCE per catalog, and
        // let the normal background cache builder repopulate them from the
        // original composite. No source files, photo IDs, tags, or other
        // thumbnails are modified. The migration marker and invalidation
        // commit atomically so a crash cannot lose the rebuild request.
        using (var migration = connection.CreateCommand())
        {
            migration.CommandText = """
                CREATE TABLE IF NOT EXISTS preview_cache_migrations (
                    name TEXT PRIMARY KEY,
                    completed_utc TEXT NOT NULL
                );
                """;
            migration.ExecuteNonQuery();
        }
        using (var check = connection.CreateCommand())
        {
            check.CommandText = """
                SELECT COUNT(*) FROM preview_cache_migrations
                WHERE name='psd-merged-thumbnail-v2';
                """;
            var alreadyApplied = Convert.ToInt32(check.ExecuteScalar()) > 0;
            if (!alreadyApplied)
            {
                using var tx = connection.BeginTransaction();
                using var invalidate = connection.CreateCommand();
                invalidate.Transaction = tx;
                invalidate.CommandText = """
                    DELETE FROM thumbnail_entries WHERE image_id IN (
                        SELECT id FROM images WHERE extension='.psd' COLLATE NOCASE
                    );
                    """;
                invalidate.ExecuteNonQuery();
                using var queue = connection.CreateCommand();
                queue.Transaction = tx;
                queue.CommandText = """
                    INSERT INTO browse_cache_jobs(image_id,state,updated_utc)
                    SELECT id,'PENDING',strftime('%Y-%m-%dT%H:%M:%fZ','now')
                    FROM images WHERE extension='.psd' COLLATE NOCASE
                    ON CONFLICT(image_id) DO UPDATE SET
                        state='PENDING',updated_utc=excluded.updated_utc;
                    """;
                queue.ExecuteNonQuery();
                using var stamp = connection.CreateCommand();
                stamp.Transaction = tx;
                stamp.CommandText = """
                    INSERT INTO preview_cache_migrations(name,completed_utc)
                    VALUES('psd-merged-thumbnail-v2',
                        strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                    """;
                stamp.ExecuteNonQuery();
                tx.Commit();
            }
        }

        // The filesystem and SQLite cannot share an atomic transaction.
        // Keep a durable intent BEFORE an original is physically moved.
        // The catalog relocation clears it in the SAME SQLite commit.
        // Unresolved intents must remain inspectable, never silently pruned.
        using (var intents = connection.CreateCommand())
        {
            intents.CommandText = """
                CREATE TABLE IF NOT EXISTS file_transfer_intents (
                    operation_id TEXT PRIMARY KEY,
                    image_id INTEGER NOT NULL,
                    source_path TEXT NOT NULL,
                    destination_path TEXT NOT NULL,
                    target_root_id INTEGER NOT NULL,
                    created_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_transfer_intents_source
                    ON file_transfer_intents(source_path COLLATE NOCASE);
                """;
            intents.ExecuteNonQuery();
        }

        // A same-parent DIRECTORY rename spans a filesystem operation and
        // one SQLite transaction. An intent recorded BEFORE Directory.Move
        // lets startup reconcile a crash without rescanning/losing the
        // stable image IDs and their packed thumbnails. Keep the receipt
        // until Undo and UI folder preferences have also been rebased.
        using (var folderRenameIntents = connection.CreateCommand())
        {
            folderRenameIntents.CommandText = """
                CREATE TABLE IF NOT EXISTS folder_rename_intents (
                    operation_id TEXT PRIMARY KEY,
                    source_path TEXT NOT NULL COLLATE NOCASE,
                    target_path TEXT NOT NULL COLLATE NOCASE,
                    canonical_source TEXT NOT NULL COLLATE NOCASE,
                    canonical_target TEXT NOT NULL COLLATE NOCASE,
                    catalog_applied INTEGER NOT NULL DEFAULT 0
                        CHECK(catalog_applied IN (0,1)),
                    created_utc TEXT NOT NULL
                );
                """;
            folderRenameIntents.ExecuteNonQuery();
        }

        // One-time adoption of existing catalogs: only incomplete tier sets
        // are queued. A changed tier profile invalidates the old completion
        // assumption; it is not a reason to delete cached pack files.
        using (var profileCommand = connection.CreateCommand())
        {
            profileCommand.CommandText =
                "SELECT tiers_csv FROM browse_cache_settings WHERE id = 1;";
            var storedCsv = (string?)profileCommand.ExecuteScalar() ?? "384";
            // The persistent profile always describes exactly one active tier.
            // No upgrade-time deletion or inspection of old cache packs.
            var profile = BrowseThumbnailProfile.LargestOnly(storedCsv
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(text => int.TryParse(text, out var tier) ? tier : 0));
            var csv = string.Join(',', profile.Tiers);
            if (!string.Equals(storedCsv, csv, StringComparison.Ordinal))
            {
                profileCommand.CommandText = "UPDATE browse_cache_settings SET tiers_csv=$csv WHERE id=1;";
                profileCommand.Parameters.AddWithValue("$csv", csv);
                profileCommand.ExecuteNonQuery();
            }
            using var previousCommand = connection.CreateCommand();
            previousCommand.CommandText =
                "SELECT tiers_csv FROM browse_cache_tracking WHERE id = 1;";
            var previous = (string?)previousCommand.ExecuteScalar();
            if (!string.Equals(previous, csv, StringComparison.Ordinal))
            {
                using var transaction = connection.BeginTransaction();
                using var enqueue = connection.CreateCommand();
                enqueue.Transaction = transaction;
                if (previous is null)
                {
                    var tiers = csv.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(int.Parse).ToArray();
                    var parameters = tiers.Select((_, i) => "$tier" + i).ToArray();
                    enqueue.CommandText = $"""
                        INSERT OR IGNORE INTO browse_cache_jobs(image_id, state, updated_utc)
                        SELECT i.id, 'PENDING', strftime('%Y-%m-%dT%H:%M:%fZ','now')
                        FROM images i
                        WHERE (SELECT COUNT(*) FROM thumbnail_entries te
                               WHERE te.image_id = i.id
                                 AND te.source_modified_utc_ticks = i.modified_utc_ticks
                                 AND te.tier IN ({string.Join(",", parameters)})) < $required;
                        """;
                    for (var i = 0; i < tiers.Length; i++)
                        enqueue.Parameters.AddWithValue(parameters[i], tiers[i]);
                    enqueue.Parameters.AddWithValue("$required", tiers.Length);
                }
                else
                {
                    enqueue.CommandText = """
                        INSERT OR IGNORE INTO browse_cache_jobs(image_id, state, updated_utc)
                        SELECT id, 'PENDING', strftime('%Y-%m-%dT%H:%M:%fZ','now')
                        FROM images;
                        """;
                }
                enqueue.ExecuteNonQuery();
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    INSERT INTO browse_cache_tracking(id, tiers_csv) VALUES(1, $csv)
                    ON CONFLICT(id) DO UPDATE SET tiers_csv = excluded.tiers_csv;
                    """;
                update.Parameters.AddWithValue("$csv", csv);
                update.ExecuteNonQuery();
                transaction.Commit();
            }
        }
        using (var mutations = connection.CreateCommand())
        {
            mutations.CommandText = """
                CREATE TABLE IF NOT EXISTS metadata_write_receipts (
                    image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE,
                    file_size INTEGER NOT NULL,
                    modified_utc_ticks INTEGER NOT NULL,
                    created_utc_ticks INTEGER NOT NULL,
                    confirmed_utc_ticks INTEGER NOT NULL);
                """;
            mutations.ExecuteNonQuery();
        }
        ResetAlpha64TaskState(connection);
        EnsureColumn(connection,"thumbnail_entries","cache_revision","INTEGER NOT NULL DEFAULT 0");
        MediaDerivationRepository.Initialize(connection);
        GalleryProjectionStore.Initialize(connection);
        using (var profileTx = connection.BeginTransaction())
        using (var profileRead = connection.CreateCommand())
        {
            profileRead.Transaction = profileTx;
            profileRead.CommandText = "SELECT tiers_csv FROM browse_cache_settings WHERE id=1;";
            var tier = int.Parse((string)profileRead.ExecuteScalar()!);
            GalleryProjectionStore.SynchronizeTiers(connection, profileTx, new[] { tier });
            profileTx.Commit();
        }
        FaceCatalogRepository.Initialize(connection);
        using(var review=connection.CreateCommand())
        {
            review.CommandText="""
                CREATE TABLE IF NOT EXISTS scan_review_frontier(
                    root_id INTEGER NOT NULL REFERENCES monitored_folders(id) ON DELETE CASCADE,
                    generation INTEGER NOT NULL,epoch INTEGER NOT NULL,
                    directory TEXT NOT NULL COLLATE NOCASE,
                    completed INTEGER NOT NULL DEFAULT 0,
                    checked_files INTEGER NOT NULL DEFAULT 0,
                    changes_json TEXT NOT NULL DEFAULT '[]',
                    PRIMARY KEY(root_id,generation,epoch,directory));
                CREATE INDEX IF NOT EXISTS ix_review_frontier_pending
                    ON scan_review_frontier(root_id,generation,epoch,completed,directory);
                """;
            review.ExecuteNonQuery();
        }
        UpgradeInventoryAttributePolicy(connection);
        UpgradeAutomaticOrigins(connection);
        EnsureColumn(connection,"automatic_change_jobs","package_directory","TEXT COLLATE NOCASE");
        using(var packages=connection.CreateCommand())
        {
            packages.CommandText="CREATE INDEX IF NOT EXISTS idx_automatic_change_package ON automatic_change_jobs(monitored_folder_id,package_directory COLLATE NOCASE);";
            packages.ExecuteNonQuery();
        }
        RemoveLegacyInternalStagingRows(connection);
        FolderRepository.RecoverWatcherTreeOwners(connection);
        // Only a fully completed initialization may publish this marker.
        // A changed schema cookie (including a future migration or an
        // externally altered schema) forces the ordinary idempotent path.
        if (!HasRequiredSchema(connection))
            throw new InvalidDataException("PCasa catalog migration did not produce the required schema.");
        using var ready = connection.CreateCommand();
        ready.CommandText = "INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key);";
        ready.Parameters.AddWithValue("$key", CurrentSchemaKey(connection));
        ready.ExecuteNonQuery();
    }

    // Upgrade-only catalog correction: reserved staging names were never
    // user photos. Remove their rows, not their source files; foreign keys
    // and existing projection triggers maintain dependent catalog state.
    private static void RemoveLegacyInternalStagingRows(SqliteConnection connection)
    {
        using var tx=connection.BeginTransaction();
        using var cmd=connection.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT id,local_path,photo_folder_id FROM images WHERE file_name LIKE '.pcasa-%'";
        var rows=new List<(long Id,long? Folder)>();
        using(var reader=cmd.ExecuteReader())
            while(reader.Read())
                if(PCasa.App.Services.CatalogMediaFormats.IsInternalMetadataStagingPath(reader.GetString(1)))
                    rows.Add((reader.GetInt64(0),reader.IsDBNull(2)?null:reader.GetInt64(2)));
        if(rows.Count>0)
        {
            cmd.CommandText="DELETE FROM images WHERE id=$id";
            var id=cmd.Parameters.Add("$id",SqliteType.Integer);
            foreach(var row in rows){id.Value=row.Id;cmd.ExecuteNonQuery();}
            cmd.CommandText="DELETE FROM photo_folders WHERE id=$id AND NOT EXISTS(SELECT 1 FROM images WHERE photo_folder_id=$id)";
            foreach(var folder in rows.Select(row=>row.Folder).OfType<long>().Distinct()){id.Value=folder;cmd.ExecuteNonQuery();}
            cmd.Parameters.Clear();
            cmd.CommandText="UPDATE cache_maintenance SET cleanup_pending=1,request_generation=request_generation+1 WHERE id=1";
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static string CurrentSchemaKey(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA schema_version;";
        return "catalog-schema-ready-v40:" + Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static bool HasCurrentSchema(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='catalog_migrations');";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) return false;
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key=$key);";
        cmd.Parameters.AddWithValue("$key", CurrentSchemaKey(connection));
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) return false;

        return HasRequiredSchema(connection);
    }

    private static bool HasRequiredSchema(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        // Never trust a ready marker alone when a restored or partially
        // migrated catalog lacks a required object.
        cmd.CommandText = """
            SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN (
                'face_folder_rules','face_policy_state','face_people',
                'face_person_tag_opt_out','face_ignored_people','face_generated_tags','face_manual_tags','face_analysis',
                'face_source_failures','face_observations',
                'face_vector_buckets','face_rejected_assignments','face_external_links',
                'face_named_reference_progress','face_named_similarity','scan_review_frontier','face_named_dirty_pairs','face_person_portraits','person_contact_data','automatic_file_package_progress','metadata_hash_verification','face_manual_analysis','face_explicit_reset_generation','face_manual_removals',
                'face_analysis_request','face_request_results','legacy_exif_audit_pending','derivation_assets','media_derivations','image_favorites','favorite_folders','favorite_folder_copies','pixel_hashes','virtual_folders','virtual_folder_images','virtual_folder_pending_images','scheduler_acceptance_sequence');
            """;
        cmd.Parameters.Clear();
        if(Convert.ToInt32(cmd.ExecuteScalar())!=37)return false;
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN ('ux_virtual_folders_siblings','ix_virtual_folder_images_image','ix_virtual_pending_path')";
        if(Convert.ToInt32(cmd.ExecuteScalar())!=3)return false;
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name IN ('virtual_pending_image_insert','virtual_pending_image_relocate')";
        if(Convert.ToInt32(cmd.ExecuteScalar())!=2)return false;
        cmd.CommandText = "SELECT (SELECT COUNT(*) FROM pragma_table_info('virtual_folder_pending_images') WHERE name IN ('folder_id','canonical_path','local_path','sha256'))=4";
        if(Convert.ToInt32(cmd.ExecuteScalar())==0)return false;
        cmd.CommandText = "SELECT (SELECT COUNT(*) FROM pragma_table_info('virtual_folders') WHERE name IN ('id','parent_id','name'))=3 AND (SELECT COUNT(*) FROM pragma_table_info('virtual_folder_images') WHERE name IN ('folder_id','image_id'))=2";
        if(Convert.ToInt32(cmd.ExecuteScalar())==0)return false;
        cmd.CommandText = """
            SELECT COUNT(*)=2 FROM pragma_table_info('pixel_hashes')
             WHERE (name='source_sha256' AND type='BLOB' AND "notnull"=1 AND pk=1)
                OR (name='pixel_sha256' AND type='BLOB' AND "notnull"=1 AND pk=0);
            """;
        if(Convert.ToInt32(cmd.ExecuteScalar())==0)return false;
        cmd.CommandText="SELECT COUNT(*)=2 FROM pragma_table_info('favorite_folders') WHERE name IN ('placement','custom_root');";
        if(Convert.ToInt32(cmd.ExecuteScalar())==0)return false;
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM pragma_table_info('photo_folders') WHERE name='is_raw_original' AND type='INTEGER' AND \"notnull\"=1);";
        if(Convert.ToInt32(cmd.ExecuteScalar())==0)return false;
        if(!MediaDerivationRepository.SchemaReady(connection))return false;
        if(!FaceVectorGrouping.RevisionSchemaReady(connection))return false;
        cmd.CommandText = """
            SELECT NOT EXISTS(SELECT 1 FROM sqlite_master WHERE
                (type='table' AND name IN ('metadata_hash_transition','face_reanalysis'))
                OR (type='trigger' AND name='face_mark_content_change'));
            """;
        if(Convert.ToInt32(cmd.ExecuteScalar())==0)return false;
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='index' AND name='idx_face_analysis_request_key' AND tbl_name='face_analysis_request');";
        if(Convert.ToInt32(cmd.ExecuteScalar())==0)return false;

        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE (type='table' AND name IN ('gallery_projection','gallery_projection_tiers')) OR (type='view' AND name='gallery_projection_source');";
        if(Convert.ToInt32(cmd.ExecuteScalar())!=3)return false;

        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM pragma_table_info('automatic_change_jobs') WHERE name='package_directory') AND EXISTS(SELECT 1 FROM sqlite_master WHERE type='index' AND name='idx_automatic_change_package' AND tbl_name='automatic_change_jobs');";
        if(Convert.ToInt32(cmd.ExecuteScalar())==0)return false;

        // These are the few non-schema invariants previously reseeded on
        // every launch. A restored/partially repaired catalog still gets
        // the complete initialization if any of them is missing.
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM browse_cache_settings WHERE id=1 AND instr(tiers_csv,',')=0
                    AND CAST(tiers_csv AS INTEGER) BETWEEN 48 AND 2048
                    AND tiers_csv=CAST(CAST(tiers_csv AS INTEGER) AS TEXT))
               AND (SELECT COUNT(*) FROM gallery_projection_tiers)=1
               AND EXISTS(SELECT 1 FROM gallery_projection_tiers p JOIN browse_cache_settings s
                    ON s.id=1 AND s.tiers_csv=CAST(p.tier AS TEXT))
               AND EXISTS(SELECT 1 FROM cache_maintenance WHERE id=1)
               AND EXISTS(SELECT 1 FROM scan_review_cycle WHERE id=1)
               AND EXISTS(SELECT 1 FROM catalog_check_sequence WHERE id=1)
               AND EXISTS(SELECT 1 FROM scheduler_acceptance_sequence WHERE id=1 AND last_value>=1000000000000)
               AND EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key='gallery-projection-v3')
               AND EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key='gallery-tag-identity-v1')
               AND EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key='alpha64-task-reset')
               AND EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key='inventory-attribute-policy-alpha142')
               AND EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key='alpha152-legacy-exif-audit')
               AND EXISTS(SELECT 1 FROM preview_cache_migrations WHERE name='psd-merged-thumbnail-v2')
               AND EXISTS(SELECT 1 FROM browse_cache_tracking b
                    JOIN browse_cache_settings s ON s.id=b.id AND s.tiers_csv=b.tiers_csv WHERE b.id=1)
               AND NOT EXISTS(SELECT 1 FROM monitored_folders m
                    WHERE NOT EXISTS(SELECT 1 FROM scheduler_sources s WHERE s.canonical_path=m.canonical_path));
            """;
        cmd.Parameters.Clear();
        return Convert.ToInt32(cmd.ExecuteScalar()) != 0;
    }

    // Historical EXIF repair is enrolled once, only for existing images.
    // New imports do not need a permanent GPS-specific startup audit.
    private static void UpgradeAutomaticOrigins(SqliteConnection connection)
    {
        EnsureColumn(connection,"automatic_change_jobs","origin_mask","INTEGER NOT NULL DEFAULT 1");
        using var tx=connection.BeginTransaction();
        using var cmd=connection.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            CREATE TABLE IF NOT EXISTS legacy_exif_audit_pending(
                root_id INTEGER PRIMARY KEY REFERENCES monitored_folders(id) ON DELETE CASCADE);
            INSERT OR IGNORE INTO catalog_migrations(migration_key) VALUES('alpha152-legacy-exif-audit');
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText="SELECT changes()";
        if(Convert.ToInt32(cmd.ExecuteScalar())!=0)
        {
            cmd.CommandText="INSERT OR IGNORE INTO legacy_exif_audit_pending(root_id) SELECT DISTINCT folder_id FROM images";
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // Old receipts cannot prove that a directory was inventoried under the
    // new inclusion policy. Keep all image IDs/cache/metadata and all accepted
    // job identities. Only reset traversal evidence, once per catalog.
    private static void UpgradeInventoryAttributePolicy(SqliteConnection connection)
    {
        using var tx=connection.BeginTransaction();
        using var cmd=connection.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="INSERT OR IGNORE INTO catalog_migrations(migration_key) VALUES('inventory-attribute-policy-alpha142')";
        if(cmd.ExecuteNonQuery()==0){tx.Commit();return;}
        cmd.CommandText="""
            DELETE FROM initial_scan_directories;
            DELETE FROM initial_scan_file_cursors;
            DELETE FROM scan_directory_first_pass;
            DELETE FROM scan_directory_verified;
            DELETE FROM scan_import_frontier;
            DELETE FROM scan_resume_directories;
            UPDATE scan_resume_jobs SET checked_count=0;
            DELETE FROM scan_review_frontier;
            UPDATE scan_root_review SET retry_after_utc=NULL,completed_cycle=0;
            UPDATE monitored_folders SET initial_scan_pending=1
            WHERE initial_scan_pending=0 AND initial_scan_deleted=0
              AND NOT EXISTS(SELECT 1 FROM images WHERE folder_id=monitored_folders.id);
            """;
        cmd.ExecuteNonQuery();tx.Commit();
    }

    // One-time, transactional task reset authorized for the Alpha.64 upgrade.
    // Never touch original files, source generations, indexed images,
    // thumbnails, exclusion rules or directory-owned import receipts.
    private static void ResetAlpha64TaskState(SqliteConnection connection)
    {
        using var tx = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS catalog_migrations (
                migration_key TEXT PRIMARY KEY);
            INSERT OR IGNORE INTO catalog_migrations(migration_key)
                VALUES ('alpha64-task-reset');
            """;
        // INSERT is the last statement, but determine its effect explicitly.
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT changes();";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
        {
            tx.Commit();
            return;
        }

        // Cancel all old jobs, but retain unconfirmed tag intents as parked
        // write failures. They must not be auto-drained into a new package.
        cmd.CommandText = """
            INSERT INTO original_write_failures
                (kind,image_id,package_key,file_path,attempts,last_error,last_attempt_utc,resolved)
            SELECT DISTINCT 'tags',p.image_id,'tags:alpha64-reset:' || p.image_id,
                i.local_path,3,'Alpha.64: bisheriger Auftrag zurückgesetzt.',
                strftime('%Y-%m-%dT%H:%M:%fZ','now'),0
            FROM pending_tag_edits p JOIN images i ON i.id=p.image_id
            WHERE 1=1
            ON CONFLICT(kind,image_id) DO UPDATE SET attempts=MAX(attempts,3),resolved=0;
            DELETE FROM automatic_change_jobs;
            DELETE FROM automatic_file_package_progress;
            DELETE FROM scan_resume_jobs;
            UPDATE monitored_folders SET initial_scan_paused=0,
                initial_scan_deleted=CASE WHEN initial_scan_pending=1 THEN 1 ELSE 0 END,
                initial_scan_queue_order=0;
            UPDATE scan_root_review SET requested_priority=4,retry_after_utc=NULL,queue_order=0;
            """;
        cmd.ExecuteNonQuery();

        // These two tables are created lazily by the scheduler, so a fresh
        // database may not have either one yet. The transaction includes the
        // migration marker and all changes: crash/retry cannot split them.
        foreach (var table in new[] { "scheduler_packages", "scheduler_task_order" })
        {
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=$table);";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$table", table);
            if (Convert.ToInt32(cmd.ExecuteScalar()) != 0)
            {
                cmd.Parameters.Clear();
                cmd.CommandText = "DELETE FROM " + table + ";";
                cmd.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    private static void EnsureColumn(
        SqliteConnection connection,
        string tableName,
        string columnName,
        string columnDefinition)
    {
        if (ColumnExists(connection, tableName, columnName))
        {
            return;
        }

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinition};";
        alter.ExecuteNonQuery();
    }

    private static void RemoveLegacyRelativePath(
        SqliteConnection connection,
        string tableName)
    {
        if (!ColumnExists(connection, tableName, "relative_path"))
        {
            return;
        }

        if (string.Equals(tableName, "images", StringComparison.OrdinalIgnoreCase))
        {
            using var dropIndex = connection.CreateCommand();
            dropIndex.CommandText = "DROP INDEX IF EXISTS idx_images_folder_relative;";
            dropIndex.ExecuteNonQuery();
        }

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {tableName} DROP COLUMN relative_path;";
        alter.ExecuteNonQuery();
    }

    private static bool ColumnExists(
        SqliteConnection connection,
        string tableName,
        string columnName)
    {
        using var info = connection.CreateCommand();
        info.CommandText = $"PRAGMA table_info({tableName});";

        using var reader = info.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(
                reader.GetString(1),
                columnName,
                StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}


