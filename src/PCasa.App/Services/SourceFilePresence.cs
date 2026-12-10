using System.IO;

namespace PCasa.App.Services;

public enum FilePresence { Present, ConfirmedMissing, Unknown }

/// <summary>
/// Shared filesystem truth policy for reconciliation. File.Exists() is
/// unsafe as negative evidence on SMB: it also returns false for some
/// access/network failures. Only an explicit FileNotFoundException inside
/// a reachable parent proves absence; everything else is uncertain.
/// </summary>
public static class SourceFilePresence
{
    public static FilePresence Probe(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return FilePresence.Present;
        }
        catch (FileNotFoundException)
        {
            // Positive attributes prove presence without a second network query.
            // A negative observation still requires a reachable parent.
            var parent=Path.GetDirectoryName(path);
            return !string.IsNullOrEmpty(parent)&&Directory.Exists(parent)
                ?FilePresence.ConfirmedMissing:FilePresence.Unknown;
        }
        catch (DirectoryNotFoundException) { return FilePresence.Unknown; }
        catch (UnauthorizedAccessException) { return FilePresence.Unknown; }
        catch (IOException) { return FilePresence.Unknown; }
    }
}
