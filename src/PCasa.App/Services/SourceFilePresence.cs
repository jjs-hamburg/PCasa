using System.IO;

namespace PCasa.App.Services;

public enum FilePresence { Present, ConfirmedMissing, Unknown }

/// <summary>
/// Shared filesystem truth policy for reconciliation. File.Exists() is
/// unsafe as negative evidence on SMB: it also returns false for some
/// access/network failures. Explicit missing-path errors plus a reachable
/// directory ancestor prove absence; everything else is uncertain.
/// </summary>
public static class SourceFilePresence
{
    // A vanished directory can also explain missing descendants. Require
    // explicit missing-path errors at every absent component and a reachable
    // directory ancestor within the still-present monitored root. Never
    // infer absence from an offline share, access denial, or missing root.
    public static FilePresence ProbeWithinRoot(string path,string monitoredRoot)
    {
        var root=FolderExclusionRules.Normalize(monitoredRoot);
        var current=FolderExclusionRules.Normalize(path);
        if(!FolderExclusionRules.IsAtOrBelow(current,root))return FilePresence.Unknown;
        var target=current;
        while(true)
        {
            try
            {
                var attributes=File.GetAttributes(current);
                if(string.Equals(current,target,StringComparison.OrdinalIgnoreCase))
                    return FilePresence.Present;
                if((attributes&FileAttributes.Directory)==0)return FilePresence.Unknown;
                return Directory.Exists(root)?FilePresence.ConfirmedMissing:FilePresence.Unknown;
            }
            catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if(string.Equals(current,root,StringComparison.OrdinalIgnoreCase))return FilePresence.Unknown;
                var parent=Path.GetDirectoryName(current);
                if(string.IsNullOrEmpty(parent)||!FolderExclusionRules.IsAtOrBelow(parent,root)||
                    string.Equals(parent,current,StringComparison.OrdinalIgnoreCase))return FilePresence.Unknown;
                current=parent;
            }
            catch(UnauthorizedAccessException){return FilePresence.Unknown;}
            catch(IOException){return FilePresence.Unknown;}
        }
    }

    public static FilePresence Probe(string path)
        => ProbeWithinRoot(path,Path.GetDirectoryName(Path.GetFullPath(path))??path);
}
