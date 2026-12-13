using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;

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

    // Structural check only: safe on the WPF drag-over path. Actual parent
    // existence, reparse points, permissions and collisions are checked by
    // the worker and the existing owned staging/publication operations.
    public static bool CanCopyToParent(string source,string parent)
    {
        if(!Path.IsPathFullyQualified(source)||!Path.IsPathFullyQualified(parent))return false;
        source=FolderExclusionRules.Normalize(source);
        parent=FolderExclusionRules.Normalize(parent);
        return !string.IsNullOrEmpty(Path.GetFileName(source))&&
            !IsStagingPath(source)&&!IsStagingPath(parent)&&
            !FolderExclusionRules.IsAtOrBelow(parent,source)&&
            !string.Equals(Path.GetDirectoryName(source),parent,StringComparison.OrdinalIgnoreCase);
    }

    public static void RejectLinkedAncestors(string path)
    {
        for(DirectoryInfo? directory=new DirectoryInfo(path);directory is not null;directory=directory.Parent)
        {
            // Missing DirectoryInfo.Attributes can be -1, not a reparse point.
            var attributes=File.GetAttributes(directory.FullName);
            if((attributes&FileAttributes.Directory)==0)
                throw new IOException("Not a directory: "+directory.FullName);
            if((attributes&FileAttributes.ReparsePoint)!=0)
                throw new IOException("Linked directory is not a supported transfer source or destination: "+directory.FullName);
        }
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
                CopyVerifiedFile(entry,destination,key,token);
                completed(entry);
            }
        }
    }

    // Copy and fingerprint the same data in one sequential source pass.
    // Preserve native copy for special attributes or unproven stream layout.
    public static void CopyVerifiedFile(string source,string destination,string key,CancellationToken token)
    {
        var clock=Stopwatch.StartNew();
        using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,
            1024*1024,FileOptions.SequentialScan);
        var openMs=clock.ElapsedMilliseconds;
        var attributes=File.GetAttributes(source);
        if((attributes&FileAttributes.ReparsePoint)!=0)
            throw new IOException("Linked source entry: "+source);
        var created=File.GetCreationTimeUtc(source);
        var modified=File.GetLastWriteTimeUtc(source);
        var length=input.Length;
        const FileAttributes plain=FileAttributes.Normal|FileAttributes.Archive|FileAttributes.ReadOnly|
            FileAttributes.Hidden|FileAttributes.System|FileAttributes.NotContentIndexed;
        bool singlePass=(attributes&~plain)==0&&HasOnlyDefaultStream(source);
        long transferStart=clock.ElapsedMilliseconds;
        long sourceHashMs;
        byte[] sourceHash;
        if(singlePass)
        {
            using var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None,
                1024*1024,FileOptions.SequentialScan);
            var copied=ContentHashService.Copy(input,output,true,token);
            if(copied.Length!=length)throw new IOException("Source length changed: "+source);
            output.Flush(true);
            sourceHash=copied.Fingerprint!;
            sourceHashMs=copied.HashMilliseconds;
        }
        else
        {
            File.Copy(source,destination,overwrite:false);
            var copied=ContentHashService.Copy(input,Stream.Null,true,token);
            if(copied.Length!=length)throw new IOException("Source length changed: "+source);
            sourceHash=copied.Fingerprint!;
            sourceHashMs=copied.ReadMilliseconds+copied.HashMilliseconds;
        }
        long copyMs=clock.ElapsedMilliseconds-transferStart;
        token.ThrowIfCancellationRequested();
        long stampStart=clock.ElapsedMilliseconds;
        var copiedAttributes=singlePass?attributes:File.GetAttributes(destination);
        if((File.GetAttributes(destination)&FileAttributes.ReadOnly)!=0)
            File.SetAttributes(destination,File.GetAttributes(destination)&~FileAttributes.ReadOnly);
        File.SetCreationTimeUtc(destination,created);
        File.SetLastWriteTimeUtc(destination,modified);
        File.SetAttributes(destination,copiedAttributes);
        long stampMs=clock.ElapsedMilliseconds-stampStart;
        long hashStart=clock.ElapsedMilliseconds;
        using var verify=new FileStream(destination,FileMode.Open,FileAccess.Read,FileShare.Read,
            1024*1024,FileOptions.SequentialScan);
        if(verify.Length!=length||!sourceHash.SequenceEqual(ContentHashService.Hash(verify,token)))
            throw new IOException("Folder copy verification failed: "+source);
        PCasaDiagnostics.WriteMessage("Folder.CopyFileTiming",
            $"Key={key}; File={source}; Bytes={length}; SinglePass={singlePass}; OpenMs={openMs}; CopyMs={copyMs}; StampMs={stampMs}; SourceHashMs={sourceHashMs}; TargetHashMs={clock.ElapsedMilliseconds-hashStart}; TotalMs={clock.ElapsedMilliseconds}");
    }

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct FindStreamData
    {
        public long StreamSize;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=296)]
        public string StreamName;
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    private static extern IntPtr FindFirstStreamW(string fileName,int infoLevel,
        out FindStreamData data,uint flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextStreamW(IntPtr handle,out FindStreamData data);
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr handle);

    private static bool HasOnlyDefaultStream(string path)
    {
        if(!OperatingSystem.IsWindows())return false;
        var handle=FindFirstStreamW(path,0,out var first,0);
        if(handle==new IntPtr(-1))return false;
        try
        {
            if(!string.Equals(first.StreamName,"::$DATA",StringComparison.OrdinalIgnoreCase))return false;
            if(FindNextStreamW(handle,out _))return false;
            return Marshal.GetLastWin32Error()==38;
        }
        finally{FindClose(handle);}
    }

    public sealed record CopyEntry(string RelativePath,bool Directory);

    public static CopyEntry[] PlanProgressiveCopy(string source,string key,CancellationToken token)
    {
        RejectLinkedAncestors(source);
        var entries=new List<CopyEntry>();
        var marker=ProgressiveMarkerName(key);
        void Visit(string directory)
        {
            foreach(var path in Directory.EnumerateFileSystemEntries(directory)
                .OrderBy(x=>x,StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                var attributes=File.GetAttributes(path);
                if((attributes&FileAttributes.ReparsePoint)!=0||IsStagingPath(path)||
                    string.Equals(Path.GetFileName(path),marker,StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Linked or reserved source entry: "+path);
                bool isDirectory=(attributes&FileAttributes.Directory)!=0;
                entries.Add(new CopyEntry(Path.GetRelativePath(source,path),isDirectory));
                if(isDirectory)Visit(path);
            }
        }
        Visit(source);
        return entries.ToArray();
    }

    private static string ProgressiveMarkerName(string key)
    {
        var id=key.Split(':').Last();
        if(!Guid.TryParseExact(id,"N",out _))throw new InvalidDataException("Invalid copy identity.");
        return Prefix+id+".receipt";
    }

    private static bool OwnsProgressiveRoot(string path,string key)
    {
        var marker=Path.Combine(path,ProgressiveMarkerName(key));
        return Directory.Exists(path)&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)==0&&
            File.Exists(marker)&&(File.GetAttributes(marker)&FileAttributes.ReparsePoint)==0&&
            File.ReadAllText(marker)==key;
    }

    // Publish an empty, owned directory atomically; never adopt an unowned
    // target. The original source is not modified or deleted.
    public static void PrepareProgressiveTarget(string source,string target,string key,
        bool prepared,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        source=FolderExclusionRules.Normalize(source);target=FolderExclusionRules.Normalize(target);
        if(FolderExclusionRules.IsAtOrBelow(target,source)||IsStagingPath(source)||IsStagingPath(target))
            throw new IOException("Invalid folder destination.");
        var parent=Path.GetDirectoryName(target)??throw new IOException("Invalid destination.");
        RejectLinkedAncestors(parent);
        RejectLinkedAncestors(source);
        if(OwnsProgressiveRoot(target,key))return;
        if(prepared||Directory.Exists(target)||File.Exists(target))
            throw new IOException("Destination folder already exists or its copy receipt is missing: "+target);
        var stage=QuarantinePath(target,key);
        if(Directory.Exists(stage))
        {
            if(!OwnsProgressiveRoot(stage,key))throw new IOException("Unverified folder copy staging directory: "+stage);
        }
        else
        {
            Directory.CreateDirectory(stage);
            using(var stream=new FileStream(Path.Combine(stage,ProgressiveMarkerName(key)),FileMode.CreateNew,
                FileAccess.Write,FileShare.None))
            {
                using var writer=new StreamWriter(stream,leaveOpen:true);
                writer.Write(key);writer.Flush();stream.Flush(true);
            }
            File.SetAttributes(Path.Combine(stage,ProgressiveMarkerName(key)),FileAttributes.Hidden);
        }
        token.ThrowIfCancellationRequested();
        Directory.Move(stage,target);
    }

    // Never infer absence from an offline share or access failure.
    public static bool ProgressiveTargetRemoved(string target,string key)
        =>SourceFilePresence.Probe(target)==FilePresence.ConfirmedMissing&&
          SourceFilePresence.Probe(QuarantinePath(target,key))==FilePresence.ConfirmedMissing;

    public static void VerifyProgressiveTarget(string target,string key,bool published)
    {
        var presence=SourceFilePresence.Probe(target);
        if(presence==FilePresence.ConfirmedMissing)
            throw new IOException("Copy destination was removed: "+target);
        if(presence==FilePresence.Unknown)
            throw new DurablePackageRetryException("Copy destination not reachable: "+target);
        RejectLinkedAncestors(target);
        if(!Directory.Exists(target)||(!published&&!OwnsProgressiveRoot(target,key)))
            throw new IOException("Progressive folder copy ownership lost: "+target);
    }

    public static void FinishProgressiveTarget(string target,string key)
    {
        VerifyProgressiveTarget(target,key,true);
        var marker=Path.Combine(target,ProgressiveMarkerName(key));
        if(File.Exists(marker))
        {
            if(!OwnsProgressiveRoot(target,key))throw new IOException("Folder copy receipt changed: "+target);
            File.Delete(marker);
        }
    }

    public static void PublishProgressiveFile(string source,string destination,string stage,
        string key,CancellationToken token)
    {
        RejectLinkedAncestors(Path.GetDirectoryName(source)!);
        RejectLinkedAncestors(Path.GetDirectoryName(destination)!);
        try
        {
            DeletePrivateFile(stage);
            CopyVerifiedFile(source,stage,key,token);
            token.ThrowIfCancellationRequested();
            File.Move(stage,destination,overwrite:false);
        }
        finally{DeletePrivateFile(stage);}
    }

    private static void DeletePrivateFile(string path)
    {
        if(!File.Exists(path))return;
        var attributes=File.GetAttributes(path);
        if((attributes&FileAttributes.ReparsePoint)!=0)
            throw new IOException("Linked private copy stage: "+path);
        if((attributes&FileAttributes.ReadOnly)!=0)File.SetAttributes(path,attributes&~FileAttributes.ReadOnly);
        File.Delete(path);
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
