using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace PCasa.App.Services;

// One owner for whole-source SHA-256 and verified metadata transitions.
// Format-specific integrity and decoded-pixel digests are different domains.
internal static class ContentHashService
{
    internal sealed record Transfer(byte[]? Fingerprint,long Length,long ReadMilliseconds,long HashMilliseconds,long WriteMilliseconds);

    internal static byte[] Hash(Stream input,CancellationToken token=default)
        => SHA256.HashDataAsync(input,token).AsTask().GetAwaiter().GetResult();

    internal static byte[] HashFile(string path,CancellationToken token=default)
    {
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,
            1024*1024,FileOptions.SequentialScan);
        return Hash(input,token);
    }

    // Hash the same bytes actually copied. Callers own the stream leases
    // and destination durability policy; no additional source pass.
    internal static Transfer Copy(Stream input,Stream output,bool fingerprint,CancellationToken token,
        Action<long,int>? progress=null)
    {
        using var hash=fingerprint?IncrementalHash.CreateHash(HashAlgorithmName.SHA256):null;
        var buffer=ArrayPool<byte>.Shared.Rent(1024*1024);
        var clock=Stopwatch.StartNew();
        long read=0,hashed=0,write=0,length=0;
        try
        {
            while(true)
            {
                token.ThrowIfCancellationRequested();
                var start=clock.ElapsedTicks;
                var count=input.ReadAsync(buffer.AsMemory(0,1024*1024),token).AsTask().GetAwaiter().GetResult();
                read+=clock.ElapsedTicks-start;
                if(count==0)break;
                start=clock.ElapsedTicks;
                hash?.AppendData(buffer,0,count);
                hashed+=clock.ElapsedTicks-start;
                start=clock.ElapsedTicks;
                output.Write(buffer,0,count);
                write+=clock.ElapsedTicks-start;
                length+=count;
                progress?.Invoke(length,count);
            }
            token.ThrowIfCancellationRequested();
            var final=clock.ElapsedTicks;
            var digest=hash?.GetHashAndReset();
            hashed+=clock.ElapsedTicks-final;
            long Ms(long ticks)=>ticks*1000/Stopwatch.Frequency;
            return new Transfer(digest,length,Ms(read),Ms(hashed),Ms(write));
        }
        finally {ArrayPool<byte>.Shared.Return(buffer);}
    }

    internal static bool RecordVerifiedHash(SqliteConnection db,SqliteTransaction tx,
        long imageId,FileInfo after,OriginalFileMutationReceipts.MetadataHashProof? proof)
    {
        if(proof is null||proof.Before.Length!=32||proof.After.Length!=32||
            !string.Equals(Path.GetFullPath(proof.Path),after.FullName,StringComparison.OrdinalIgnoreCase))
        {
            // A confirmed metadata mutation may have a transport without
            // a complete proof. Do not silently leave an existing hash
            // representing the pre-edit bytes while advancing its stamps.
            // Legacy un-hashed entries are NOT globally scheduled here.
            using var pending=db.CreateCommand();pending.Transaction=tx;
            pending.CommandText="""
                INSERT OR IGNORE INTO metadata_hash_verification(image_id)
                SELECT id FROM images WHERE id=$id AND length(content_sha256)=32;
                """;
            pending.Parameters.AddWithValue("$id",imageId);
            if(pending.ExecuteNonQuery()==1)
                PCasaDiagnostics.WriteMessage("Metadata.HashBaseline",
                    $"ImageId={imageId}; Reason=MissingWriteProof; File={after.FullName}");
            return false;
        }
        using var guard=db.CreateCommand();guard.Transaction=tx;
        guard.CommandText="""
            INSERT INTO metadata_hash_transition(image_id,old_hash,new_hash)
            SELECT id,$before,$after FROM images WHERE id=$id AND content_sha256=$before
                AND file_size=$size AND modified_utc_ticks=$ticks
            ON CONFLICT(image_id) DO UPDATE SET old_hash=excluded.old_hash,new_hash=excluded.new_hash;
            """;
        guard.Parameters.AddWithValue("$id",imageId);
        guard.Parameters.AddWithValue("$before",proof.Before);
        guard.Parameters.AddWithValue("$after",proof.After);
        guard.Parameters.AddWithValue("$size",after.Length);
        guard.Parameters.AddWithValue("$ticks",after.LastWriteTimeUtc.Ticks);
        if(guard.ExecuteNonQuery()!=1)
        {
            using var state=db.CreateCommand();state.Transaction=tx;
            state.CommandText="SELECT CASE WHEN content_sha256 IS NULL THEN 'NULL' ELSE hex(content_sha256) END,file_size,modified_utc_ticks FROM images WHERE id=$id";
            state.Parameters.AddWithValue("$id",imageId);
            string indexed;
            using(var row=state.ExecuteReader())
                indexed=row.Read()?$"Hash={row.GetString(0)}; Size={row.GetInt64(1)}; Modified={row.GetInt64(2)}":"missing";
            // Updating stamps after a successful metadata write otherwise
            // hides the old hash discrepancy from every later inventory.
            // Persist precisely this image's unresolved verification.
            state.CommandText="INSERT OR IGNORE INTO metadata_hash_verification(image_id) SELECT id FROM images WHERE id=$id";
            state.ExecuteNonQuery();
            PCasaDiagnostics.WriteMessage("Metadata.HashBaseline",
                $"ImageId={imageId}; Reason={(indexed.StartsWith("Hash=NULL;",StringComparison.Ordinal)||indexed.StartsWith("Hash=;",StringComparison.Ordinal)?"MissingReference":"UnmatchedReference")}; Indexed=({indexed}); VerifiedBefore={Convert.ToHexString(proof.Before)}; VerifiedAfter={Convert.ToHexString(proof.After)}; Size={after.Length}; Modified={after.LastWriteTimeUtc.Ticks}; File={after.FullName}; Refused unproven transition.");
            return false;
        }
        guard.CommandText="""
            UPDATE images SET content_sha256=$after WHERE id=$id AND content_sha256=$before;
            DELETE FROM metadata_hash_transition WHERE image_id=$id;
            """;
        guard.ExecuteNonQuery();
        return true;
    }

}
