using System.IO;
using System.Security.Cryptography;

namespace PCasa.App.Services;

// A copy is materialized in a uniquely owned, system-hidden staging tree.
// No original is ever removed by this service. A durable receipt is written
// before the target marker is removed, allowing replay after a process exit.
public static class FolderTreeCopyService
{
    private const string Prefix="PCasa-FolderCopy-";
    private const string Suffix=".pending";
    public static bool IsStagingPath(string path)
        => path.Split(new[]{Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar},StringSplitOptions.RemoveEmptyEntries)
            .Any(part=>part.Length==Prefix.Length+32+Suffix.Length&&part.StartsWith(Prefix,StringComparison.OrdinalIgnoreCase)&&part.EndsWith(Suffix,StringComparison.OrdinalIgnoreCase)&&
                Guid.TryParseExact(part.Substring(Prefix.Length,part.Length-Prefix.Length-Suffix.Length),"N",out _));

    public static void RejectLinkedAncestors(string path)
    {
        for(DirectoryInfo? directory=new DirectoryInfo(path);directory is not null;directory=directory.Parent)
            if((directory.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new IOException("Linked directory is not a supported transfer source or destination: "+directory.FullName);
    }

    public static void Materialize(string source,string target,string key,bool published,Action markPublished,CancellationToken token)
    {
        source=FolderExclusionRules.Normalize(source);target=FolderExclusionRules.Normalize(target);
        var parent=Path.GetDirectoryName(target)??throw new IOException("Invalid destination.");
        if(FolderExclusionRules.IsAtOrBelow(target,source)||IsStagingPath(source)||IsStagingPath(target))
            throw new IOException("Invalid folder destination.");
        var id=key.Split(':').Last();
        if(!Guid.TryParseExact(id,"N",out _))throw new InvalidDataException("Invalid copy identity.");
        var stage=Path.Combine(parent,Prefix+id+Suffix);
        var markerName="PCasa-FolderCopy-"+id+".receipt";
        string Marker(string path)=>Path.Combine(path,markerName);
        bool Owns(string path)=>Directory.Exists(path)&&
            (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0&&
            File.Exists(Marker(path))&&
            (File.GetAttributes(Marker(path))&FileAttributes.ReparsePoint)==0&&
            File.ReadAllText(Marker(path))==key;
        void FinalizeTarget()
        {
            // A published target is never replaced, even on retry.
            RejectLinkedAncestors(target);
            if(Owns(target))
            {
                // Clear staging attributes before removing the durable
                // proof; a crash between these operations can be retried.
                File.SetAttributes(target,File.GetAttributes(target)&~(FileAttributes.Hidden|FileAttributes.System));
                File.Delete(Marker(target));
            }
        }
        token.ThrowIfCancellationRequested();
        RejectLinkedAncestors(parent);
        if(published)
        {
            if(!Directory.Exists(target))throw new IOException("Published folder copy is no longer available.");
            FinalizeTarget();return;
        }
        if(Directory.Exists(target))
        {
            if(!Owns(target))throw new IOException("Destination folder already exists: "+target);
            markPublished();FinalizeTarget();return;
        }
        if(File.Exists(target))throw new IOException("Destination already exists: "+target);
        RejectLinkedAncestors(source);
        if(!Directory.Exists(source))throw new DirectoryNotFoundException(source);
        if(Directory.Exists(stage))
        {
            if(!Owns(stage))throw new IOException("Unverified folder copy staging directory: "+stage);
            DeleteOwnedStage(stage);
        }
        if(File.Exists(stage))throw new IOException("Staging collision: "+stage);
        Directory.CreateDirectory(stage);
        using(var marker=new FileStream(Marker(stage),FileMode.CreateNew,FileAccess.Write,FileShare.None))
        using(var writer=new StreamWriter(marker))writer.Write(key);
        File.SetAttributes(stage,File.GetAttributes(stage)|FileAttributes.Hidden|FileAttributes.System);
        try
        {
            CopyTree(source,stage,markerName,token);
            token.ThrowIfCancellationRequested();
            // The final directory becomes visible atomically on its own
            // volume. Directory.Move never overwrites an existing target.
            Directory.Move(stage,target);
            markPublished();
            FinalizeTarget();
        }
        catch
        {
            if(Owns(stage))
            {
                try{DeleteOwnedStage(stage);}
                catch(Exception ex){PCasaDiagnostics.Write("Folder.CopyStageCleanup",ex);}
            }
            throw;
        }
    }

    private static void CopyTree(string source,string target,string markerName,CancellationToken token)
    {
        foreach(var entry in Directory.EnumerateFileSystemEntries(source))
        {
            token.ThrowIfCancellationRequested();
            var name=Path.GetFileName(entry);
            var attributes=File.GetAttributes(entry);
            if((attributes&FileAttributes.ReparsePoint)!=0||IsStagingPath(entry)||
                string.Equals(name,markerName,StringComparison.OrdinalIgnoreCase))
                throw new IOException("Linked or reserved source entry: "+entry);
            var destination=Path.Combine(target,name);
            if((attributes&FileAttributes.Directory)!=0)
            {
                Directory.CreateDirectory(destination);
                CopyTree(entry,destination,markerName,token);
            }
            else
            {
                // Hold a read share for the entire copy and byte verification.
                using var input=new FileStream(entry,FileMode.Open,FileAccess.Read,FileShare.Read);
                File.Copy(entry,destination,overwrite:false);
                using var output=new FileStream(destination,FileMode.Open,FileAccess.Read,FileShare.Read);
                if(input.Length!=output.Length||
                   !SHA256.HashDataAsync(input,token).AsTask().GetAwaiter().GetResult().SequenceEqual(
                       SHA256.HashDataAsync(output,token).AsTask().GetAwaiter().GetResult()))
                    throw new IOException("Folder copy verification failed: "+entry);
            }
        }
    }

    private static void DeleteOwnedStage(string root)
    {
        // Never follow a junction/symlink during cleanup. All entries belong
        // to the private stage, not the original or the published target.
        var entries=new List<string>();
        var pending=new Stack<string>();pending.Push(root);
        while(pending.Count>0)
        {
            var path=pending.Pop();var attrs=File.GetAttributes(path);
            if((attrs&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked staging entry: "+path);
            entries.Add(path);
            if((attrs&FileAttributes.Directory)!=0)
                foreach(var child in Directory.EnumerateFileSystemEntries(path))pending.Push(child);
        }
        foreach(var path in entries)
        {
            var attrs=File.GetAttributes(path);
            if((attrs&FileAttributes.ReadOnly)!=0)File.SetAttributes(path,attrs&~FileAttributes.ReadOnly);
        }
        Directory.Delete(root,true);
    }
}
