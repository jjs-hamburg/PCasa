using Microsoft.Data.Sqlite;

namespace PCasa.App.Data;

/// <summary>
/// One catalog-level notification; it has no dependency on WPF, folder-tree
/// state or scan progress. Only a fully committed image may be published.
/// Consumers choose independently when and how to update their own views.
/// </summary>
public static class CatalogChanges
{
    public static event Action? ImageCommitted;
    public static event Action<string, long>? ImageIndexed;
    // Membership changes without a new thumbnail (deletion, move, detach).
    // Delivered only after the owning SQLite transaction commits.
    public static event Action<long>? PhotoFolderChanged;

    // Portable XMP may change a RAW badge in a different directory from the
    // file being scanned. Deliver only confirmed endpoints after commit.
    public static event Action<IReadOnlyCollection<long>>? DerivationsChanged;

    internal static void PublishDerivationsChanged(IReadOnlyCollection<long> ids)
    {
        if(ids.Count==0||DerivationsChanged is not { } listeners)return;
        foreach(Action<IReadOnlyCollection<long>> listener in listeners.GetInvocationList())
        {
            try{listener(ids);}
            catch(Exception ex){System.Diagnostics.Debug.WriteLine(ex);}
        }
    }


    // Resolve the affected folders inside the metadata transaction. The
    // observer is called only after commit; no read of originals or NAS.
    internal static long[] AffectedPhotoFolders(SqliteConnection db,SqliteTransaction tx,
        IEnumerable<long> imageIds)
    {
        if(PhotoFolderChanged is null)return [];
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT DISTINCT i.photo_folder_id FROM images i
            WHERE i.id IN (SELECT value FROM json_each($ids))
            AND i.photo_folder_id IS NOT NULL;
            """;
        cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(imageIds.Distinct()));
        using var rows=cmd.ExecuteReader();
        var result=new List<long>();
        while(rows.Read())result.Add(rows.GetInt64(0));
        return result.ToArray();
    }

    internal static void PublishPhotoFoldersChanged(IEnumerable<long> ids)
    {
        foreach(var id in ids)PublishPhotoFolderChanged(id);
    }

    public static void PublishPhotoFolderChanged(long photoFolderId)
    {
        if(photoFolderId<=0 || PhotoFolderChanged is not { } listeners)return;
        foreach(Action<long> listener in listeners.GetInvocationList())
        {
            try{listener(photoFolderId);}
            catch(Exception ex){System.Diagnostics.Debug.WriteLine(ex);}
        }
    }
    // The host needs to distinguish an actual repair from a newly indexed
    // image. Older observers still receive the same committed notification.
    public static event Action<string,long,bool>? ImageIndexedWithRepair;

    public static void PublishImageIndexed(string canonicalPath, long photoFolderId,bool repaired=false)
    {
        var listeners = ImageIndexed;
        if(listeners is not null)
            foreach (Action<string, long> listener in listeners.GetInvocationList())
            {
                try { listener(canonicalPath, photoFolderId); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            }
        var detailed=ImageIndexedWithRepair;
        if(detailed is not null)
            foreach(Action<string,long,bool> listener in detailed.GetInvocationList())
            {
                try{listener(canonicalPath,photoFolderId,repaired);}
                catch(Exception ex){System.Diagnostics.Debug.WriteLine(ex);}
            }
    }


    public static void PublishImageCommitted()
    {
        // Subscribers are observers, not part of the SQLite commit.
        // A view failure must not roll back or interrupt an image scan.
        var listeners = ImageCommitted;
        if (listeners is null) return;
        foreach (Action listener in listeners.GetInvocationList())
        {
            try { listener(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        }
    }
}
