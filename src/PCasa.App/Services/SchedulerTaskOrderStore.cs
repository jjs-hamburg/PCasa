using Microsoft.Data.Sqlite;
using PCasa.App.Data;

namespace PCasa.App.Services;

public sealed record SchedulerTaskOrderItem(string Key,
    SchedulerPriority Priority);

public sealed record SchedulerStoredTaskOrder(
    long Order, SchedulerPriority? PriorityOverride);

/// <summary>
/// The scheduler's single durable user-defined dispatch sequence. Taskmanager
/// never owns a second ranking table. An explicit mouse/button move overrides
/// default priority for the currently accepted work, regardless of original
/// package type, priority class or physical executor lane.
/// </summary>
public sealed class SchedulerTaskOrderStore
{
    private readonly LocalDatabase _database;

    public SchedulerTaskOrderStore(LocalDatabase database)
    {
        _database = database;
        using var admission = _database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS scheduler_task_order (
                task_key TEXT PRIMARY KEY,
                dispatch_order INTEGER NOT NULL,
                priority_override INTEGER NULL,
                paused INTEGER NOT NULL DEFAULT 0,
                promoted_now INTEGER NOT NULL DEFAULT 0,
                previous_order INTEGER NULL,
                previous_priority INTEGER NULL,
                updated_utc TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
        // Additive migration: existing saved user ranks from the previous
        // preview release must not automatically promote every root to P0.
        using var schema = db.CreateCommand();
        schema.CommandText = "PRAGMA table_info(scheduler_task_order);";
        var hasPriority = false;
        using (var reader = schema.ExecuteReader())
            while (reader.Read())
                if (reader.GetString(1) == "priority_override")
                    hasPriority = true;
        if (!hasPriority)
        {
            using var migrate = db.CreateCommand();
            migrate.CommandText =
                "ALTER TABLE scheduler_task_order ADD COLUMN priority_override INTEGER NULL;";
            migrate.ExecuteNonQuery();
        }
        using var pausedCheck = db.CreateCommand();
        pausedCheck.CommandText = "PRAGMA table_info(scheduler_task_order);";
        var hasPaused = false;
        using (var reader = pausedCheck.ExecuteReader())
            while (reader.Read())
                if (reader.GetString(1) == "paused") hasPaused = true;
        if (!hasPaused)
        {
            using var migrate = db.CreateCommand();
            migrate.CommandText =
                "ALTER TABLE scheduler_task_order ADD COLUMN paused INTEGER NOT NULL DEFAULT 0;";
            migrate.ExecuteNonQuery();
        }
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var query = db.CreateCommand())
        {
            query.CommandText = "PRAGMA table_info(scheduler_task_order);";
            using var reader = query.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(1));
        }
        foreach (var (name, definition) in new[]
        {
            ("promoted_now", "INTEGER NOT NULL DEFAULT 0"),
            ("previous_order", "INTEGER NULL"),
            ("previous_priority", "INTEGER NULL")
        })
        {
            if (columns.Contains(name)) continue;
            using var migrate = db.CreateCommand();
            migrate.CommandText =
                $"ALTER TABLE scheduler_task_order ADD COLUMN {name} {definition};";
            migrate.ExecuteNonQuery();
        }
    }

    // The old P1/P2 user/interactive ranks are no longer logical
    // priority classes. Preserve the accepted order and promotion history
    // while mapping the affected user jobs to P0.
    public void NormalizeLegacyJobPriorities()
    {
        using var admission = _database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText = """
            UPDATE scheduler_task_order
               SET priority_override=CASE WHEN priority_override IN (1,2)
                       THEN 0 ELSE priority_override END,
                   previous_priority=CASE WHEN previous_priority IN (1,2)
                       THEN 0 ELSE previous_priority END
             WHERE (priority_override IN (1,2) OR previous_priority IN (1,2))
               AND NOT EXISTS(SELECT 1 FROM catalog_migrations
                   WHERE migration_key='scheduler-priority-177');
            INSERT OR IGNORE INTO catalog_migrations(migration_key)
                VALUES('scheduler-priority-177');
            -- Legacy Start Now ranks at Int64.MinValue permanently blocked
            -- subsequently accepted P0 work, including after restart. Keep
            -- the request and its saved previous placement, but put those
            -- old requests behind the new acceptance-sequence P0 range.
            -- Preserve relative order of multiple migrated promotions.
            WITH legacy AS MATERIALIZED (
                SELECT task_key, ROW_NUMBER() OVER(ORDER BY dispatch_order,task_key) AS n
                FROM scheduler_task_order
                WHERE promoted_now=1 AND (dispatch_order < -8000000000000000000
                    OR dispatch_order BETWEEN -1000000000000 AND -999999000000)
            )
            UPDATE scheduler_task_order
               SET dispatch_order=
                   (SELECT n FROM legacy WHERE legacy.task_key=scheduler_task_order.task_key)
             WHERE task_key IN (SELECT task_key FROM legacy);
            """;
        cmd.ExecuteNonQuery();
        // Existing directory requests now share the exact file-package key.
        // Preserve the package's explicit rank if both were reordered;
        // never discard a hold merely because the display identity merges.
        var oldKeys=new List<string>();
        cmd.CommandText="SELECT task_key FROM scheduler_task_order WHERE task_key GLOB 'automatic:*:ScanDirectory:*';";
        using(var reader=cmd.ExecuteReader())
            while(reader.Read())oldKeys.Add(reader.GetString(0));
        foreach(var old in oldKeys)
        {
            var parts=old.Split(':',4);
            if(parts.Length!=4||!long.TryParse(parts[1],out var rootId))continue;
            var package=FolderRepository.FilePackageKey(rootId,parts[3]);
            using var move=db.CreateCommand();move.Transaction=tx;
            move.CommandText="""
                UPDATE scheduler_task_order SET paused=MAX(paused,
                    COALESCE((SELECT paused FROM scheduler_task_order WHERE task_key=$old),0))
                    WHERE task_key=$new;
                UPDATE scheduler_task_order SET task_key=$new
                    WHERE task_key=$old AND NOT EXISTS(
                        SELECT 1 FROM scheduler_task_order WHERE task_key=$new);
                DELETE FROM scheduler_task_order WHERE task_key=$old;
                """;
            move.Parameters.AddWithValue("$old",old);
            move.Parameters.AddWithValue("$new",package);
            move.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // Release ordinary automatic requests on restart, returning their
    // identities for reconstruction by the watcher owner. Old per-root
    // review holds are migrated to the permanent review identity.
    public IReadOnlyList<string> ReleaseStartupPauses()
    {
        using var admission = _database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var keys = new List<string>();
        using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT task_key FROM scheduler_task_order
                 WHERE paused=1 AND task_key NOT GLOB 'automatic:*:RescanRoot:*'
                   AND task_key!='automatic:continuous-review';
                """;
            using var reader = read.ExecuteReader();
            while (reader.Read()) keys.Add(reader.GetString(0));
        }
        using (var release = db.CreateCommand())
        {
            release.Transaction = tx;
            release.CommandText = """
                INSERT INTO scheduler_task_order(task_key,dispatch_order,paused,updated_utc)
                SELECT 'automatic:continuous-review',9223372036854775807,1,
                       strftime('%Y-%m-%dT%H:%M:%fZ','now')
                  WHERE EXISTS (SELECT 1 FROM scheduler_task_order
                      WHERE paused=1 AND task_key GLOB 'automatic:*:RescanRoot:*')
                ON CONFLICT(task_key) DO UPDATE SET paused=1;
                DELETE FROM scheduler_task_order
                 WHERE task_key GLOB 'automatic:*:RescanRoot:*';
                UPDATE scheduler_task_order SET paused=0
                 WHERE paused=1 AND task_key!='automatic:continuous-review';
                DELETE FROM scheduler_task_order
                 WHERE paused=0 AND dispatch_order=9223372036854775807
                   AND priority_override IS NULL AND promoted_now=0;
                """;
            release.ExecuteNonQuery();
        }
        tx.Commit();
        return keys;
    }

    public IReadOnlySet<string> ReadPaused()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT task_key FROM scheduler_task_order WHERE paused=1;";
        using var reader = cmd.ExecuteReader();
        var paused = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) paused.Add(reader.GetString(0));
        return paused;
    }

    // External scan intents use the SAME persisted scheduler control ledger
    // as their user-defined order. The physical scanner cursor stays with
    // its existing owner; a pause is NOT a canceled or new scan request.
    // Explicit "Jetzt ausführen" is a one-time scheduler promotion,
    // not a cloned task. Promotion is a new P0 acceptance in the same
    // durable LIFO sequence, not a permanent super-priority. New manual
    // decisions can therefore interrupt a promoted multi-hour scan.
    public long PromoteNow(string key)
    {
        using var admission = _database.EnterCatalogWrite(manual:true);
        return PromoteNowUnderAdmission(key);
    }

    internal long PromoteNowUnderAdmission(string key)
    {
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        // Existing manual ordering must come back after THIS specific work
        // finishes; permanent P0 promotion would break idle-only P4 reviews.
        long? previousOrder = null;
        int? previousPriority = null;
        var previouslyPromoted = false;
        using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT dispatch_order,priority_override,promoted_now,
                       previous_order,previous_priority
                  FROM scheduler_task_order WHERE task_key=$key;
                """;
            read.Parameters.AddWithValue("$key", key);
            using var row = read.ExecuteReader();
            if (row.Read())
            {
                previouslyPromoted = row.GetInt32(2) != 0;
                previousOrder = previouslyPromoted
                    ? row.IsDBNull(3) ? null : row.GetInt64(3)
                    : row.GetInt64(0) == long.MaxValue
                        ? null : row.GetInt64(0);
                previousPriority = previouslyPromoted
                    ? row.IsDBNull(4) ? null : row.GetInt32(4)
                    : row.IsDBNull(1) ? null : row.GetInt32(1);
            }
        }
        var order=-LocalDatabase.NextSchedulerAcceptanceSequence(db,tx);
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO scheduler_task_order
                    (task_key,dispatch_order,priority_override,promoted_now,
                     previous_order,previous_priority,updated_utc)
                VALUES ($key,$rank,0,1,$priorOrder,$priorPriority,$now)
                ON CONFLICT(task_key) DO UPDATE SET
                    dispatch_order=$rank,priority_override=0,promoted_now=1,
                    previous_order=$priorOrder,previous_priority=$priorPriority,
                    updated_utc=$now;
                """;
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$rank", order);
            cmd.Parameters.AddWithValue("$priorOrder",
                (object?)previousOrder ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$priorPriority",
                (object?)previousPriority ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return order;
    }

    // Explicitly discarded identities must not resurrect on restart
    // through a saved pause or promotion. Caller owns the transaction.
    internal static void DiscardExternalPlacements(SqliteConnection db,SqliteTransaction tx,IEnumerable<string> keys)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='scheduler_task_order')";
        if(Convert.ToInt32(cmd.ExecuteScalar())==0)return;
        cmd.CommandText="DELETE FROM scheduler_task_order WHERE task_key=$key";
        var key=cmd.Parameters.Add("$key",SqliteType.Text);
        foreach(var identity in keys){key.Value=identity;cmd.ExecuteNonQuery();}
    }

    public IReadOnlySet<string> ReadPromoted()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT task_key FROM scheduler_task_order WHERE promoted_now=1";
        using var rows = cmd.ExecuteReader();
        var result = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read()) result.Add(rows.GetString(0));
        return result;
    }

    public bool ClearPromotion(string key)
    {
        using var admission = _database.EnterCatalogWrite(manual:false);
        return ClearPromotionUnderAdmission(key);
    }

    internal bool ClearPromotionUnderAdmission(string key)
    {
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        long? priorOrder;
        int? priorPriority;
        int paused;
        using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT previous_order,previous_priority,paused
                  FROM scheduler_task_order
                 WHERE task_key=$key AND promoted_now=1;
                """;
            read.Parameters.AddWithValue("$key", key);
            using var row = read.ExecuteReader();
            if (!row.Read()) return false;
            priorOrder = row.IsDBNull(0) ? null : row.GetInt64(0);
            priorPriority = row.IsDBNull(1) ? null : row.GetInt32(1);
            paused = row.GetInt32(2);
        }
        using var update = db.CreateCommand();
        update.Transaction = tx;
        update.CommandText = priorOrder is null && paused == 0 ? """
            DELETE FROM scheduler_task_order WHERE task_key=$key;
            """ : """
            UPDATE scheduler_task_order
               SET dispatch_order=$order,priority_override=$priority,
                   promoted_now=0,previous_order=NULL,
                   previous_priority=NULL,updated_utc=$now
             WHERE task_key=$key;
            """;
        update.Parameters.AddWithValue("$key", key);
        update.Parameters.AddWithValue("$order",
            (object?)priorOrder ?? long.MaxValue);
        update.Parameters.AddWithValue("$priority",
            (object?)priorPriority ?? DBNull.Value);
        update.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        update.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    public bool SetPaused(string key, bool paused)
    {
        using var admission = _database.EnterCatalogWrite(manual:true);
        return SetPausedUnderAdmission(key, paused);
    }

    internal bool SetPausedUnderAdmission(string key, bool paused)
    {
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = paused ? """
            INSERT INTO scheduler_task_order
                (task_key,dispatch_order,paused,updated_utc)
            VALUES ($key,9223372036854775807,1,$now)
            ON CONFLICT(task_key) DO UPDATE SET
                paused=1,updated_utc=excluded.updated_utc;
            """ : """
            UPDATE scheduler_task_order
               SET paused=0,updated_utc=$now
             WHERE task_key=$key AND paused=1;
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        var changed = cmd.ExecuteNonQuery() == 1;
        if (!paused && changed)
        {
            using var cleanup = db.CreateCommand();
            cleanup.Transaction = tx;
            cleanup.CommandText = """
                DELETE FROM scheduler_task_order
                 WHERE task_key=$key AND paused=0
                   AND dispatch_order=9223372036854775807
                   AND priority_override IS NULL;
                """;
            cleanup.Parameters.AddWithValue("$key", key);
            cleanup.ExecuteNonQuery();
        }
        tx.Commit();
        return changed;
    }

    public IReadOnlyDictionary<string, SchedulerStoredTaskOrder> ReadAll()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT task_key,dispatch_order,priority_override
              FROM scheduler_task_order;
            """;
        using var reader = cmd.ExecuteReader();
        var rows = new Dictionary<string,SchedulerStoredTaskOrder>(
            StringComparer.Ordinal);
        while (reader.Read())
            rows.Add(reader.GetString(0),
                new SchedulerStoredTaskOrder(
                    reader.GetInt64(1),
                    reader.IsDBNull(2) ? null :
                        (SchedulerPriority)reader.GetInt32(2)));
        return rows;
    }

    // The complete accepted task list is supplied by the scheduler view.
    // It must be UNFILTERED; hidden state filters never change priorities.
    // All ranks are committed in ONE SQLite transaction.
    public IReadOnlyDictionary<string,SchedulerStoredTaskOrder>? Reorder(
        IReadOnlyList<SchedulerTaskOrderItem> orderedItems,
        string movedKey, string targetKey)
    {
        return ReorderGroup(orderedItems,new[]{movedKey},targetKey);
    }

    public IReadOnlyDictionary<string,SchedulerStoredTaskOrder>? ReorderGroup(
        IReadOnlyList<SchedulerTaskOrderItem> orderedItems,
        IReadOnlyCollection<string> movedKeys,string targetKey)
    {
        using var admission = _database.EnterCatalogWrite(manual:true);
        return ReorderGroupUnderAdmission(orderedItems,movedKeys,targetKey);
    }

    internal IReadOnlyDictionary<string,SchedulerStoredTaskOrder>? ReorderGroupUnderAdmission(
        IReadOnlyList<SchedulerTaskOrderItem> orderedItems,
        IReadOnlyCollection<string> movedKeys,string targetKey)
    {
        var selected=movedKeys.ToHashSet(StringComparer.Ordinal);
        if(selected.Count==0||selected.Contains(targetKey))return null;
        if (orderedItems.Count != orderedItems.Select(x=>x.Key)
                .Distinct(StringComparer.Ordinal).Count())
            throw new InvalidOperationException("Doppelte Auftragsidentitäten.");
        var list = orderedItems.Select(item => item.Key).ToList();
        var priorities = orderedItems.ToDictionary(
            item => item.Key, item => item.Priority, StringComparer.Ordinal);
        var group=list.Where(selected.Contains).ToArray();
        var destination=list.IndexOf(targetKey);
        if(group.Length!=selected.Count||destination<0)return null;
        var source=list.IndexOf(group[0]);
        list.RemoveAll(selected.Contains);
        var newTarget=list.IndexOf(targetKey);
        list.InsertRange(source<destination?newTarget+1:newTarget,group);
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var existingOverrides = new Dictionary<string,SchedulerPriority>(
            StringComparer.Ordinal);
        using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT task_key,priority_override FROM scheduler_task_order
                WHERE priority_override IS NOT NULL;
                """;
            using var reader = read.ExecuteReader();
            while (reader.Read())
                existingOverrides.Add(reader.GetString(0),
                    (SchedulerPriority)reader.GetInt32(1));
        }
        // Only the MOVED job adopts the target's effective priority.
        // Other P4 scans must NOT become manual P0 work simply because
        // the user rearranged two unrelated GPS jobs.
        foreach(var movedKey in group)existingOverrides[movedKey] = priorities[targetKey];
        var changed =
            new Dictionary<string,SchedulerStoredTaskOrder>(StringComparer.Ordinal);
        for (var i=0; i<list.Count; i++)
        {
            var rank = (long)(i + 1);
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO scheduler_task_order
                    (task_key,dispatch_order,priority_override,updated_utc)
                VALUES ($key,$rank,$priority,$when)
                ON CONFLICT(task_key) DO UPDATE SET
                    dispatch_order=excluded.dispatch_order,
                    priority_override=excluded.priority_override,
                    updated_utc=excluded.updated_utc;
                """;
            cmd.Parameters.AddWithValue("$key",list[i]);
            cmd.Parameters.AddWithValue("$rank",rank);
            cmd.Parameters.AddWithValue("$priority",
                existingOverrides.TryGetValue(list[i],out var priority)
                    ? (object)(int)priority : DBNull.Value);
            cmd.Parameters.AddWithValue("$when",DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
            changed.Add(list[i],new SchedulerStoredTaskOrder(
                rank,existingOverrides.TryGetValue(list[i],out var effective)
                    ? effective : null));
        }
        tx.Commit();
        return changed;
    }
}
