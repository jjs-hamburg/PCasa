using System.IO;
using System.Security.Cryptography;

namespace PCasa.App.Services;

// A single local, short-lived copy of a network JPEG. Hash and copy use
// the same sequential read. The caller retains the original read lease.
internal sealed class ScanSourceSnapshot : IDisposable
{
    private static string Root => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PCasa", "scan-source-snapshots");
    public string Path { get; }
    public byte[] Fingerprint { get; }
    public long ReadMilliseconds { get; }
    public long HashMilliseconds { get; }
    public long WriteMilliseconds { get; }

    private ScanSourceSnapshot(string path, byte[] fingerprint,long readMs,long hashMs,long writeMs)
    {
        Path = path;
        Fingerprint = fingerprint;
        ReadMilliseconds=readMs;HashMilliseconds=hashMs;WriteMilliseconds=writeMs;
    }

    public static ScanSourceSnapshot Create(Stream input, string original,
        long expectedLength, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Root);
        var path = System.IO.Path.Combine(Root, Guid.NewGuid().ToString("N") +
            System.IO.Path.GetExtension(original));
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var output = new FileStream(path, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan);
            // Larger reads can reduce per-request overhead on high-latency SMB.
            // Still exactly one byte stream and the original full SHA-256.
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1024 * 1024);
            var clock=System.Diagnostics.Stopwatch.StartNew();
            long readTicks=0,hashTicks=0,writeTicks=0;
            long length = 0;
            try
            {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var start=clock.ElapsedTicks;
                var count = input.ReadAsync(buffer.AsMemory(0,1024*1024), token)
                    .AsTask().GetAwaiter().GetResult();
                readTicks+=clock.ElapsedTicks-start;
                if (count == 0) break;
                start=clock.ElapsedTicks;
                hash.AppendData(buffer, 0, count);
                hashTicks+=clock.ElapsedTicks-start;
                start=clock.ElapsedTicks;
                output.Write(buffer, 0, count);
                writeTicks+=clock.ElapsedTicks-start;
                length += count;
            }
            token.ThrowIfCancellationRequested();
            if (length != expectedLength)
                throw new IOException("Source length changed during snapshot: " + original);
            var finalStart=clock.ElapsedTicks;
            var digest=hash.GetHashAndReset();
            hashTicks+=clock.ElapsedTicks-finalStart;
            finalStart=clock.ElapsedTicks;
            output.Flush();
            writeTicks+=clock.ElapsedTicks-finalStart;
            long Milliseconds(long ticks)=>ticks*1000/System.Diagnostics.Stopwatch.Frequency;
            return new ScanSourceSnapshot(path,digest,Milliseconds(readTicks),Milliseconds(hashTicks),Milliseconds(writeTicks));
            }
            finally{System.Buffers.ArrayPool<byte>.Shared.Return(buffer);}
        }
        catch
        {
            Delete(path);
            throw;
        }
    }

    public void Dispose() => Delete(Path);

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { PCasaDiagnostics.Write("Scan.SnapshotCleanup", ex); }
    }

    // Interactive startup owns the global single-instance mutex, so no
    // running import can own a leftover copy from a previous process.
    public static void CleanAbandoned()
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            foreach (var file in Directory.EnumerateFiles(Root))
                Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { PCasaDiagnostics.Write("Scan.SnapshotCleanup", ex); }
    }
}
