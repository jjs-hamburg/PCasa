using Microsoft.Data.Sqlite;

namespace PCasa.App.Data;

// Content-addressed fingerprints: an image revision is verified by its
// already indexed whole-file SHA-256. A changed file cannot inherit a stale
// pixel hash, and identical original bytes share exactly one fingerprint.
internal static class PixelHashCatalog
{
    internal static byte[]? Read(SqliteConnection db,byte[] source,SqliteTransaction? tx=null)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT pixel_sha256 FROM pixel_hashes WHERE source_sha256=$source;";
        cmd.Parameters.AddWithValue("$source",source);
        return cmd.ExecuteScalar() as byte[];
    }

    internal static void Record(SqliteConnection db,SqliteTransaction? tx,byte[] source,byte[] pixels)
    {
        if(source.Length!=32||pixels.Length!=32)throw new ArgumentException("Invalid SHA-256 fingerprint.");
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="INSERT OR IGNORE INTO pixel_hashes(source_sha256,pixel_sha256) VALUES($source,$pixels);";
        cmd.Parameters.AddWithValue("$source",source);cmd.Parameters.AddWithValue("$pixels",pixels);
        cmd.ExecuteNonQuery();
    }

    internal static void RetainMetadataRevision(SqliteConnection db,SqliteTransaction tx,byte[] before,byte[] after)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            INSERT OR IGNORE INTO pixel_hashes(source_sha256,pixel_sha256)
            SELECT $after,pixel_sha256 FROM pixel_hashes WHERE source_sha256=$before;
            """;
        cmd.Parameters.AddWithValue("$before",before);cmd.Parameters.AddWithValue("$after",after);
        cmd.ExecuteNonQuery();
    }
}
