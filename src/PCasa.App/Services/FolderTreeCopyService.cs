using System.IO;
using System.Diagnostics;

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

    public static void Materialize(string source,string target,string key,bool published,Action markPublished,CancellationToken token,
        Action<int,string>? progress=null)
    {
        var clock=Stopwatch.StartNew();
        int copied=0;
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
            PCasaDiagnostics.WriteMessage("Folder.CopyPreparation",
                $"Key={key}; Source={source}; Target={target}; ElapsedMs={clock.ElapsedMilliseconds}");
            CopyTree(source,stage,markerName,token,key,entry=>
            {
                copied++;
                progress?.Invoke(copied,entry);
            });
            token.ThrowIfCancellationRequested();
            var copyMs=clock.ElapsedMilliseconds;
            // The final directory becomes visible atomically on its own
            // volume. Directory.Move never overwrites an existing target.
            Directory.Move(stage,target);
            var renameMs=clock.ElapsedMilliseconds-copyMs;
            var beforeReceipt=clock.ElapsedMilliseconds;
            markPublished();
            var receiptMs=clock.ElapsedMilliseconds-beforeReceipt;
            FinalizeTarget();
            PCasaDiagnostics.WriteMessage("Folder.CopyMaterialized",
                $"Key={key}; Files={copied}; BeforePublishMs={copyMs}; RenameMs={renameMs}; ReceiptMs={receiptMs}; TotalMs={clock.ElapsedMilliseconds}");
        }
        catch(Exception ex)
        {
            PCasaDiagnostics.WriteMessage("Folder.CopyInterrupted",
                $"Key={key}; Files={copied}; ElapsedMs={clock.ElapsedMilliseconds}; Cause={ex.GetType().Name}");
            if(Owns(stage))
            {
                try{DeleteOwnedStage(stage);}
                catch(Exception cleanupError){PCasaDiagnostics.Write("Folder.CopyStageCleanup",cleanupError);}
            }
            throw;
        }
    }

    private static void CopyTree(string source,string target,string markerName,CancellationToken token,
        string key,Action<string> completed)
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
                CopyTree(entry,destination,markerName,token,key,completed);
            }
            else
            {
                // Keep native copy semantics (including additional Windows
                // streams) until a measured replacement can prove equivalence.
                // Hold the original read share through independent verification.
                var clock=Stopwatch.StartNew();
                using var input=new FileStream(entry,FileMode.Open,FileAccess.Read,FileShare.Read);
                long openMs=clock.ElapsedMilliseconds;
                File.Copy(entry,destination,overwrite:false);
                long copyMs=clock.ElapsedMilliseconds-openMs;
                token.ThrowIfCancellationRequested();
                long stampStart=clock.ElapsedMilliseconds;
                // Preserve both stamps used by the catalog revision, rather
                // than letting a cross-volume copy look like a changed photo.
                var copiedAttributes=File.GetAttributes(destination);
                if((copiedAttributes&FileAttributes.ReadOnly)!=0)
                    File.SetAttributes(destination,copiedAttributes&~FileAttributes.ReadOnly);
                File.SetCreationTimeUtc(destination,File.GetCreationTimeUtc(entry));
                File.SetLastWriteTimeUtc(destination,File.GetLastWriteTimeUtc(entry));
                File.SetAttributes(destination,copiedAttributes);
                long stampMs=clock.ElapsedMilliseconds-stampStart;
                using var output=new FileStream(destination,FileMode.Open,FileAccess.Read,FileShare.Read);
                if(input.Length!=output.Length)
                    throw new IOException("Folder copy verification failed: "+entry);
                long hashStart=clock.ElapsedMilliseconds;
                var sourceHash=ContentHashService.Hash(input,token);
                long sourceHashMs=clock.ElapsedMilliseconds-hashStart;
                hashStart=clock.ElapsedMilliseconds;
                var targetHash=ContentHashService.Hash(output,token);
                long targetHashMs=clock.ElapsedMilliseconds-hashStart;
                if(!sourceHash.SequenceEqual(targetHash))
                    throw new IOException("Folder copy verification failed: "+entry);
                PCasaDiagnostics.WriteMessage("Folder.CopyFileTiming",
                    $"Key={key}; File={entry}; Bytes={input.Length}; OpenMs={openMs}; CopyMs={copyMs}; StampMs={stampMs}; SourceHashMs={sourceHashMs}; TargetHashMs={targetHashMs}; TotalMs={clock.ElapsedMilliseconds}");
                completed(entry);
            }
        }
    }

    // Deterministic sibling on the source volume. Reserved names never
    // enter gallery inventory or Explorer's temporary projection.
    public static string QuarantinePath(string source,string key)
    {
        var id=key.Split(':').Last();
        if(!Guid.TryParseExact(id,"N",out _))throw new InvalidDataException("Invalid move identity.");
        return Path.Combine(Path.GetDirectoryName(source)!,Prefix+id+Suffix);
    }

    public static void VerifyTrees(string source,string target,CancellationToken token)
    {
        RejectLinkedAncestors(source);RejectLinkedAncestors(target);
        var left=Directory.EnumerateFileSystemEntries(source).ToDictionary(p=>Path.GetFileName(p)!,StringComparer.OrdinalIgnoreCase);
        var right=Directory.EnumerateFileSystemEntries(target).ToDictionary(p=>Path.GetFileName(p)!,StringComparer.OrdinalIgnoreCase);
        if(!left.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(right.Keys))
            throw new IOException("Folder contents changed during transfer: "+source);
        foreach(var (name,path) in left)
        {
            token.ThrowIfCancellationRequested();
            var other=right[name];
            var a=File.GetAttributes(path);var b=File.GetAttributes(other);
            if(((a|b)&FileAttributes.ReparsePoint)!=0||(a&FileAttributes.Directory)!=(b&FileAttributes.Directory))
                throw new IOException("Folder transfer contains changed or linked entry: "+path);
            if((a&FileAttributes.Directory)!=0)VerifyTrees(path,other,token);
            else VerifyFile(path,other,token,delete:false);
        }
    }

    private static void VerifyFile(string source,string target,CancellationToken token,bool delete)
    {
        token.ThrowIfCancellationRequested();
        using var input=new FileStream(source,FileMode.Open,FileAccess.Read,delete?FileShare.Read|FileShare.Delete:FileShare.Read);
        using var output=new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length!=output.Length||
           !ContentHashService.Hash(input,token).SequenceEqual(
                ContentHashService.Hash(output,token)))
            throw new IOException("Source and destination differ: "+source);
        if(delete)
        {
            token.ThrowIfCancellationRequested();
            if((File.GetAttributes(source)&FileAttributes.ReadOnly)!=0)
                File.SetAttributes(source,File.GetAttributes(source)&~FileAttributes.ReadOnly);
            File.Delete(source);
        }
    }

    // Only delete a quarantined source entry if the corresponding target
    // is still present and byte-identical. Partial cleanup can be replayed:
    // the remaining source is a subset, never a license to delete the target.
    public static void RemoveVerifiedSource(string source,string target,CancellationToken token)
    {
        RejectLinkedAncestors(source);RejectLinkedAncestors(target);
        foreach(var path in Directory.EnumerateFileSystemEntries(source))
        {
            token.ThrowIfCancellationRequested();
            var other=Path.Combine(target,Path.GetFileName(path));
            var a=File.GetAttributes(path);var b=File.GetAttributes(other);
            if(((a|b)&FileAttributes.ReparsePoint)!=0||(a&FileAttributes.Directory)!=(b&FileAttributes.Directory))
                throw new IOException("Unverified cleanup entry: "+path);
            if((a&FileAttributes.Directory)!=0)RemoveVerifiedSource(path,other,token);
            else VerifyFile(path,other,token,delete:true);
        }
        token.ThrowIfCancellationRequested();
        if((File.GetAttributes(source)&FileAttributes.ReadOnly)!=0)
            File.SetAttributes(source,File.GetAttributes(source)&~FileAttributes.ReadOnly);
        Directory.Delete(source,false);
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
