using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PCasa.App.Data;

namespace PCasa.App.Services;

// One durable scheduler ledger. It stores data, not serialised delegates.
// Business steps are reconstructed by registered, versioned package factories.
public sealed record DurablePackageRecord(
    string Key, string Type, string Payload, SchedulerPriority Priority,
    SchedulerWorkKind WorkKind, long Sequence, int CompletedSteps,
    string State, string? Error)
{
    public long QueueOrder { get; init; }
    public string? RetryAfterUtc { get; init; }

    public SchedulerPriority ExecutionPriority => PriorityAt(Type, Priority, CompletedSteps);

    // Manual edits retain their acceptance rank through original-file
    // publication. Only automatic recovery/propagation remains background.
    public static SchedulerPriority PriorityAt(string type, SchedulerPriority accepted, int completed)
        => accepted == SchedulerPriority.ManualAction &&
           (type is "tag-recovery-v1" or "tag-recovery-v2")
            ? SchedulerPriority.Background : accepted;

    // Tag edit step zero is a short revision-checked local transaction.
    // The existing local-decision admission is safe here; original writes
    // MUST return to the exclusive catalog lane at the durable checkpoint.
    public SchedulerWorkKind ExecutionWorkKind => WorkKindAt(Type, WorkKind, CompletedSteps);
    public static SchedulerWorkKind WorkKindAt(string type, SchedulerWorkKind accepted, int completed)
        => (type is "tag-edit-v1" or "tag-edit-v2") && completed==0
            ? SchedulerWorkKind.LocalFaceDecision : accepted;
}

// GUIDs identify accepted lifetimes, not the semantic scope of a scan.
internal sealed record ManualFolderScanScope(long RootId,string Directory,bool AcknowledgeTargetedPending)
{
    internal const string RecipeType="manual-folder-scan-v1";
    // A recursive scan only covers descendants owned by the SAME monitored
    // root. Never subsume a nested independent root or a different ack duty.
    internal bool Covers(ManualFolderScanScope other) =>
        RootId==other.RootId &&
        FolderExclusionRules.IsAtOrBelow(other.Directory,Directory) &&
        (!other.AcknowledgeTargetedPending || AcknowledgeTargetedPending);
    internal static ManualFolderScanScope? Read(string payload)
    {
        try
        {
            using var json=JsonDocument.Parse(payload);
            var recipe=json.RootElement;
            if(!recipe.TryGetProperty("Directory",out var path)||path.ValueKind!=JsonValueKind.String||
                path.GetString() is not {Length:>0} directory||!Path.IsPathFullyQualified(directory)||
                !recipe.TryGetProperty("MonitoredRootId",out var root)||root.ValueKind!=JsonValueKind.Number||
                !root.TryGetInt64(out var rootId)||rootId<=0||
                recipe.TryGetProperty("RequirePendingInitialImport",out var initial)&&initial.ValueKind==JsonValueKind.True)
                return null;
            return new(rootId,FolderExclusionRules.Normalize(directory).ToUpperInvariant(),
                recipe.TryGetProperty("AcknowledgeTargetedPending",out var ack)&&ack.ValueKind==JsonValueKind.True);
        }
        catch(Exception ex) when(ex is JsonException or ArgumentException or NotSupportedException or InvalidOperationException)
        {return null;}
    }
}

public sealed class DurablePackageJournal
{
    private readonly LocalDatabase _database;

    // Initialization belongs to database/scheduler startup, not to the
    // many short-lived journal readers. Weak ownership also permits a new
    // database instance after a restore to initialize its own schema.
    private sealed class SchemaState { public bool Ready; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LocalDatabase,SchemaState>
        SchemaStates=new();

    public DurablePackageJournal(LocalDatabase database)
    {
        _database=database;
        var state=SchemaStates.GetValue(database,_=>new SchemaState());
        lock(state)
        {
            if(state.Ready)return;
            InitializeSchema();
            state.Ready=true;
        }
    }

    private DurablePackageJournal(LocalDatabase database,bool existing)
        =>_database=database;

    public static DurablePackageJournal OpenExisting(LocalDatabase database)
        =>new(database,true);

    // One WAL read, with no DDL, migrations or state writes on the dispatcher.
    public bool HasPendingExternalWrites()
    {
        using var db=_database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT EXISTS(SELECT 1 FROM scheduler_packages
              WHERE state IN ('queued','running','deferred','paused')
                AND package_type IN ('external-commit-v1','external-batch-commit-v1'));
            """;
        return Convert.ToInt32(cmd.ExecuteScalar())!=0;
    }

    // Independent RAW publications own private job directories and never
    // reserve the interactive flat exchange root. Shared legacy receipts
    // still fence reuse of that root until their data is safe.
    public bool HasSharedExternalWrites()
    {
        using var db=_database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT EXISTS(SELECT 1 FROM scheduler_packages
              WHERE state IN ('queued','running','deferred','paused')
                AND package_type IN ('external-commit-v1','external-batch-commit-v1')
                -- Single-image step zero publishes the file and releases
                -- its exchange manifest. Step one only indexes the target.
                AND NOT (package_type='external-commit-v1' AND
                  (completed_steps>0 OR CASE WHEN json_valid(payload_json)
                    THEN COALESCE(json_extract(payload_json,'$.IndependentWorkspace'),0)
                    ELSE 0 END=1))
                AND NOT (package_type='external-batch-commit-v1'
                  AND CASE WHEN json_valid(payload_json)
                    THEN COALESCE(json_extract(payload_json,'$.IndependentWorkspace'),0)
                    ELSE 0 END=1));
            """;
        return Convert.ToInt32(cmd.ExecuteScalar())!=0;
    }

    private void InitializeSchema()
    {
        using var admission=_database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS scheduler_packages (
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                package_key TEXT NOT NULL UNIQUE,
                package_type TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                priority INTEGER NOT NULL,
                work_kind INTEGER NOT NULL,
                completed_steps INTEGER NOT NULL DEFAULT 0,
                state TEXT NOT NULL DEFAULT 'queued',
                error TEXT,
                retry_attempts INTEGER NOT NULL DEFAULT 0,
                retry_after_utc TEXT,
                updated_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_scheduler_packages_active
                ON scheduler_packages(state, priority, sequence);
            """;
        cmd.ExecuteNonQuery();
        // Older PCasa installations already have scheduler_packages. Migrate
        // its durable ledger in place; do not rebuild or discard pending work.
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var schema = db.CreateCommand())
        {
            schema.CommandText = "PRAGMA table_info(scheduler_packages);";
            using var reader = schema.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(1));
        }
        if (!columns.Contains("retry_attempts"))
        {
            using var add = db.CreateCommand();
            add.CommandText = "ALTER TABLE scheduler_packages ADD COLUMN retry_attempts INTEGER NOT NULL DEFAULT 0;";
            add.ExecuteNonQuery();
        }
        if (!columns.Contains("retry_after_utc"))
        {
            using var add = db.CreateCommand();
            add.CommandText = "ALTER TABLE scheduler_packages ADD COLUMN retry_after_utc TEXT;";
            add.ExecuteNonQuery();
        }
        // Legacy LIFO for P0, FIFO for other work. From now on these ranks
        // are the persisted ordering authority, not a separate UI list.
        if (!columns.Contains("queue_order"))
        {
            using var add = db.CreateCommand();
            add.CommandText = "ALTER TABLE scheduler_packages ADD COLUMN queue_order INTEGER;";
            add.ExecuteNonQuery();
        }
        using (var migrate = db.CreateCommand())
        {
            migrate.CommandText = """
                UPDATE scheduler_packages
                   SET queue_order=CASE WHEN priority=0 THEN -sequence ELSE sequence END
                 WHERE queue_order IS NULL;
                CREATE INDEX IF NOT EXISTS idx_scheduler_packages_order
                ON scheduler_packages(priority,work_kind,queue_order);
                """;
            migrate.ExecuteNonQuery();
        }
        // Upgrade in-flight Alpha.33 databases: old image edits already parked
        // with a retry timestamp must NOT keep retrying after this version
        // starts. Legacy external access-denied failures also wait for an
        // explicit retry; retain the exact recipe, result and cursor.
        using (var park = db.CreateCommand())
        {
            park.CommandText = """
                UPDATE scheduler_packages
                   SET retry_after_utc=NULL
                 WHERE state='deferred' AND (package_type='image-edit-v1' OR
                    (package_type IN ('external-commit-v1','external-batch-commit-v1')
                     AND error='Access to the path is denied.'));
                """;
            park.ExecuteNonQuery();
        }
    }

    // Only scans have a durable execution lifetime. An image, tag, GPS,
    // transfer or other file mutation must never reappear as a runnable job
    // after the PCasa process has ended. Keep its history and last error;
    // do NOT delete the DB record or imply that a partial file write finished.
    // Existing persisted numeric 0/3/4 values remain compatible with
    // older libraries. Only legacy intermediate user ranks are migrated.
    public void NormalizeLegacyJobPriorities()
    {
        using var admission=_database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE scheduler_packages
               SET priority=0,
                   queue_order=CASE WHEN queue_order<0 THEN queue_order ELSE -sequence END
             WHERE priority IN (1,2)
               AND package_type<>'face-regroup-v1'
               AND state IN ('queued','running','deferred','paused');
            """;
        cmd.ExecuteNonQuery();
    }

    public DurablePackageRecord Put(string key, string type, string payload,
        SchedulerPriority priority, SchedulerWorkKind workKind)
    {
        using var admission=_database.EnterCatalogWrite(manual:priority==SchedulerPriority.ManualAction);
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var result=PutInTransaction(db,tx,key,type,payload,priority,workKind);
        tx.Commit();
        return result;
    }

    // Register the exact same durable recipe in the face/tag transaction.
    // A restart between local commit and live scheduler admission can replay it.
    internal static DurablePackageRecord PutInTransaction(SqliteConnection db,SqliteTransaction tx,
        string key,string type,string payload,SchedulerPriority priority,SchedulerWorkKind workKind)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO scheduler_packages
                (package_key,package_type,payload_json,priority,work_kind,updated_utc)
            VALUES ($key,$type,$payload,$priority,$kind,$now)
            ON CONFLICT(package_key) DO NOTHING;
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$type", type);
        cmd.Parameters.AddWithValue("$payload", payload);
        cmd.Parameters.AddWithValue("$priority", (int)priority);
        cmd.Parameters.AddWithValue("$kind", (int)workKind);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        var inserted = cmd.ExecuteNonQuery() != 0;
        var acceptance = inserted && priority == SchedulerPriority.ManualAction
            ? LocalDatabase.NextSchedulerAcceptanceSequence(db, tx) : 0L;
        using (var rank = db.CreateCommand())
        {
            rank.Transaction = tx;
            rank.CommandText = """
                UPDATE scheduler_packages
                   SET queue_order=CASE WHEN priority=0
                       THEN CASE WHEN $accepted>0 THEN -$accepted ELSE -sequence END
                       ELSE sequence END
                 WHERE package_key=$key AND queue_order IS NULL;
                """;
            rank.Parameters.AddWithValue("$accepted", acceptance);
            rank.Parameters.AddWithValue("$key", key);
            rank.ExecuteNonQuery();
        }
        using var lookup = db.CreateCommand();
        lookup.Transaction = tx;
        lookup.CommandText = """
            SELECT sequence,priority,work_kind,completed_steps,state,error,
                   package_type,payload_json,COALESCE(queue_order,CASE WHEN priority=0 THEN -sequence ELSE sequence END)
              FROM scheduler_packages WHERE package_key=$key;
            """;
        lookup.Parameters.AddWithValue("$key", key);
        using var reader = lookup.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Paketjournal konnte nicht erstellt werden.");
        // An existing key may only refer to the identical immutable recipe.
        // Never attach a new caller to a different payload or silently change
        // its priority; doing so could replay destructive steps on wrong files.
        if (!string.Equals(reader.GetString(6), type, StringComparison.Ordinal) ||
            !string.Equals(reader.GetString(7), payload, StringComparison.Ordinal) ||
            reader.GetInt32(1) != (int)priority ||
            reader.GetInt32(2) != (int)workKind)
            throw new InvalidOperationException(
                "Paketidentität kollidiert mit einem anderen unveränderlichen Auftrag: " + key);
        var result = new DurablePackageRecord(key, reader.GetString(6), reader.GetString(7),
            (SchedulerPriority)reader.GetInt32(1), (SchedulerWorkKind)reader.GetInt32(2),
            reader.GetInt64(0), reader.GetInt32(3), reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5))
        { QueueOrder = reader.GetInt64(8) };
        reader.Close();
        return result;
    }

    // Reuse a current ancestor recursive scan for a covered child request.
    // Watcher revisions and independent monitored roots retain their duties.
    internal DurablePackageRecord? FindPendingManualFolderScan(ManualFolderScanScope scope)
    {
        using var db=_database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT p.package_key,p.package_type,p.payload_json,p.priority,p.work_kind,
                   p.sequence,p.completed_steps,p.state,p.error,
                   COALESCE(p.queue_order,CASE WHEN p.priority=0 THEN -p.sequence ELSE p.sequence END),p.retry_after_utc
              FROM scheduler_packages p
              JOIN monitored_folders m ON m.id=$root
              JOIN scheduler_sources s ON s.canonical_path=m.canonical_path AND s.desired_present=1
              LEFT JOIN scan_resume_jobs j ON j.scan_key=p.package_key
             WHERE p.package_type=$type AND p.state IN ('queued','running','deferred','paused')
               AND (j.scan_key IS NULL OR (j.monitored_folder_id=m.id AND j.source_generation=s.generation))
             ORDER BY CASE WHEN j.scan_key IS NOT NULL AND j.receipt_version=1 THEN 0 ELSE 1 END,
                      j.scan_epoch DESC,j.checked_count DESC,p.sequence DESC;
            """;
        cmd.Parameters.AddWithValue("$root",scope.RootId);
        cmd.Parameters.AddWithValue("$type",ManualFolderScanScope.RecipeType);
        using var rows=cmd.ExecuteReader();
        while(rows.Read())
        {
            var payload=rows.GetString(2);
            if(ManualFolderScanScope.Read(payload) is not { } candidate || !candidate.Covers(scope))continue;
            return new DurablePackageRecord(rows.GetString(0),rows.GetString(1),payload,
                (SchedulerPriority)rows.GetInt32(3),(SchedulerWorkKind)rows.GetInt32(4),
                rows.GetInt64(5),rows.GetInt32(6),rows.GetString(7),rows.IsDBNull(8)?null:rows.GetString(8))
            {QueueOrder=rows.GetInt64(9),RetryAfterUtc=rows.IsDBNull(10)?null:rows.GetString(10)};
        }
        return null;
    }

    internal IReadOnlyList<string> EarlierCoveredManualScans(string parentKey,long rootId,string directory,bool acknowledge)
    {
        var scope=new ManualFolderScanScope(rootId,FolderExclusionRules.Normalize(directory),acknowledge);
        using var db=_database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT p.package_key,p.payload_json FROM scheduler_packages p
            JOIN scheduler_packages parent ON parent.package_key=$parent
            JOIN monitored_folders m ON m.id=$root
            JOIN scheduler_sources s ON s.canonical_path=m.canonical_path AND s.desired_present=1
            LEFT JOIN scan_resume_jobs j ON j.scan_key=p.package_key
            WHERE p.package_type=$type AND p.sequence<parent.sequence
              AND p.state IN ('queued','running','deferred')
              AND (j.scan_key IS NULL OR (j.monitored_folder_id=m.id AND j.source_generation=s.generation));
            """;
        cmd.Parameters.AddWithValue("$parent",parentKey);
        cmd.Parameters.AddWithValue("$root",rootId);
        cmd.Parameters.AddWithValue("$type",ManualFolderScanScope.RecipeType);
        var result=new List<string>();
        using var rows=cmd.ExecuteReader();
        while(rows.Read())
            if(ManualFolderScanScope.Read(rows.GetString(1)) is { } candidate&&scope.Covers(candidate))
                result.Add(rows.GetString(0));
        return result;
    }

    // Startup only: no worker can own these receipts yet. Retain the
    // newest valid verified traversal and its key. Never merge filename
    // frontiers across epochs. Already committed images remain untouched.
    internal int ConsolidateDuplicateManualScans()
    {
        using var admission=_database.EnterCatalogWrite(manual:true);
        using var db=_database.OpenConnection();
        using var tx=db.BeginTransaction();
        var candidates=new List<(string Key,ManualFolderScanScope Scope,long Sequence,
            long? Epoch,int Checked,bool Valid,bool HasReceipt,long Order,bool Verified)>();
        using(var query=db.CreateCommand())
        {
            query.Transaction=tx;
            query.CommandText="""
                SELECT p.package_key,p.payload_json,p.sequence,j.scan_epoch,
                       COALESCE(j.checked_count,0),
                       CASE WHEN j.scan_key IS NULL THEN 1
                            WHEN j.monitored_folder_id=m.id AND j.source_generation=s.generation THEN 1 ELSE 0 END,
                       j.scan_key,COALESCE(NULLIF(o.dispatch_order,9223372036854775807),p.queue_order,-p.sequence),
                       COALESCE(j.receipt_version,0)
                  FROM scheduler_packages p
                  JOIN monitored_folders m ON m.id=CASE WHEN json_valid(p.payload_json)
                      THEN json_extract(p.payload_json,'$.MonitoredRootId') END
                  JOIN scheduler_sources s ON s.canonical_path=m.canonical_path AND s.desired_present=1
                  LEFT JOIN scan_resume_jobs j ON j.scan_key=p.package_key
                  LEFT JOIN scheduler_task_order o ON o.task_key=p.package_key
                 WHERE p.package_type=$type AND p.state IN ('queued','running','deferred','paused');
                """;
            query.Parameters.AddWithValue("$type",ManualFolderScanScope.RecipeType);
            using var rows=query.ExecuteReader();
            while(rows.Read())
                if(ManualFolderScanScope.Read(rows.GetString(1)) is { } scope)
                    candidates.Add((rows.GetString(0),scope,rows.GetInt64(2),
                        rows.IsDBNull(3)?null:rows.GetInt64(3),rows.GetInt32(4),
                        rows.GetInt32(5)!=0,!rows.IsDBNull(6),rows.GetInt64(7),rows.GetInt32(8)==1));
        }
        int count=0;
        foreach(var group in candidates.GroupBy(item=>item.Scope).Where(group=>group.Count()>1))
        {
            var valid=group.Where(item=>item.Valid)
                .OrderByDescending(item=>item.Verified)
                .ThenByDescending(item=>item.HasReceipt)
                .ThenByDescending(item=>item.Epoch)
                .ThenByDescending(item=>item.Checked)
                .ThenByDescending(item=>item.Sequence).ToArray();
            if(valid.Length==0)continue;
            var winner=valid[0];
            foreach(var duplicate in group.Where(item=>item.Key!=winner.Key))
            {
                using var discard=db.CreateCommand();
                discard.Transaction=tx;
                discard.CommandText="""
                    UPDATE scheduler_packages SET state='canceled',retry_after_utc=NULL,
                        error=$reason,updated_utc=$now
                    WHERE package_key=$key AND state IN ('queued','running','deferred','paused');
                    DELETE FROM scan_resume_jobs WHERE scan_key=$key;
                    DELETE FROM scheduler_task_order WHERE task_key=$key;
                    """;
                discard.Parameters.AddWithValue("$key",duplicate.Key);
                discard.Parameters.AddWithValue("$reason","Duplicate complete scan; retained "+winner.Key);
                discard.Parameters.AddWithValue("$now",DateTime.UtcNow.ToString("O"));
                discard.ExecuteNonQuery();
                count++;
            }
            using var rank=db.CreateCommand();
            rank.Transaction=tx;
            rank.CommandText="""
                UPDATE scheduler_packages SET queue_order=MIN(COALESCE(queue_order,$rank),$rank)
                 WHERE package_key=$key;
                UPDATE scheduler_task_order SET dispatch_order=MIN(dispatch_order,$rank)
                 WHERE task_key=$key;
                """;
            rank.Parameters.AddWithValue("$key",winner.Key);
            rank.Parameters.AddWithValue("$rank",group.Min(item=>item.Order));
            rank.ExecuteNonQuery();
        }
        tx.Commit();
        if(count>0)PCasaDiagnostics.WriteMessage("Scheduler.ManualScanConsolidation",$"Retired={count}");
        return count;
    }

    // Chronological dependencies between the three explicitly path-based
    // image mutation recipes. A shared path is not a new job or a lock held
    // while waiting. Query only earlier unresolved recipes of these types;
    // user reorder/LIFO must not invert their file-state prerequisites.
    public string? EarlierImageFileOperation(string key,params string[] paths)
    {
        var normalized=paths.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var db=_database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT p.package_key,p.package_type,p.payload_json,p.completed_steps
            FROM scheduler_packages p JOIN scheduler_packages self ON self.package_key=$key
            WHERE p.sequence<self.sequence
              AND p.state IN ('queued','running','deferred','paused')
              AND p.package_type IN ('image-edit-v1','image-edit-v2','image-rename-v1','gallery-delete-v1','explicit-exif-dates-v1','info-batch-edit-v1')
            ORDER BY p.sequence;
            """;
        cmd.Parameters.AddWithValue("$key",key);
        using var reader=cmd.ExecuteReader();
        while(reader.Read())
        {
            using var json=JsonDocument.Parse(reader.GetString(2));
            bool Matches(JsonElement element,string property)
                =>element.TryGetProperty(property,out var value)&&value.ValueKind==JsonValueKind.String&&
                    value.GetString() is { Length:>0 } path&&normalized.Contains(Path.GetFullPath(path));
            if(reader.GetString(1)=="gallery-delete-v1")
            {
                if(json.RootElement.EnumerateArray().Skip(reader.GetInt32(3)).Any(item=>Matches(item,"Path")))
                    return reader.GetString(0);
            }
            else if(reader.GetString(1)=="info-batch-edit-v1")
            {
                if(json.RootElement.TryGetProperty("Items",out var items)&&
                   items.EnumerateArray().Skip(reader.GetInt32(3)).Any(item=>Matches(item,"Path")||Matches(item,"Destination")||Matches(item,"IntermediatePath")))
                    return reader.GetString(0);
            }
            else if(Matches(json.RootElement,"Path")||Matches(json.RootElement,"CopyPath")||
                Matches(json.RootElement,"Destination"))
                return reader.GetString(0);
        }
        return null;
    }

    // Older v2 saves with a terminal error were wrongly left deferred.
    // Only retire known pre-publication failures. A candidate receipt or
    // completed step may already represent published pixels: keep that
    // recovery intent, never discard it by guessing from the error string.
    // A terminal image save is not a deferred job. Retain the audit
    // record, but never retire a possible publication receipt/cursor.
    internal static bool IsImagePublication(string type)=>type is
        "image-edit-v1" or "image-edit-v2" or "image-crop-v1" or
        "undo-restore-v1" or "undo-restore-v2" or "external-commit-v1" or "external-batch-commit-v1";

    internal static bool CanRetireImageFailure(DurablePackageRecord record,int completed)
    {
        if(!IsImagePublication(record.Type)||completed!=0)return false;
        try
        {
            using var doc=JsonDocument.Parse(record.Payload);
            var root=doc.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)return false;
            static bool Has(JsonElement obj,string name)=>obj.TryGetProperty(name,out var v)&&
                v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)&&
                (v.ValueKind!=JsonValueKind.String||!string.IsNullOrEmpty(v.GetString()));
            if(Has(root,"CandidateHash")||root.TryGetProperty("Fingerprint",out var fp)&&
                fp.ValueKind==JsonValueKind.Object&&Has(fp,"CandidateHash"))return false;
            if(root.TryGetProperty("Prepared",out var prepared)&&prepared.ValueKind==JsonValueKind.Array&&
                prepared.EnumerateArray().Any(item=>item.ValueKind==JsonValueKind.Object&&Has(item,"Hash")))return false;
            return true;
        }
        catch(JsonException){return record.Type is "image-edit-v1" or "image-edit-v2";}
    }

    internal void RetireLegacyFailedImageSaves()
    {
        foreach(var row in Pending().Where(row=>row.State=="deferred"&&row.RetryAfterUtc is null&&row.Error is not null))
        {
            // Previous v1 formats do not reliably expose a publication receipt.
            if(row.Type is not ("image-edit-v2" or "undo-restore-v2" or "external-commit-v1" or "external-batch-commit-v1")||
                !CanRetireImageFailure(row,row.CompletedSteps))continue;
            SetState(row.Key,"failed",row.CompletedSteps,row.Error);
            PCasaDiagnostics.WriteMessage("Scheduler.LegacyImageSaveFailure","Retired pre-publication failed image save: "+row.Key);
        }
    }

    public IReadOnlyList<DurablePackageRecord> Pending()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT package_key,package_type,payload_json,priority,work_kind,
                   sequence,completed_steps,state,error,COALESCE(queue_order,CASE WHEN priority=0 THEN -sequence ELSE sequence END),retry_after_utc
              FROM scheduler_packages WHERE state IN ('queued','running','deferred','paused')
             ORDER BY priority ASC, queue_order ASC, sequence ASC;
            """;
        using var reader = cmd.ExecuteReader();
        var results = new List<DurablePackageRecord>();
        while (reader.Read())
            results.Add(new DurablePackageRecord(reader.GetString(0),
                reader.GetString(1), reader.GetString(2),
                (SchedulerPriority)reader.GetInt32(3),
                (SchedulerWorkKind)reader.GetInt32(4), reader.GetInt64(5),
                reader.GetInt32(6), reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8))
                { QueueOrder = reader.GetInt64(9), RetryAfterUtc = reader.IsDBNull(10) ? null : reader.GetString(10) });
        return results;
    }

    public string? FaceReviewRequestState(string key)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT state FROM scheduler_packages WHERE package_key=$key AND package_type='face-analysis-v1'";
        cmd.Parameters.AddWithValue("$key",key);
        return cmd.ExecuteScalar() as string;
    }

    // The image-analysis phase can finish before the recipe's global
    // regrouping and suggestion follow-up. Every exact result receipt,
    // including zero faces, is committed with its own image observations.
    // A canceled/failed/missing request never authorizes automatic closure.
    public (string? State,bool ExactOwnership,bool AnalysisFinished) FaceReviewCompletion(string key)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT q.state,COALESCE(json_extract(q.payload_json,'$.OwnedResults'),0),
                CASE WHEN q.state='completed' THEN 1
                     WHEN q.state IN ('queued','running','deferred','paused')
                      AND COALESCE(json_extract(q.payload_json,'$.OwnedResults'),0)=1
                      AND json_array_length(q.payload_json,'$.Images')>0
                      AND NOT EXISTS(
                        SELECT 1 FROM json_each(q.payload_json,'$.Images') s
                        WHERE NOT EXISTS(
                            SELECT 1 FROM face_request_results r
                            JOIN face_analysis_request o ON o.image_id=r.image_id
                              AND o.package_key=r.package_key
                            JOIN face_analysis a ON a.image_id=r.image_id
                            WHERE r.package_key=q.package_key AND r.image_id=s.value
                              AND o.requested_utc=json_extract(q.payload_json,'$.RequestedUtc')
                        )
                      ) THEN 1 ELSE 0 END
            FROM scheduler_packages q
            WHERE q.package_key=$key AND q.package_type='face-analysis-v1'
            """;
        cmd.Parameters.AddWithValue("$key",key);
        using var row=cmd.ExecuteReader();
        return row.Read()?(row.GetString(0),row.GetBoolean(1),row.GetBoolean(2)):(null,false,false);
    }

    public sealed record FaceReviewCounts(int Images,int RemainingImages,int Faces,int OpenFaces,bool Legacy);

    public bool FaceReviewRequestUsesExactOwnership(string key)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT COALESCE(json_extract(payload_json,'$.OwnedResults'),0) FROM scheduler_packages WHERE package_key=$key AND package_type='face-analysis-v1'";
        cmd.Parameters.AddWithValue("$key",key);
        return Convert.ToInt32(cmd.ExecuteScalar())!=0;
    }

    public (int Analyzed,int OpenFaces) FaceReviewRequestCounts(string key)
    {
        var c=FaceReviewRequestDetails(key);
        return (c.Images-c.RemainingImages,c.OpenFaces);
    }

    public FaceReviewCounts FaceReviewRequestDetails(string key)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            WITH scope AS (
                SELECT j.value AS image_id,q.state,json_extract(q.payload_json,'$.RequestedUtc') AS requested,
                       COALESCE(json_extract(q.payload_json,'$.OwnedResults'),0) AS exact
                FROM scheduler_packages q JOIN json_each(q.payload_json,'$.Images') j
                WHERE q.package_key=$key AND q.package_type='face-analysis-v1'
            ), current_scope AS (
                SELECT a.image_id,o.package_key FROM scope s JOIN face_analysis a ON a.image_id=s.image_id
                LEFT JOIN face_analysis_request o ON o.image_id=a.image_id
                WHERE (o.package_key=$key OR (s.exact=0 AND o.image_id IS NULL AND a.completed_utc>=s.requested))
            )
            SELECT (SELECT COUNT(*) FROM scope),
                   (SELECT COUNT(*) FROM scope s JOIN images i ON i.id=s.image_id
                    WHERE s.state!='completed' AND i.import_error IS NULL
                    AND NOT EXISTS(SELECT 1 FROM face_manual_removals m WHERE m.image_id=s.image_id AND m.removed_utc>=s.requested)
                    AND NOT EXISTS(SELECT 1 FROM face_analysis a LEFT JOIN face_analysis_request o ON o.image_id=a.image_id
                        WHERE a.image_id=s.image_id AND COALESCE(o.requested_utc,a.completed_utc)>=s.requested)),
                   COALESCE((SELECT SUM(detected_count) FROM face_request_results WHERE package_key=$key),0)+
                     (SELECT COUNT(*) FROM current_scope c JOIN face_observations f ON f.image_id=c.image_id WHERE c.package_key IS NULL),
                   (SELECT COUNT(*) FROM current_scope c JOIN face_observations f ON f.image_id=c.image_id
                    LEFT JOIN face_people p ON p.id=f.person_id
                    WHERE f.assignment_state!=3 AND (f.assignment_state=0 OR (p.id IS NOT NULL AND p.tag_key IS NULL))
                      AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=f.person_id)),
                   COALESCE((SELECT MIN(exact) FROM scope),0)=0;
            """;
        cmd.Parameters.AddWithValue("$key",key);
        using var rows=cmd.ExecuteReader();
        return rows.Read()?new(rows.GetInt32(0),rows.GetInt32(1),rows.GetInt32(2),rows.GetInt32(3),rows.GetBoolean(4)):
            new(0,0,0,0,false);
    }

    // The menu is a projection of the SAME journal, never a second task.
    // Legacy timestamps do not prove ownership; they only permit reading
    // unowned historical observations, never destructive cleanup of them.
    public IReadOnlyList<DurablePackageRecord> OpenFaceReviewRequests()
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            WITH requests AS (
                SELECT * FROM scheduler_packages
                WHERE package_type='face-analysis-v1'
                  AND state IN ('queued','running','deferred','paused','completed')
                  AND json_type(CASE WHEN json_valid(payload_json) THEN payload_json ELSE '{}' END,'$.Images')='array'
                  AND json_extract(CASE WHEN json_valid(payload_json) THEN payload_json ELSE '{}' END,'$.RequestedUtc') IS NOT NULL
            )
            SELECT package_key,package_type,payload_json,priority,work_kind,
                   sequence,completed_steps,state,error,COALESCE(queue_order,CASE WHEN priority=0 THEN -sequence ELSE sequence END)
            FROM requests q
            WHERE state!='completed' OR COALESCE(json_extract(q.payload_json,'$.KeepUntilDeleted'),0)=1 OR EXISTS(
                SELECT 1 FROM json_each(q.payload_json,'$.Images') j
                JOIN face_analysis a ON a.image_id=j.value
                LEFT JOIN face_analysis_request o ON o.image_id=a.image_id
                JOIN face_observations f ON f.image_id=a.image_id
                LEFT JOIN face_people p ON p.id=f.person_id
                WHERE (o.package_key=q.package_key OR
                    (COALESCE(json_extract(q.payload_json,'$.OwnedResults'),0)=0 AND o.image_id IS NULL
                     AND a.completed_utc>=json_extract(q.payload_json,'$.RequestedUtc')))
                  AND f.assignment_state!=3 AND (f.assignment_state=0 OR (p.id IS NOT NULL AND p.tag_key IS NULL))
                  AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=f.person_id))
            ORDER BY CASE WHEN state='completed' THEN 1 ELSE 0 END,
                     CASE WHEN state='completed' THEN -sequence ELSE COALESCE(queue_order,-sequence) END,sequence;
            """;
        using var reader=cmd.ExecuteReader();
        var rows=new List<DurablePackageRecord>();
        while(reader.Read())
            rows.Add(new DurablePackageRecord(reader.GetString(0),reader.GetString(1),reader.GetString(2),
                (SchedulerPriority)reader.GetInt32(3),(SchedulerWorkKind)reader.GetInt32(4),
                reader.GetInt64(5),reader.GetInt32(6),reader.GetString(7),
                reader.IsDBNull(8)?null:reader.GetString(8)){QueueOrder=reader.GetInt64(9)});
        return rows;
    }

    // Exact receipt ownership is required for cleanup. A named, confirmed
    // observation is durable reference data, not temporary review data.
    internal const string TemporaryFacePredicate = """
        NOT (f.assignment_state IN(1,2) AND EXISTS(
            SELECT 1 FROM face_people p WHERE p.id=f.person_id AND p.tag_key IS NOT NULL))
        """;
    internal const string UnresolvedFacePredicate = """
        f.assignment_state!=3
        AND (f.assignment_state=0 OR EXISTS(SELECT 1 FROM face_people p WHERE p.id=f.person_id AND p.tag_key IS NULL))
        AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=f.person_id)
        """;

    public bool DiscardFaceReviewRequest(string key,bool whole,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var admission=_database.EnterCatalogWrite(manual:true,token:token);
        using var db=_database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            UPDATE scheduler_packages SET state='canceled',retry_after_utc=NULL,updated_utc=$now
            WHERE package_key=$key AND package_type='face-analysis-v1' AND state IN ('canceled','completed','failed');
            """;
        cmd.Parameters.AddWithValue("$key",key);
        cmd.Parameters.AddWithValue("$now",DateTime.UtcNow.ToString("O"));
        if(cmd.ExecuteNonQuery()!=1)return false;
        cmd.CommandText="SELECT DISTINCT person_id FROM face_observations WHERE person_id IS NOT NULL AND image_id IN(SELECT image_id FROM face_analysis_request WHERE package_key=$key)";
        var people=new List<long>();
        using(var rows=cmd.ExecuteReader())while(rows.Read())people.Add(rows.GetInt64(0));
        cmd.CommandText="DELETE FROM face_observations AS f WHERE f.image_id IN(SELECT image_id FROM face_analysis_request WHERE package_key=$key) AND "+
            (whole?TemporaryFacePredicate:UnresolvedFacePredicate);
        cmd.ExecuteNonQuery();
        if(whole)
        {
            cmd.CommandText="""
                DELETE FROM face_analysis WHERE image_id IN(SELECT image_id FROM face_analysis_request WHERE package_key=$key)
                    AND NOT EXISTS(SELECT 1 FROM face_observations f WHERE f.image_id=face_analysis.image_id);
                DELETE FROM face_analysis_request WHERE package_key=$key;
                DELETE FROM face_request_results WHERE package_key=$key;
                """;
            cmd.ExecuteNonQuery();
        }
        // Empty anonymous groups have no value; preserve ignored identities,
        // external links and registered people.
        cmd.CommandText="""
            DELETE FROM face_people WHERE tag_key IS NULL AND id IN(SELECT value FROM json_each($people))
              AND NOT EXISTS(SELECT 1 FROM face_observations f WHERE f.person_id=face_people.id)
              AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=face_people.id)
              AND NOT EXISTS(SELECT 1 FROM face_external_links l WHERE l.person_id=face_people.id)
              AND NOT EXISTS(SELECT 1 FROM person_contact_data c WHERE c.person_id=face_people.id);
            """;
        cmd.Parameters.AddWithValue("$people",System.Text.Json.JsonSerializer.Serialize(people));
        cmd.ExecuteNonQuery();
        FaceRegrouping.InvalidateSuggestions(db,tx);
        token.ThrowIfCancellationRequested();tx.Commit();
        admission.Dispose();
        _database.NotifyFaceMembershipCommitted(people.ToArray());
        return true;
    }

    // Recent completion is optional presentation history, never a replay
    // source. Old records are not deleted to support diagnostics.
    public IReadOnlyList<DurablePackageRecord> RecentCompleted(int limit = 80)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT package_key,package_type,payload_json,priority,work_kind,
                   sequence,completed_steps,state,error,COALESCE(queue_order,CASE WHEN priority=0 THEN -sequence ELSE sequence END)
              FROM scheduler_packages
             WHERE state='completed'
             ORDER BY updated_utc DESC LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
        using var reader = cmd.ExecuteReader();
        var rows = new List<DurablePackageRecord>();
        while (reader.Read())
            rows.Add(new DurablePackageRecord(reader.GetString(0),
                reader.GetString(1), reader.GetString(2),
                (SchedulerPriority)reader.GetInt32(3),
                (SchedulerWorkKind)reader.GetInt32(4), reader.GetInt64(5),
                reader.GetInt32(6), reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8))
                { QueueOrder = reader.GetInt64(9) });
        return rows;
    }

    // An exact completed receipt is stronger than a successful executor
    // Task: a paused recipe can return without executing any steps.
    public string? CompletedPayload(string key)
    {
        using var db=_database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT payload_json FROM scheduler_packages WHERE package_key=$key AND state='completed'";
        cmd.Parameters.AddWithValue("$key",key);
        return cmd.ExecuteScalar() as string;
    }

    public string? CompletedAiOutput(string target)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT payload_json FROM scheduler_packages
            WHERE state='completed' AND package_key LIKE 'external:commit:%'
            AND json_valid(payload_json)
            AND json_extract(payload_json,'$.AiModel') IS NOT NULL
            AND json_extract(payload_json,'$.Target')=$target COLLATE NOCASE
            AND json_extract(payload_json,'$.Decision')=1
            ORDER BY sequence DESC LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$target",target);
        return cmd.ExecuteScalar() as string;
    }

    // The durable journal is the only owner of recipe payload writes.
    // Preparation and candidate hashes must commit before native mutation.
    public void UpdateActivePayload(string key,string payload)
    {
        using var admission=_database.EnterCatalogWrite();
        using var db=_database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            UPDATE scheduler_packages SET payload_json=$payload
            WHERE package_key=$key AND state IN ('queued','running','paused','deferred');
            """;
        cmd.Parameters.AddWithValue("$payload",payload);
        cmd.Parameters.AddWithValue("$key",key);
        if(cmd.ExecuteNonQuery()!=1)
            throw new IOException("Write intent could not be recorded.");
    }

    // The caller has stopped the worker and reconciled physical receipts.
    // Release the exact folder/child fences and cancel in a single transaction.
    public bool CancelFolderMove(string key)
    {
        using var admission=_database.EnterCatalogWrite(manual:true);
        using var db=_database.OpenConnection();
        using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            UPDATE scheduler_packages SET state='canceled',retry_after_utc=NULL,updated_utc=$now
            WHERE package_key=$key AND package_type='folder-move-v1' AND state='paused';
            """;
        cmd.Parameters.AddWithValue("$key",key);
        cmd.Parameters.AddWithValue("$now",DateTime.UtcNow.ToString("O"));
        if(cmd.ExecuteNonQuery()!=1)return false;
        cmd.CommandText="""
            DELETE FROM file_transfer_intents WHERE operation_id IN
                (SELECT relocation_id FROM gallery_transfer_receipts WHERE package_key=$key);
            DELETE FROM folder_rename_intents WHERE operation_id=$key;
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    public bool Cancel(string key)
    {
        using var admission=_database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE scheduler_packages SET state='canceled',
                   retry_after_utc=NULL,updated_utc=$now
             WHERE package_key=$key AND state IN ('queued','running','deferred','paused');
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return cmd.ExecuteNonQuery() == 1;
    }

    // A paused tag job has reached its safe file boundary. Remove only its
    // current, unconfirmed revisions and restore their previous membership.
    // A superseding owner and a confirmed native write are never reversed.
    // The projection, pending intents and terminal job state commit together.
    public bool CancelOwnedTagEdits(string key)
    {
        using var admission=_database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        using (var job = db.CreateCommand())
        {
            job.Transaction = tx;
            job.CommandText = """
                UPDATE scheduler_packages SET state='canceled',retry_after_utc=NULL,
                    updated_utc=$now
                WHERE package_key=$key AND package_type='tag-edit-v2'
                  AND state='paused';
                """;
            job.Parameters.AddWithValue("$key", key);
            job.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            if (job.ExecuteNonQuery() != 1) return false;
        }
        var edits = new List<(long Id, string Tag, bool? BasePresent)>();
        using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT image_id,tag,base_present FROM pending_tag_edits
                WHERE owner_key=$key ORDER BY image_id;
                """;
            read.Parameters.AddWithValue("$key", key);
            using var rows = read.ExecuteReader();
            while (rows.Read())
                edits.Add((rows.GetInt64(0), rows.GetString(1),
                    rows.IsDBNull(2) ? null : rows.GetBoolean(2)));
        }
        foreach (var image in edits.GroupBy(edit => edit.Id))
        {
            string? words;
            using (var read = db.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT keywords FROM image_tags WHERE image_id=$id;";
                read.Parameters.AddWithValue("$id", image.Key);
                words = read.ExecuteScalar() as string;
            }
            var restored = TagCatalogOperations.RestoreTagProjection(words,
                image.Select(edit => (edit.Tag, edit.BasePresent)));
            using (var update = db.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = "UPDATE image_tags SET keywords=$words WHERE image_id=$id;";
                update.Parameters.AddWithValue("$words", restored);
                update.Parameters.AddWithValue("$id", image.Key);
                update.ExecuteNonQuery();
            }
            using (var remove = db.CreateCommand())
            {
                remove.Transaction = tx;
                remove.CommandText =
                    "DELETE FROM pending_tag_edits WHERE owner_key=$key AND image_id=$id;";
                remove.Parameters.AddWithValue("$key", key);
                remove.Parameters.AddWithValue("$id", image.Key);
                remove.ExecuteNonQuery();
            }
            using (var clear = db.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText = """
                    DELETE FROM original_write_failures
                    WHERE kind='tags' AND image_id=$id
                      AND (package_key=$key OR NOT EXISTS
                         (SELECT 1 FROM pending_tag_edits WHERE image_id=$id));
                    """;
                clear.Parameters.AddWithValue("$key", key);
                clear.Parameters.AddWithValue("$id", image.Key);
                clear.ExecuteNonQuery();
            }
        }
        tx.Commit();
        return true;
    }

    // A real persisted HOLD, distinct from a failure/backoff and from
    // cancellation. No recovery controller may reactivate this state.
    public bool Pause(string key)
    {
        using var admission=_database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE scheduler_packages
               SET state='paused',retry_after_utc=NULL,updated_utc=$now
             WHERE package_key=$key AND state IN ('queued','running','deferred');
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return cmd.ExecuteNonQuery() == 1;
    }

    // Alpha.132: older live transfer admissions carried no face-workspace
    // provenance. Preserve all pending recipes and receipts but require
    // explicit resume of these pre-upgrade transfers. Do not touch files.
    private const string PreviousTransferSafetyHold="gallery-transfer-alpha132-safety-hold";
    private const string LegacyTransferSafetyHold="gallery-transfer-alpha133-safety-hold";
    public int HoldLegacyGalleryTransfersOnce()
    {
        using var admission=_database.EnterCatalogWrite();
        using var db=_database.OpenConnection();
        using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="INSERT OR IGNORE INTO catalog_migrations(migration_key) VALUES($marker);";
        cmd.Parameters.AddWithValue("$marker",LegacyTransferSafetyHold);
        if(cmd.ExecuteNonQuery()==0){tx.Commit();return 0;}
        cmd.CommandText="""
            UPDATE scheduler_packages
               SET state='paused',error=$marker,retry_after_utc=NULL,updated_utc=$now
             WHERE package_type='gallery-transfer-v1'
               AND state IN ('queued','running','deferred','paused');
            """;
        cmd.Parameters.AddWithValue("$now",DateTime.UtcNow.ToString("O"));
        int count=cmd.ExecuteNonQuery();
        tx.Commit();
        if(count>0)PCasaDiagnostics.WriteMessage("FileOperation.LegacySafetyHold",
            $"Held {count} pre-upgrade transfers for explicit Task Manager review; receipts preserved.");
        return count;
    }

    // Alpha.63: an ordinary manual hold lasts for this application session.
    // Recovery preserves the original key, queue position, recipe and cursor.
    public void ReleaseStartupPauses()
    {
        using var admission=_database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE scheduler_packages
               SET state='queued',error=NULL,retry_after_utc=NULL,updated_utc=$now
             WHERE state='paused'
               AND NOT (package_type='gallery-transfer-v1' AND COALESCE(error,'') IN ($safetyHold,$previousHold));
            """;
        cmd.Parameters.AddWithValue("$safetyHold",LegacyTransferSafetyHold);
        cmd.Parameters.AddWithValue("$previousHold",PreviousTransferSafetyHold);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public DurablePackageRecord? ResumePaused(string key)
    {
        using var admission=_database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE scheduler_packages
               SET state='queued',error=NULL,retry_after_utc=NULL,updated_utc=$now
             WHERE package_key=$key AND state='paused';
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return cmd.ExecuteNonQuery() == 1
            ? Pending().FirstOrDefault(p => p.Key == key) : null;
    }

    public DurablePackageRecord? RestartDeferred(string key)
    {
        using var admission=_database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE scheduler_packages SET state='queued',error=NULL,
                retry_after_utc=NULL,updated_utc=$now
             WHERE package_key=$key AND state='deferred';
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return cmd.ExecuteNonQuery() == 1
            ? Pending().FirstOrDefault(p => p.Key == key) : null;
    }

    // Old one-intent reconciliation packages were created with a NEW GUID
    // on every startup. An ambiguous filesystem state was logged and the
    // package marked completed, while the actual relocation intent remained
    // pending. Each later startup spawned another P0 probe and stalled scans.
    //
    // Retire only those obsolete *probe packages*. The authoritative
    // file_transfer_intents rows and their image identities remain untouched
    // for explicit review. Do not classify this as a successful file move.
    // The same migration is safe to invoke on every startup.
    public int RetireLegacyTransferReconciliationPackages()
    {
        using var admission=_database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE scheduler_packages
               SET state='failed',
                   error='Automatische Alt-Übertragungsprüfung ausgesetzt; '
                         || 'Quelldatei und Ziel müssen vor einer Katalogänderung '
                         || 'manuell geprüft werden.',
                   retry_after_utc=NULL,
                   updated_utc=$now
             WHERE package_type='transfer-reconcile-v1'
               AND state IN ('queued','running','deferred');
            """;
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        var retired = cmd.ExecuteNonQuery();
        if (retired > 0)
            PCasaDiagnostics.WriteMessage("Scheduler.LegacyTransferRecovery",
                $"Retired {retired} old startup reconciliation probes; " +
                "all physical relocation intents preserved for review.");
        return retired;
    }

    // One-time versioned migration for already journaled V1 recovery.
    // V1 stored a fixed image list and a position within that list. A single
    // offline NAS image blocks all later LOCAL images in that same package.
    // V2 instead uses pending_tag_edits (the authoritative, durable list of
    // still-unconfirmed original writes) and retries every independent image.
    // Preserve original key, sequence, priority and work kind transactionally;
    // ONLY the obsolete recipe encoding/cursor are replaced. No user edit or
    // confirmed file write is invented or removed by this migration.
    public int UpgradeLegacyTagRecovery()
    {
        using var admission=_database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var transaction = db.BeginTransaction();
        var legacy = new List<(string Key, string Payload, int Cursor)>();
        using (var query = db.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = """
                SELECT package_key,payload_json,completed_steps
                FROM scheduler_packages
                WHERE package_type='tag-recovery-v1'
                  AND state IN ('queued','running','deferred');
                """;
            using var reader = query.ExecuteReader();
            while (reader.Read())
                legacy.Add((reader.GetString(0), reader.GetString(1),
                    reader.GetInt32(2)));
        }
        var migrated = 0;
        foreach (var (key, payload, cursor) in legacy)
        {
            // Corrupt or unsupported recipes are left untouched for
            // diagnosis. Never silently acknowledge an unreadable journal.
            long[] ids;
            try
            {
                ids = System.Text.Json.JsonSerializer.Deserialize<long[]>(payload)
                    ?? throw new InvalidDataException("Leeres V1-Tag-Paket.");
                if (cursor < 0 || cursor > ids.Length)
                    throw new InvalidDataException("Ungültiger V1-Schrittcursor.");
            }
            catch (Exception ex)
            {
                PCasaDiagnostics.Write("Scheduler.LegacyTagMigration:" + key, ex);
                continue;
            }
            using var update = db.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE scheduler_packages
                SET package_type='tag-recovery-v2',
                    payload_json='{}',
                    completed_steps=0,
                    state='queued',
                    retry_attempts=0,
                    retry_after_utc=NULL,
                    error=NULL,
                    updated_utc=$now
                WHERE package_key=$key AND package_type='tag-recovery-v1'
                  AND state IN ('queued','running','deferred');
                """;
            update.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            update.Parameters.AddWithValue("$key", key);
            migrated += update.ExecuteNonQuery();
        }
        transaction.Commit();
        if (migrated > 0)
            PCasaDiagnostics.WriteMessage("Scheduler.LegacyTagMigration",
                $"Converted {migrated} V1 packages to V2 in place. " +
                "Original priority/order preserved; pending edits untouched.");
        return migrated;
    }

    // Lightweight control-plane snapshot: never load recipe JSON merely
    // to arbitrate the rank of a job which is still being constructed.
    public IReadOnlyList<(string Key, SchedulerPriority Priority, long Order)> RunnablePlacements()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT p.package_key,p.priority,
                   COALESCE(o.dispatch_order,p.queue_order,
                       CASE WHEN p.priority=0 THEN -p.sequence ELSE p.sequence END),
                   p.package_type,p.completed_steps,o.priority_override
              FROM scheduler_packages p
              LEFT JOIN scheduler_task_order o ON o.task_key=p.package_key
             WHERE p.state IN ('queued','running');
            """;
        using var reader = cmd.ExecuteReader();
        var result = new List<(string, SchedulerPriority, long)>();
        while (reader.Read())
            result.Add((reader.GetString(0),
                reader.IsDBNull(5)
                    ? DurablePackageRecord.PriorityAt(reader.GetString(3),
                        (SchedulerPriority)reader.GetInt32(1), reader.GetInt32(4))
                    : (SchedulerPriority)reader.GetInt32(5),
                reader.GetInt64(2)));
        return result;
    }

    // Only runnable packages may prevent the continuous inventory review.
    // Deferred packages retain their identity and journal position, but
    // cannot block an unrelated reachable source while awaiting retry.
    public bool HasRunnableNonIdleTasks()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM scheduler_packages p
                LEFT JOIN scheduler_task_order o ON o.task_key=p.package_key
                WHERE COALESCE(o.priority_override,p.priority) < $idle
                  AND p.state IN ('queued','running')
            );
            """;
        cmd.Parameters.AddWithValue("$idle", (int)SchedulerPriority.Idle);
        return Convert.ToInt32(cmd.ExecuteScalar()) != 0;
    }

    // Only runnable P0 packets prevent automatic work from starting.
    // A deferred original-file write is still in Pending() and retains its
    // priority/cursor, but cannot hold the scanner hostage until NAS returns.
    public bool HasPendingManualActions()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM scheduler_packages
                WHERE priority=$priority AND state IN ('queued','running')
            );
            """;
        cmd.Parameters.AddWithValue("$priority", (int)SchedulerPriority.ManualAction);
        return Convert.ToInt32(cmd.ExecuteScalar()) != 0;
    }

    // Global Taskmanager moves may explicitly demote an old P0 package.
    // The background guard must obey the same scheduler-owned effective
    // priority; testing the original package priority would deadlock a
    // user-demoted P0 job behind itself.
    public bool HasPendingEffectiveManualActions()
        => RunnablePlacements().Any(row => row.Priority == SchedulerPriority.ManualAction);

    // A failed attempt is not a finished or canceled user action. The
    // next attempt is durable, bounded, and owned by the existing scheduler.
    // Backoff stops a permanently unavailable NAS monopolizing the worker.
    public void Defer(string key, int completed, string error,
        TimeSpan? firstAttemptDelay = null, bool manualOnly = false)
    {
        using var admission=_database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        long attempts;
        string type;
        using (var lookup = db.CreateCommand())
        {
            lookup.Transaction = tx;
            lookup.CommandText =
                "SELECT retry_attempts,package_type FROM scheduler_packages WHERE package_key=$key;";
            lookup.Parameters.AddWithValue("$key", key);
            using var reader = lookup.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException(
                "Unbekannter persistenter Auftrag: " + key);
            attempts = reader.GetInt64(0);
            type = reader.GetString(1);
        }
        var seconds = Math.Min(120, 5 * (1L << (int)Math.Min(attempts, 5)));
        // An image file locked by an editor or OneDrive cannot be written
        // again automatically. Park the durable recipe for an EXPLICIT
        // Taskmanager Retry after the user has released the lock.
        DateTimeOffset? retryAfter = manualOnly || type == "image-edit-v1" ? null :
            DateTimeOffset.UtcNow + (firstAttemptDelay ?? TimeSpan.FromSeconds(seconds));
        int changed;
        using (var command = db.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                UPDATE scheduler_packages
                   SET state='deferred',
                       completed_steps=MAX(completed_steps,$step),
                       retry_attempts=retry_attempts+1,
                       retry_after_utc=$retry,
                       error=$error, updated_utc=$now
                 WHERE package_key=$key
                   AND state NOT IN ('completed','failed','canceled','paused');
                """;
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$step", completed);
            command.Parameters.AddWithValue("$error", error);
            command.Parameters.AddWithValue("$retry",
                retryAfter is { } next ? next.UtcDateTime.ToString("O") : DBNull.Value);
            command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            changed=command.ExecuteNonQuery();
        }
        tx.Commit();
        admission.Dispose();
        if(type is "folder-copy-v1" or "folder-copy-v2")
            PCasaDiagnostics.WriteMessage("Scheduler.CopyDeferredCommitted",
                $"Key={key}; Changed={changed}; Steps={completed}; ManualRetry={retryAfter is null}; Error={error}");
    }

    public IReadOnlyList<string> DueDeferredKeys()
    {
        using var db = _database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT package_key
              FROM scheduler_packages
             WHERE state='deferred'
               AND retry_after_utc IS NOT NULL
               AND retry_after_utc <= $now
             ORDER BY priority ASC, sequence ASC;
            """;
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        using var reader = command.ExecuteReader();
        var keys = new List<string>();
        while (reader.Read()) keys.Add(reader.GetString(0));
        return keys;
    }

    // Called only by the one scheduler retry coordinator; SQLite CAS keeps
    // two racing observations or restarts from scheduling duplicate writers.
    public DurablePackageRecord? ActivateDueDeferred(string key)
    {
        using var admission=_database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE scheduler_packages
               SET state='queued',retry_after_utc=NULL,updated_utc=$now
             WHERE package_key=$key AND state='deferred'
               AND retry_after_utc IS NOT NULL
               AND retry_after_utc <= $now;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        if (command.ExecuteNonQuery() == 0) return null;
        return Pending().FirstOrDefault(p => p.Key == key);
    }

    public void SetState(string key, string state, int? completed = null,
        string? error = null)
    {
        using var admission=_database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE scheduler_packages
               SET state=CASE WHEN state='paused' THEN 'paused' ELSE $state END,
                   completed_steps=MAX(completed_steps,COALESCE($step,completed_steps)),
                   error=CASE WHEN state='paused' THEN error ELSE $error END,
                   updated_utc=$now
             WHERE package_key=$key
               AND state NOT IN ('completed','failed','canceled');
            """;
        cmd.Parameters.AddWithValue("$state", state);
        cmd.Parameters.AddWithValue("$step", (object?)completed ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$key", key);
        cmd.ExecuteNonQuery();
    }
}


