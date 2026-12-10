using System.IO;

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
            using var output = new FileStream(path, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan);
            var copied=ContentHashService.Copy(input,output,true,token);
            if(copied.Length!=expectedLength)
                throw new IOException("Source length changed during snapshot: " + original);
            var flush=System.Diagnostics.Stopwatch.StartNew();
            output.Flush();
            return new ScanSourceSnapshot(path,copied.Fingerprint!,copied.ReadMilliseconds,
                copied.HashMilliseconds,copied.WriteMilliseconds+flush.ElapsedMilliseconds);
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
