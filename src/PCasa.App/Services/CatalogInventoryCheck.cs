using System.Diagnostics;
using System.IO;
using PCasa.App.Data;
using PCasa.App.Models;

namespace PCasa.App.Services;

public sealed record CatalogInventoryCheckResult(
    int CheckedFiles, IReadOnlyList<BackgroundFolderChange> Changes);

// Inventory compares directory entries and catalog records. Reserved JPEG
// stage retirement is limited to the shared, lease-protected housekeeping helper.
// There is intentionally
// no dependency on an image decoder, ExifTool or either thumbnail store.
public sealed class CatalogInventoryCheck(LocalDatabase database)
{
    internal sealed record FileStamp(long Size,long Modified,long? Created,bool NeedsDecoderRetry=false,bool NeedsHashVerification=false);

    // One directory's LOCAL catalog stamps. No source-file opens, thumbnail
    // probes, EXIF queries or per-image SQL lookups in the detection stage.
    internal static Dictionary<string, FileStamp> ReadDirectory(
        LocalDatabase database, long rootId, string directory, CancellationToken token)
    {
        var known = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT i.local_path,i.file_size,i.modified_utc_ticks,i.created_utc_ticks,
                   i.import_error IS NOT NULL AND i.import_decoder_revision<1,
                   i.import_error IS NULL AND (COALESCE(length(i.content_sha256),0)<>32 OR EXISTS(SELECT 1 FROM metadata_hash_verification v WHERE v.image_id=i.id))
            FROM photo_folders f JOIN images i ON i.photo_folder_id=f.id
            WHERE f.monitored_folder_id=$id AND f.local_path=$path COLLATE NOCASE
              AND i.folder_id=$id;
            """;
        cmd.Parameters.AddWithValue("$id", rootId);
        cmd.Parameters.AddWithValue("$path", directory);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var path=reader.GetString(0);
            bool retry=reader.GetBoolean(4)&&(Path.GetExtension(path).ToLowerInvariant()
                is ".bmp" or ".jpg" or ".jpeg" || CatalogMediaFormats.IsRawPath(path));
            known[path] = new FileStamp(reader.GetInt64(1),
                reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3),retry,reader.GetBoolean(5));
        }
        return known;
    }

    internal static bool CreationChanged(MonitoredFolder root, FileStamp old, FileInfo entry)
        => SourceRevisionPolicy.CreationChanged(root.IsNetwork,old.Created,
            root.IsNetwork?0:entry.CreationTimeUtc.Ticks);

    internal static bool IsChanged(MonitoredFolder root, FileStamp old, FileInfo entry)
        => old.NeedsDecoderRetry||old.NeedsHashVerification||
            !SourceRevisionPolicy.Matches(root.IsNetwork,old.Size,old.Modified,old.Created,
                entry.Length,entry.LastWriteTimeUtc.Ticks,root.IsNetwork?0:entry.CreationTimeUtc.Ticks);

    private static string DescribeDifference(MonitoredFolder root,FileStamp? old,FileInfo file)
        =>old is null?$"Inventory.New; Size={file.Length}; Modified={file.LastWriteTimeUtc.Ticks}":
            $"Inventory.Difference; DecoderRetry={old.NeedsDecoderRetry}; HashVerification={old.NeedsHashVerification}; Size={old.Size}->{file.Length}; Modified={old.Modified}->{file.LastWriteTimeUtc.Ticks}; Created={old.Created}->{(root.IsNetwork?"not compared":file.CreationTimeUtc.Ticks.ToString())}";
    // Both continuous and manually requested inventory use the same
    // reason for a confirmed removal, including persisted frontier receipts.
    private static BackgroundFolderChange InventoryRemoval(long rootId,string path)
        => new(rootId,path,BackgroundFolderChangeKind.RemovePath,false)
            {Origins=AutomaticChangeOrigin.InventoryRemoved};

    private static AutomaticChangeOrigin InventoryOrigins(MonitoredFolder root,FileStamp? old,FileInfo file)
    {
        if(old is null)return AutomaticChangeOrigin.InventoryNew;
        var origin=AutomaticChangeOrigin.None;
        if(old.NeedsDecoderRetry)origin|=AutomaticChangeOrigin.DecoderRetry;
        if(old.NeedsHashVerification)origin|=AutomaticChangeOrigin.HashVerification;
        if(!SourceRevisionPolicy.Matches(root.IsNetwork,old.Size,old.Modified,old.Created,
                file.Length,file.LastWriteTimeUtc.Ticks,root.IsNetwork?0:file.CreationTimeUtc.Ticks))
            origin|=AutomaticChangeOrigin.InventoryChanged;
        return origin;
    }

    internal sealed record Difference(string Path, bool IsNew, bool ForceExifRefresh)
    {
        public string? DiagnosticReason {get;init;}
        public AutomaticChangeOrigin Origins {get;init;}
    }

    // The only output of this iterator is a genuine difference. A known
    // unchanged entry never enters the source processor, never emits a
    // filename progress event, and never becomes a per-file scheduler step.
    // The remaining local names at a successful directory boundary are A-B.
    // B-A and changed A intersect B are emitted immediately, not buffered
    // until the end of the directory or root.
    internal static IEnumerable<Difference> EnumerateDifferences(
        LocalDatabase database, MonitoredFolder root, string scanRoot, bool recursive,
        IReadOnlyCollection<string> exclusions, IReadOnlyCollection<string> inclusions,
        Func<CancellationToken> getToken, Action<string> onUnchanged,
        Action<string, IReadOnlySet<string>> onDirectoryComplete,
        IReadOnlySet<string>? completedDirectories = null,
        IReadOnlyList<string>? preferredDirectories = null)
    {
        FileInfo? entry = null;
        string? activeDirectory = null;
        Dictionary<string, FileStamp>? known = null;
        var measurement = Guid.NewGuid().ToString("N")[..8];
        var listing = 0L;
        var catalog = 0L;
        var comparing = 0L;
        var stamps = 0L;
        var directoryCompletion = 0L;
        var boundaryInsideListing = 0L;
        var entries = 0;
        var supported = 0;
        var differences = 0;
        var directories = 0;
        var complete = false;
        double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        Dictionary<string, FileStamp> LoadDirectory(string directory)
        {
            var started = Stopwatch.GetTimestamp();
            try { return ReadDirectory(database, root.Id, directory, getToken()); }
            finally { catalog += Stopwatch.GetTimestamp() - started; }
        }
        void FinishDirectory(string directory)
        {
            var started = Stopwatch.GetTimestamp();
            var catalogBefore = catalog;
            try { FinishDirectoryCore(directory); }
            finally
            {
                var elapsed = Stopwatch.GetTimestamp() - started;
                boundaryInsideListing += elapsed;
                directoryCompletion += elapsed - (catalog - catalogBefore);
                directories++;
            }
        }
        void FinishDirectoryCore(string directory)
        {
            getToken().ThrowIfCancellationRequested();
            var skipped = completedDirectories?.Contains(directory) == true ||
                FolderExclusionRules.IsExcluded(directory, exclusions, inclusions);
            var remaining = skipped
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>((string.Equals(activeDirectory, directory,
                    StringComparison.OrdinalIgnoreCase) ? known! :
                    LoadDirectory(directory)).Keys,
                    StringComparer.OrdinalIgnoreCase);
            activeDirectory = null;
            known = null;
            onDirectoryComplete(directory, remaining);
        }
        using var iterator = FolderScanner.EnumerateIncludedFiles(scanRoot, recursive,
            exclusions, inclusions, CancellationToken.None,
            completedDirectories: completedDirectories, preferredDirectories: preferredDirectories,
            onDirectoryComplete: FinishDirectory, onFileInfo: file => entry = file,
            reportCompletedDirectories: true).GetEnumerator();
        try
        {
            while (true)
            {
                var listingStart = Stopwatch.GetTimestamp();
                var boundaryBefore = boundaryInsideListing;
                bool next;
                try { next = iterator.MoveNext(); }
                finally
                {
                    listing += Stopwatch.GetTimestamp() - listingStart -
                        (boundaryInsideListing - boundaryBefore);
                }
                if (!next) { complete = true; break; }
                var path = iterator.Current;
                getToken().ThrowIfCancellationRequested();
                if (path.Length == 0) continue;
                entries++;
                if (!CatalogMediaFormats.IsSupported(path)) continue;
                supported++;
                var compareStart = Stopwatch.GetTimestamp();
                var catalogBefore = catalog;
                var stampBefore = stamps;
                Difference? difference = null;
                try
                {
                    var file = entry ?? throw new InvalidOperationException("Missing directory entry.");
                    var directory = file.DirectoryName ?? scanRoot;
                    if (!string.Equals(activeDirectory, directory, StringComparison.OrdinalIgnoreCase))
                    {
                        known = LoadDirectory(directory);
                        activeDirectory = directory;
                    }
                    if (!known!.Remove(path, out var old))
                        difference = new Difference(path, true, false){DiagnosticReason=DescribeDifference(root,null,file),Origins=AutomaticChangeOrigin.InventoryNew};
                    else
                    {
                        var stampStart = Stopwatch.GetTimestamp();
                        try
                        {
                            if (IsChanged(root, old, file))
                                difference = new Difference(path,false,old.NeedsDecoderRetry||CreationChanged(root,old,file)){DiagnosticReason=DescribeDifference(root,old,file),Origins=InventoryOrigins(root,old,file)};
                        }
                        finally { stamps += Stopwatch.GetTimestamp() - stampStart; }
                    }
                    if (difference is null) onUnchanged(directory);
                }
                finally
                {
                    comparing += Stopwatch.GetTimestamp() - compareStart -
                        (catalog - catalogBefore) - (stamps - stampBefore);
                }
                if (difference is not null)
                {
                    differences++;
                    if (differences == 1)
                        PCasaDiagnostics.WriteMessage("Scan.InventoryFirstDifference",
                            $"Measurement={measurement}; Root={scanRoot}; Entries={entries}; " +
                            $"ListingMs={Ms(listing):F1}; CatalogMs={Ms(catalog):F1}; " +
                            $"CompareMs={Ms(comparing):F1}; StampMs={Ms(stamps):F1}; " +
                            $"DirectoryCompletionMs={Ms(directoryCompletion):F1}");
                    // Do not time the image processing while this iterator is suspended.
                    yield return difference;
                }
            }
        }
        finally
        {
            PCasaDiagnostics.WriteMessage("Scan.InventoryTiming",
                $"Measurement={measurement}; Root={scanRoot}; Complete={complete}; " +
                $"Entries={entries}; Supported={supported}; Differences={differences}; Directories={directories}; " +
                $"ListingMs={Ms(listing):F1}; CatalogMs={Ms(catalog):F1}; " +
                $"CompareMs={Ms(comparing):F1}; StampMs={Ms(stamps):F1}; " +
                $"DirectoryCompletionMs={Ms(directoryCompletion):F1}");
        }
    }

    // A P4 scan owns a durable directory frontier, independent of scheduler
    // attempts. The active native enumeration is retained across cooperative
    // yields; across process restarts only the unfinished directory is read
    // again. No decoder or source-file open belongs to this path.
    internal sealed class ReviewCursor : IDisposable
    {
        internal readonly long Generation,Epoch;
        internal readonly string Directory;
        internal readonly IEnumerator<FileSystemInfo> Entries;
        internal readonly Dictionary<string,FileStamp> Remaining;
        internal readonly List<string> Children=new();
        internal readonly List<BackgroundFolderChange> Changes=new();
        internal int Checked;
        internal bool Ended;
        internal bool Present=true;
        internal ReviewCursor(long generation,long epoch,string directory,
            IEnumerator<FileSystemInfo> entries,Dictionary<string,FileStamp> remaining)
        {Generation=generation;Epoch=epoch;Directory=directory;Entries=entries;Remaining=remaining;}
        public void Dispose()=>Entries.Dispose();
    }

    public CatalogInventoryCheckResult CheckRoot(MonitoredFolder root,long generation,long epoch,
        IReadOnlyCollection<string> exclusions,IReadOnlyCollection<string> inclusions,
        CancellationToken token,FolderScanner.ScanResumeState resume,Action<int,string>? progress=null,Action? checkpoint=null)
    {
        var scanRoot=FolderExclusionRules.Normalize(root.LocalPath);
        using var db=database.OpenConnection();
        Microsoft.Data.Sqlite.SqliteCommand Command(string sql,Microsoft.Data.Sqlite.SqliteTransaction? tx=null)
        {
            var c=db.CreateCommand();c.Transaction=tx;c.CommandText=sql;
            c.Parameters.AddWithValue("$id",root.Id);c.Parameters.AddWithValue("$generation",generation);
            c.Parameters.AddWithValue("$epoch",epoch);return c;
        }
        token.ThrowIfCancellationRequested();
        using(var admission=database.EnterCatalogWrite(token:token))
        using(var tx=db.BeginTransaction())
        {
            using var seed=Command("""
                DELETE FROM scan_review_frontier WHERE root_id=$id AND
                    (generation!=$generation OR epoch!=$epoch);
                INSERT OR IGNORE INTO scan_review_frontier(root_id,generation,epoch,directory)
                    VALUES($id,$generation,$epoch,$root);
                """,tx);
            seed.Parameters.AddWithValue("$root",scanRoot);seed.ExecuteNonQuery();tx.Commit();
        }
        if(resume.RootReviewCursor is { } stale&&(stale.Generation!=generation||stale.Epoch!=epoch))
        {stale.Dispose();resume.RootReviewCursor=null;}
        int count;
        using(var total=Command("SELECT COALESCE(SUM(checked_files),0) FROM scan_review_frontier WHERE root_id=$id AND generation=$generation AND epoch=$epoch"))
            count=Convert.ToInt32(total.ExecuteScalar());
        int completed=0;
        try
        {
            while(true)
            {
                token.ThrowIfCancellationRequested();
                string? directory;
                using(var next=Command("""
                    SELECT directory FROM scan_review_frontier WHERE root_id=$id AND generation=$generation
                    AND epoch=$epoch AND completed=0 ORDER BY directory LIMIT 1
                    """))directory=next.ExecuteScalar() as string;
                if(directory is null)break;
                var state=resume.RootReviewCursor;
                if(state is null||!string.Equals(state.Directory,directory,StringComparison.OrdinalIgnoreCase))
                {
                    state?.Dispose();resume.RootReviewCursor=null;
                    var excluded=FolderExclusionRules.IsExcluded(directory,exclusions,inclusions);
                    // An old frontier can still contain a directory alias.
                    // Do not traverse or reconcile it as a physical subtree.
                    if(!string.Equals(directory,scanRoot,StringComparison.OrdinalIgnoreCase)&&
                        Directory.Exists(directory)&&!FolderScanner.IsInventoryDirectory(new DirectoryInfo(directory)))
                    {
                        using var admission=database.EnterCatalogWrite(token:token);
                        using var skip=Command("UPDATE scan_review_frontier SET completed=2,checked_files=0,changes_json='[]' WHERE root_id=$id AND generation=$generation AND epoch=$epoch AND directory=$directory");
                        skip.Parameters.AddWithValue("$directory",directory);skip.ExecuteNonQuery();
                        continue;
                    }
                    var known=excluded?new Dictionary<string,FileStamp>(StringComparer.OrdinalIgnoreCase)
                        :ReadDirectory(database,root.Id,directory,token);
                    state=new ReviewCursor(generation,epoch,directory,
                        FolderScanner.EnumerateDirectoryEntries(directory,FolderScanner.InventoryEnumerationOptions()).GetEnumerator(),known);
                    resume.RootReviewCursor=state;
                }
                bool skipFiles=FolderExclusionRules.IsExcluded(directory,exclusions,inclusions);
                while(!state.Ended)
                {
                    token.ThrowIfCancellationRequested();
                    bool more;
                    try{more=state.Entries.MoveNext();}
                    catch(IOException)
                    {
                        // Only a successfully read parent can prove a child
                        // disappeared. Offline or inaccessible is not missing.
                        var parent=Path.GetDirectoryName(directory);
                        if(parent is null||directory==scanRoot||!Directory.Exists(parent)||
                            FolderScanner.EnumerateDirectoryEntries(parent,FolderScanner.InventoryEnumerationOptions())
                                .Any(x=>string.Equals(x.FullName,directory,StringComparison.OrdinalIgnoreCase)))throw;
                        state.Present=false;state.Remaining.Clear();state.Children.Clear();state.Changes.Clear();state.Checked=0;more=false;
                    }
                    if(!more){state.Ended=true;break;}
                    var entry=state.Entries.Current;
                    if(entry is DirectoryInfo child)
                    {
                        if(!FolderExclusionRules.IsExcluded(child.FullName,exclusions,inclusions)||
                            FolderExclusionRules.MayContainIncludedDescendant(child.FullName,inclusions))
                            state.Children.Add(FolderExclusionRules.Normalize(child.FullName));
                    }
                    else if(!skipFiles&&entry is FileInfo stage&&CatalogMediaFormats.IsInternalMetadataStagingPath(stage.FullName))
                        JpegStagingLease.TryCleanup(stage);
                    else if(!skipFiles&&entry is FileInfo file&&CatalogMediaFormats.IsSupported(file.FullName))
                    {
                        state.Checked++;
                        if(!state.Remaining.Remove(file.FullName,out var old)||IsChanged(root,old,file))
                            state.Changes.Add(new BackgroundFolderChange(root.Id,file.FullName,BackgroundFolderChangeKind.ScanFile,false,
                                ForceExifRefresh:old is not null&&(old.NeedsDecoderRetry||CreationChanged(root,old,file))){DiagnosticReason=DescribeDifference(root,old,file),Origins=InventoryOrigins(root,old,file)});
                        if(state.Checked%128==0){progress?.Invoke(count+state.Checked,directory);checkpoint?.Invoke();}
                    }
                }
                token.ThrowIfCancellationRequested();
                // Remaining known filenames are deletions only at a complete
                // directory boundary. The parent/child frontier and the
                // differences are committed atomically, before another yield.
                var changes=state.Changes.Concat(state.Remaining.Keys.Select(path=>
                    InventoryRemoval(root.Id,path))).ToArray();
                using(var admission=database.EnterCatalogWrite(token:token))
                using(var tx=db.BeginTransaction())
                {
                    using(var fence=Command("""
                        SELECT EXISTS(SELECT 1 FROM monitored_folders m JOIN scheduler_sources s
                            ON s.canonical_path=m.canonical_path WHERE m.id=$id AND s.generation=$generation
                            AND s.scan_epoch=$epoch AND s.desired_present=1)
                        """,tx))
                        if(Convert.ToInt32(fence.ExecuteScalar())==0)throw new OperationCanceledException("Review source changed.");
                    using(var done=Command("""
                        UPDATE scan_review_frontier SET completed=$state,checked_files=$count,changes_json=$changes
                        WHERE root_id=$id AND generation=$generation AND epoch=$epoch AND directory=$directory
                        """,tx))
                    {
                        done.Parameters.AddWithValue("$state",state.Present?1:2);
                        done.Parameters.AddWithValue("$count",state.Checked);
                        done.Parameters.AddWithValue("$changes",System.Text.Json.JsonSerializer.Serialize(changes));
                        done.Parameters.AddWithValue("$directory",directory);done.ExecuteNonQuery();
                    }
                    using(var add=Command("""
                        INSERT OR IGNORE INTO scan_review_frontier(root_id,generation,epoch,directory)
                        VALUES($id,$generation,$epoch,$directory)
                        """,tx))
                    {
                        var value=add.Parameters.Add("$directory",Microsoft.Data.Sqlite.SqliteType.Text);
                        foreach(var child in state.Children){value.Value=child;add.ExecuteNonQuery();}
                    }
                    tx.Commit();
                }
                count+=state.Checked;completed++;resume.ImageFilesSeen=count;
                state.Dispose();resume.RootReviewCursor=null;
                progress?.Invoke(count,directory);
                checkpoint?.Invoke();
            }
            var visited=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var results=new List<BackgroundFolderChange>();
            using(var rows=Command("""
                SELECT directory,completed,changes_json FROM scan_review_frontier
                WHERE root_id=$id AND generation=$generation AND epoch=$epoch
                """))
            using(var reader=rows.ExecuteReader())
                while(reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if(reader.GetInt32(1)==1)visited.Add(reader.GetString(0));
                    results.AddRange(System.Text.Json.JsonSerializer.Deserialize<BackgroundFolderChange[]>(reader.GetString(2))??[]);
                }
            return FinishCheck(root,scanRoot,exclusions,inclusions,token,progress,count,visited,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),results);
        }
        finally
        {
            PCasaDiagnostics.WriteMessage("Scan.ReviewFrontier",$"Root={scanRoot}; Checked={count}; NewCompletedDirectories={completed}; ActiveDirectory={resume.RootReviewCursor?.Directory??"(none)"}");
        }
    }

    public CatalogInventoryCheckResult Check(MonitoredFolder root,
        IReadOnlyCollection<string> exclusions,
        IReadOnlyCollection<string> inclusions,
        CancellationToken token, Action<int, string>? progress = null,
        string? selectedDirectory = null,
        Action<BackgroundFolderChange>? importNewImmediately = null)
    {
        var scanRoot = Path.GetFullPath(selectedDirectory ?? root.LocalPath);
        if (!FolderExclusionRules.IsAtOrBelow(scanRoot, root.LocalPath))
            throw new ArgumentException("Inventory outside monitored root.");
        var changes = new List<BackgroundFolderChange>();
        var added = new List<BackgroundFolderChange>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Count(string directory)
        {
            if (++count % 128 == 0) progress?.Invoke(count, directory);
        }
        foreach (var difference in EnumerateDifferences(database, root, scanRoot, true,
            exclusions, inclusions, () => token, Count,
            (directory, remaining) =>
            {
                visited.Add(FolderExclusionRules.Normalize(directory));
                missing.UnionWith(remaining);
            }))
        {
            Count(Path.GetDirectoryName(difference.Path) ?? scanRoot);
            var change = new BackgroundFolderChange(root.Id, difference.Path,
                BackgroundFolderChangeKind.ScanFile, false,
                ForceExifRefresh: difference.ForceExifRefresh){DiagnosticReason=difference.DiagnosticReason,Origins=difference.Origins};
            if (!difference.IsNew) changes.Add(change);
            else if (importNewImmediately is not null) importNewImmediately(change);
            else added.Add(change);
        }

        added.AddRange(changes);
        return FinishCheck(root,scanRoot,exclusions,inclusions,token,progress,count,visited,missing,added);
    }

    private CatalogInventoryCheckResult FinishCheck(MonitoredFolder root,string scanRoot,
        IReadOnlyCollection<string> exclusions,IReadOnlyCollection<string> inclusions,
        CancellationToken token,Action<int,string>? progress,int count,HashSet<string> visited,
        HashSet<string> missing,List<BackgroundFolderChange> changes)
    {
        // An inaccessible or interrupted traversal never reaches this point.
        // Missing subtrees are submitted at their highest missing ancestor
        // so the existing removal handler can revalidate its reachable parent.
        // Only directory names are needed to find missing subtrees.
        var catalogDirectories = new List<string>();
        using (var db = database.OpenConnection())
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT local_path FROM photo_folders WHERE monitored_folder_id=$id;";
            cmd.Parameters.AddWithValue("$id", root.Id);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                catalogDirectories.Add(reader.GetString(0));
            }
        }
        foreach (var path in catalogDirectories)
        {
            token.ThrowIfCancellationRequested();
            if (!FolderExclusionRules.IsAtOrBelow(path, scanRoot) ||
                FolderExclusionRules.IsExcluded(path, exclusions, inclusions) ||
                visited.Contains(FolderExclusionRules.Normalize(path))) continue;
            var candidate = path;
            var parent = Path.GetDirectoryName(candidate);
            while (parent is not null &&
                   FolderExclusionRules.IsAtOrBelow(parent, scanRoot) &&
                   !visited.Contains(FolderExclusionRules.Normalize(parent)))
            {
                candidate = parent;
                parent = Path.GetDirectoryName(candidate);
            }
            if (parent is not null && visited.Contains(FolderExclusionRules.Normalize(parent)))
                missing.Add(candidate);
        }
        if (!Directory.Exists(scanRoot))
            throw new DirectoryNotFoundException(scanRoot);
        token.ThrowIfCancellationRequested();
        foreach (var path in missing)
            changes.Add(InventoryRemoval(root.Id,path));
        progress?.Invoke(count, scanRoot);
        return new CatalogInventoryCheckResult(count, changes);
    }
}
