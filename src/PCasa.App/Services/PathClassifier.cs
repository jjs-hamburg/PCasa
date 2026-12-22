using System.IO;
using System.Runtime.InteropServices;

namespace PCasa.App.Services;

public sealed record PathClassification(string LocalPath, string CanonicalPath, bool IsNetwork);

public static class PathClassifier
{
    private const int UniversalNameInfoLevel = 1;
    private const int ErrorMoreData = 234;

    public static PathClassification Classify(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Der Ordnerpfad darf nicht leer sein.", nameof(path));
        }

        var normalizedInput = NormalizeLocalPath(path);

        // Mounted Unix volumes already expose native absolute paths.
        // Windows UNC resolution must never call mpr.dll on another host.
        if (!OperatingSystem.IsWindows())
            return new PathClassification(normalizedInput, normalizedInput, false);

        if (normalizedInput.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return new PathClassification(normalizedInput, NormalizeUncPath(normalizedInput), true);
        }

        var root = Path.GetPathRoot(normalizedInput);
        if (string.IsNullOrWhiteSpace(root))
        {
            return new PathClassification(normalizedInput, normalizedInput, false);
        }

        var drive = new DriveInfo(root);
        var type = drive.DriveType;
        if (type != DriveType.Network && type != DriveType.Unknown && type != DriveType.NoRootDirectory)
            return new PathClassification(normalizedInput, normalizedInput, false);

        // WNetGetUniversalName can fail for a mapped drive root even when
        // the connection itself is available. Resolve its drive mapping
        // independently, then append only the relative path.
        var unc = type == DriveType.Network ? TryGetUniversalName(normalizedInput) : null;
        if (unc is not null && !unc.StartsWith(@"\\", StringComparison.Ordinal)) unc = null;
        if (unc is null && root.Length >= 2 && root[1] == ':')
        {
            var remote = TryGetConnection(root[..2]);
            if (remote is not null)
                unc = CombineMappedPath(remote, normalizedInput[root.Length..]);
        }
        if (unc is null && type != DriveType.Network)
            return new PathClassification(normalizedInput, normalizedInput, false);
        return new PathClassification(
            normalizedInput,
            unc is null ? normalizedInput : NormalizeUncPath(unc),
            true);
    }

    private static string NormalizeLocalPath(string path)
    {
        var fullPath = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(fullPath);

        if (string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
        {
            return fullPath;
        }

        return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string NormalizeUncPath(string path)
        => path.Replace('/', '\\').TrimEnd('\\');

    private static string? TryGetUniversalName(string localPath)
    {
        var bufferSize = 0;
        var result = WNetGetUniversalName(localPath, UniversalNameInfoLevel, IntPtr.Zero, ref bufferSize);
        if (result != ErrorMoreData || bufferSize <= 0)
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            result = WNetGetUniversalName(localPath, UniversalNameInfoLevel, buffer, ref bufferSize);
            if (result != 0)
            {
                return null;
            }

            var info = Marshal.PtrToStructure<UniversalNameInfo>(buffer);
            return Marshal.PtrToStringUni(info.UniversalName);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static string CombineMappedPath(string remote, string relative)
    {
        var prefix = NormalizeUncPath(remote);
        var tail = relative.Replace('/', '\\').TrimStart('\\');
        return tail.Length == 0 ? prefix : prefix + "\\" + tail;
    }

    private static string? TryGetConnection(string drive)
    {
        var size = 1024;
        var buffer = new System.Text.StringBuilder(size);
        var result = WNetGetConnection(drive, buffer, ref size);
        if (result == ErrorMoreData && size > 0)
        {
            buffer = new System.Text.StringBuilder(size);
            result = WNetGetConnection(drive, buffer, ref size);
        }
        var remote = buffer.ToString();
        return result == 0 && remote.StartsWith(@"\\", StringComparison.Ordinal) ? remote : null;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName,
        System.Text.StringBuilder remoteName, ref int length);

    [StructLayout(LayoutKind.Sequential)]
    private struct UniversalNameInfo
    {
        public IntPtr UniversalName;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetUniversalName(
        string localPath,
        int infoLevel,
        IntPtr buffer,
        ref int bufferSize);
}
