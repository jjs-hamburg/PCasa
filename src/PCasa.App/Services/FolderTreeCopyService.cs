using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PCasa.App.Services;

// Verified physical file copy and owned progressive directory publication.
// Legacy tree staging remains for v1 receipts and directory move quarantine.
public static class FolderTreeCopyService
{
    public sealed class VerificationException(string message) : IOException(message) { }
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

    // Only for application-owned output directories. Existing user-selected
    // destinations still have to exist and pass RejectLinkedAncestors.
    public static void EnsureUnlinkedDirectory(string path)
    {
        path=Path.GetFullPath(path);
        if(!Directory.Exists(path))
        {
            var parent=Path.GetDirectoryName(path)??throw new DirectoryNotFoundException(path);
            EnsureUnlinkedDirectory(parent);
            Directory.CreateDirectory(path);
        }
        RejectLinkedAncestors(path);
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
            if(IsThumbnailCache(entry,attributes))continue;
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
        CopyVerifiedFileCore(source,destination,key,token,input,clock);
    }

    private static void CopyVerifiedFileCore(string source,string destination,string key,CancellationToken token,
        FileStream input,Stopwatch clock,bool pinnedMove=false,Action<FileStream>? verified=null)
    {
        var openMs=clock.ElapsedMilliseconds;
        var attributes=File.GetAttributes(source);
        // A cloud-provider file can be a non-link reparse point. Preserve
        // native-copy fallback for these files as well as special streams;
        // never follow an actual file symlink in the shared copy primitive.
        if((attributes&FileAttributes.ReparsePoint)!=0&&new FileInfo(source).LinkTarget is not null)
            throw new IOException("Linked source entry: "+source);
        var created=File.GetCreationTimeUtc(source);
        var modified=File.GetLastWriteTimeUtc(source);
        var length=input.Length;
        const FileAttributes plain=FileAttributes.Normal|FileAttributes.Archive|FileAttributes.ReadOnly|
            FileAttributes.Hidden|FileAttributes.System|FileAttributes.NotContentIndexed;
        bool singlePass=pinnedMove||((attributes&~plain)==0&&HasOnlyDefaultStream(source));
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
        // One destination attribute read, not up to three SMB round trips.
        var destinationAttributes=File.GetAttributes(destination);
        var copiedAttributes=singlePass?attributes:destinationAttributes;
        if((destinationAttributes&FileAttributes.ReadOnly)!=0)
            File.SetAttributes(destination,destinationAttributes&~FileAttributes.ReadOnly);
        File.SetCreationTimeUtc(destination,created);
        File.SetLastWriteTimeUtc(destination,modified);
        File.SetAttributes(destination,copiedAttributes);
        long stampMs=clock.ElapsedMilliseconds-stampStart;
        long hashStart=clock.ElapsedMilliseconds;
        using var verify=new FileStream(destination,FileMode.Open,FileAccess.Read,
            pinnedMove?FileShare.Read|FileShare.Delete:FileShare.Read,1024*1024,FileOptions.SequentialScan);
        if(verify.Length!=length)
            throw new VerificationException($"Folder copy length mismatch: {source}; Expected={length}; Actual={verify.Length}");
        if(!sourceHash.SequenceEqual(ContentHashService.Hash(verify,token)))
            throw new VerificationException("Folder copy SHA-256 mismatch: "+source);
        PCasaDiagnostics.WriteMessage("Folder.CopyFileTiming",
            $"Key={key}; File={source}; Bytes={length}; SinglePass={singlePass}; OpenMs={openMs}; CopyMs={copyMs}; StampMs={stampMs}; SourceHashMs={sourceHashMs}; TargetHashMs={clock.ElapsedMilliseconds-hashStart}; TotalMs={clock.ElapsedMilliseconds}");
        verified?.Invoke(verify);
    }

    // Ordinary Windows files can be moved without a second content read.
    // Open the SOURCE with DELETE access, but do not grant sharing for other
    // deletes/renames or writes. The disposition applies to that exact handle,
    // never to whatever file might later appear under the original pathname.
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,EntryPoint="CreateFileW")]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenMoveSource(
        string path,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle file,int informationClass,ref byte disposition,uint size);
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentity
    {
        public uint Attributes,CreationLow,CreationHigh,AccessLow,AccessHigh,WriteLow,WriteHigh;
        public uint Volume,LengthHigh,LengthLow,Links,IndexHigh,IndexLow;
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle file,out FileIdentity identity);
    private static IOException MoveHandleError(string path,int error)
        =>new IOException("Verified move handle: "+path+" ("+error+")",
            unchecked((int)(0x80070000u|(uint)error)));

    internal static bool TryMoveVerifiedFile(string source,string destination,string stage,bool replace,
        string key,CancellationToken token,Action? onCopyPublished)
    {
        if(!OperatingSystem.IsWindows())return false;
        const FileAttributes ordinary=FileAttributes.Normal|FileAttributes.Archive|FileAttributes.Hidden|
            FileAttributes.System|FileAttributes.NotContentIndexed;
        var attrs=File.GetAttributes(source);
        // Keep the existing native copy / verified removal for special
        // streams, read-only objects and unsupported filesystem attributes.
        if((attrs&~ordinary)!=0)return false;
        token.ThrowIfCancellationRequested();
        var clock=Stopwatch.StartNew();
        using var handle=OpenMoveSource(source,0x80010000,1,IntPtr.Zero,3,0x08000000,IntPtr.Zero);
        if(handle.IsInvalid)throw MoveHandleError(source,Marshal.GetLastWin32Error());
        using var input=new FileStream(handle,FileAccess.Read,1024*1024,false);
        if(File.GetAttributes(source)!=attrs||!HasOnlyDefaultStream(handle))return false;
        CopyVerifiedFileCore(source,stage,key,token,input,clock,pinnedMove:true,verified:verified=>
        {
            token.ThrowIfCancellationRequested();
            // The verified stage remains open and denies writers. Pin the
            // published name too and prove it is the very same file object.
            File.Move(stage,destination,overwrite:replace);
            onCopyPublished?.Invoke();
            using var target=new FileStream(destination,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(!GetFileInformationByHandle(verified.SafeFileHandle,out var stagedIdentity)||
               !GetFileInformationByHandle(target.SafeFileHandle,out var targetIdentity)||
               stagedIdentity.Volume!=targetIdentity.Volume||
               stagedIdentity.IndexHigh!=targetIdentity.IndexHigh||
               stagedIdentity.IndexLow!=targetIdentity.IndexLow||
               (targetIdentity.IndexHigh==0&&targetIdentity.IndexLow==0))
                throw new IOException("Cannot confirm published file identity: "+destination);
            // The receipt has been written before this irreversible action.
            // No cancellation between marking the precise file for deletion
            // and closing its handle. No second source/target hash pass.
            byte delete=1;
            if(!SetFileInformationByHandle(input.SafeFileHandle,4,ref delete,1))
                throw MoveHandleError(source,Marshal.GetLastWin32Error());
            input.Dispose();
        });
        return true;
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

    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        Microsoft.Win32.SafeHandles.SafeFileHandle file,int informationClass,
        [Out] byte[] information,uint size);

    private static bool HasOnlyDefaultStream(Microsoft.Win32.SafeHandles.SafeFileHandle file)
    {
        // FILE_STREAM_INFO is queried on the exact pinned source object,
        // not via another path open that could conflict with DELETE access.
        var data=new byte[4096];
        if(!GetFileInformationByHandleEx(file,7,data,(uint)data.Length))return false;
        int next=BitConverter.ToInt32(data,0),nameLength=BitConverter.ToInt32(data,4);
        return next==0&&nameLength==14&&
            string.Equals(System.Text.Encoding.Unicode.GetString(data,24,nameLength),"::$DATA",StringComparison.OrdinalIgnoreCase);
    }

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
    public static bool IsThumbnailCache(CopyEntry entry)
        => !entry.Directory&&string.Equals(Path.GetFileName(entry.RelativePath),"Thumbs.db",StringComparison.OrdinalIgnoreCase);

    private static bool IsThumbnailCache(string path,FileAttributes attributes)
        => (attributes&(FileAttributes.Directory|FileAttributes.ReparsePoint))==0&&
           string.Equals(Path.GetFileName(path),"Thumbs.db",StringComparison.OrdinalIgnoreCase);

    public sealed record CacheCleanupDirectory(string Path,long CreationTicks);

    public static CopyEntry[] PlanProgressiveCopy(string source,string key,CancellationToken token,Action? yieldAtCheckpoint=null)
    {
        RejectLinkedAncestors(source);
        var entries=new List<CopyEntry>();
        var marker=ProgressiveMarkerName(key);
        void Visit(string directory)
        {
            foreach(var path in Directory.EnumerateFileSystemEntries(directory)
                .OrderBy(x=>x,StringComparer.OrdinalIgnoreCase))
            {
                yieldAtCheckpoint?.Invoke();
                token.ThrowIfCancellationRequested();
                var attributes=File.GetAttributes(path);
                if((attributes&FileAttributes.ReparsePoint)!=0||IsStagingPath(path)||
                    string.Equals(Path.GetFileName(path),marker,StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Linked or reserved source entry: "+path);
                bool isDirectory=(attributes&FileAttributes.Directory)!=0;
                var entry=new CopyEntry(Path.GetRelativePath(source,path),isDirectory);
                if(IsThumbnailCache(entry))continue;
                entries.Add(entry);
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

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path,IntPtr securityAttributes);

    // Directory.CreateDirectory is idempotent and cannot tell us whether
    // an external process won the race. Native exclusive mkdir can.
    private static void CreateExclusiveDirectory(string path)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        var full=Path.GetFullPath(path);
        if(!full.StartsWith(@"\\?\",StringComparison.Ordinal))
            full=full.StartsWith(@"\\",StringComparison.Ordinal)
                ?@"\\?\UNC\"+full[2..]:@"\\?\"+full;
        if(CreateDirectoryW(full,IntPtr.Zero))return;
        int error=Marshal.GetLastWin32Error();
        throw new IOException("Cannot exclusively create copy destination: "+path+
            " (Win32 "+error+")",unchecked((int)(0x80070000u|(uint)error)));
    }

    private static bool IsEmptyOwnedLegacyStage(string stage,string key)
        =>OwnsProgressiveRoot(stage,key)&&
          Directory.EnumerateFileSystemEntries(stage).All(entry=>
              string.Equals(Path.GetFileName(entry),ProgressiveMarkerName(key),StringComparison.OrdinalIgnoreCase));

    private static void RetireEmptyLegacyStage(string stage,string key)
    {
        // Never recursively delete a private stage. The old progressive
        // protocol staged only its marker, not actual file data.
        try
        {
            if(!IsEmptyOwnedLegacyStage(stage,key))return;
            File.Delete(Path.Combine(stage,ProgressiveMarkerName(key)));
            Directory.Delete(stage,false);
            PCasaDiagnostics.WriteMessage("Folder.CopyLegacyStageRetired",$"Key={key}; Stage={stage}");
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {PCasaDiagnostics.Write("Folder.CopyLegacyStageCleanup",ex);}
    }

    // Create the final directory once, exclusively, before copying files.
    // If interrupted between mkdir and marker commit, fail closed: do not
    // adopt an unmarked target or delete potentially foreign contents.
    public static void PrepareProgressiveTarget(string source,string target,string key,
        bool prepared,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var clock=Stopwatch.StartNew();
        long lastMs=0;
        void Measure(string phase)
        {
            var now=clock.ElapsedMilliseconds;
            PCasaDiagnostics.WriteMessage("Folder.CopyPhysicalPreparationTiming",
                $"Key={key}; Phase={phase}; ElapsedMs={now-lastMs}; TotalMs={now}");
            lastMs=now;
        }
        source=FolderExclusionRules.Normalize(source);target=FolderExclusionRules.Normalize(target);
        if(FolderExclusionRules.IsAtOrBelow(target,source)||IsStagingPath(source)||IsStagingPath(target))
            throw new IOException("Invalid folder destination.");
        var parent=Path.GetDirectoryName(target)??throw new IOException("Invalid destination.");
        RejectLinkedAncestors(parent);
        RejectLinkedAncestors(source);
        Measure("Ancestors");
        var stage=QuarantinePath(target,key);
        if(OwnsProgressiveRoot(target,key))
        {
            RetireEmptyLegacyStage(stage,key);
            return;
        }
        var targetPresence=SourceFilePresence.Probe(target);
        if(targetPresence==FilePresence.Unknown)
            throw new DurablePackageRetryException("Destination not reachable: "+target);
        if(prepared||targetPresence!=FilePresence.ConfirmedMissing)
            throw new IOException("Destination folder already exists or its copy receipt is missing: "+target);
        var stagePresence=SourceFilePresence.Probe(stage);
        Measure("OwnershipAndPresence");
        if(stagePresence==FilePresence.Unknown)
            throw new DurablePackageRetryException("Legacy copy stage not reachable: "+stage);
        if(stagePresence==FilePresence.Present&&!IsEmptyOwnedLegacyStage(stage,key))
            throw new IOException("Unverified or nonempty legacy copy staging directory: "+stage);
        token.ThrowIfCancellationRequested();
        CreateExclusiveDirectory(target);
        Measure("CreateDirectory");
        // No cancellation between exclusive creation and ownership proof.
        var marker=Path.Combine(target,ProgressiveMarkerName(key));
        try
        {
            RejectLinkedAncestors(target);
            using(var stream=new FileStream(marker,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                using var writer=new StreamWriter(stream,leaveOpen:true);
                writer.Write(key);writer.Flush();stream.Flush(true);
            }
            File.SetAttributes(marker,FileAttributes.Hidden);
        }
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Folder.CopyOwnership",ex);
            throw;
        }
        Measure("OwnershipMarker");
        PCasaDiagnostics.WriteMessage("Folder.CopyTargetCreated",$"Key={key}; Target={target}; Direct=True");
        if(stagePresence==FilePresence.Present)RetireEmptyLegacyStage(stage,key);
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

    // Cancel only the staging artifacts owned by this transfer. A legacy
    // unpublished stage contains copies, never the only remaining original.
    public static void FinishCanceledMoveTarget(string target,string key,bool sourcePresent)
    {
        var stage=QuarantinePath(target,key);
        var id=key.Split(':').Last();
        var legacyMarker="PCasa-FolderCopy-"+id+".receipt";
        bool OwnsLegacy(string path)
        {
            var marker=Path.Combine(path,legacyMarker);
            return Directory.Exists(path)&&
                (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0&&File.Exists(marker)&&
                (File.GetAttributes(marker)&FileAttributes.ReparsePoint)==0&&File.ReadAllText(marker)==key;
        }
        if(OwnsProgressiveRoot(target,key))FinishProgressiveTarget(target,key);
        else if(OwnsLegacy(target))
        {
            RejectLinkedAncestors(target);
            File.SetAttributes(target,File.GetAttributes(target)&~(FileAttributes.Hidden|FileAttributes.System));
            File.Delete(Path.Combine(target,legacyMarker));
        }
        if(sourcePresent&&OwnsLegacy(stage))
        {
            RejectLinkedAncestors(stage);
            DeleteOwnedStage(stage);
        }
        else if(sourcePresent&&IsEmptyOwnedLegacyStage(stage,key))RetireEmptyLegacyStage(stage,key);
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

    // Common physical publication for PCasa-owned copies. Replacement
    // is permitted only by the caller's explicit conflict receipt.
    public static void PublishVerifiedFile(string source,string destination,string stage,
        string key,CancellationToken token,bool replace=false)
    {
        token.ThrowIfCancellationRequested();
        if(File.Exists(destination)&&(File.GetAttributes(destination)&FileAttributes.ReparsePoint)!=0&&
            new FileInfo(destination).LinkTarget is not null)
            throw new IOException("Linked copy destination: "+destination);
        try
        {
            // Each attempt starts with a fresh private file. Never publish
            // an unverified candidate or retry a final destination collision.
            for(int attempt=1;;attempt++)
            {
                DeletePrivateFile(stage);
                try { CopyVerifiedFile(source,stage,key,token); break; }
                catch(VerificationException ex) when(attempt<3)
                {
                    PCasaDiagnostics.WriteMessage("Folder.CopyVerificationRetry",
                        $"Key={key}; Attempt={attempt}; {ex.Message}");
                    token.ThrowIfCancellationRequested();
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(stage,destination,overwrite:replace);
        }
        finally{DeletePrivateFile(stage);}
    }

    internal static void DeletePrivateFile(string path)
    {
        if(!File.Exists(path))return;
        var attributes=File.GetAttributes(path);
        if((attributes&FileAttributes.ReparsePoint)!=0&&new FileInfo(path).LinkTarget is not null)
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
        => VerifyTreeContents(source,target,token,false);

    public static bool VerifyTreesIgnoringThumbnailCache(string source,string target,CancellationToken token,
        Action<string>? fileVerified=null)
        => VerifyTreeContents(source,target,token,true,fileVerified);

    private static bool VerifyTreeContents(string source,string target,CancellationToken token,bool skipCache,
        Action<string>? fileVerified=null)
    {
        RejectLinkedAncestors(source);RejectLinkedAncestors(target);
        bool hasSourceCache=false;
        var left=Directory.EnumerateFileSystemEntries(source).Where(p=>
        {
            if(!skipCache||!IsThumbnailCache(p,File.GetAttributes(p)))return true;
            hasSourceCache=true;return false;
        }).ToDictionary(p=>Path.GetFileName(p)!,StringComparer.OrdinalIgnoreCase);
        var right=Directory.EnumerateFileSystemEntries(target)
            .Where(p=>!skipCache||!IsThumbnailCache(p,File.GetAttributes(p)))
            .ToDictionary(p=>Path.GetFileName(p)!,StringComparer.OrdinalIgnoreCase);
        if(!left.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(right.Keys))
            throw new IOException("Folder contents changed during transfer: "+source);
        foreach(var (name,path) in left)
        {
            token.ThrowIfCancellationRequested();
            var other=right[name];
            var a=File.GetAttributes(path);var b=File.GetAttributes(other);
            if(((a|b)&FileAttributes.ReparsePoint)!=0||(a&FileAttributes.Directory)!=(b&FileAttributes.Directory))
                throw new IOException("Folder transfer contains changed or linked entry: "+path);
            if((a&FileAttributes.Directory)!=0)hasSourceCache|=VerifyTreeContents(path,other,token,skipCache,fileVerified);
            else
            {
                using(var guard=SourceFileLocks.EnterPair(path,other,token))
                    VerifyFile(path,other,token,delete:false);
                fileVerified?.Invoke(path);
            }
        }
        return hasSourceCache;
    }

    internal static void RemoveVerifiedFileSource(string source,string target,CancellationToken token)
        =>VerifyFile(source,target,token,delete:true);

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

    // Only the Windows-generated cache is exempt from byte-for-byte target
    // verification. Every ordinary source file still uses the original
    // verified deletion path. Return only leftover directory identities,
    // deepest first, for durable retry after the move has been published.
    public static CacheCleanupDirectory[] RemoveVerifiedSourceIgnoringThumbnailCache(
        string source,string target,CancellationToken token,Action<string>? fileRemoved=null,
        bool filesAlreadyMoved=false)
    {
        var pending=new List<CacheCleanupDirectory>();
        void Visit(string directory,string destination)
        {
            RejectLinkedAncestors(directory);RejectLinkedAncestors(destination);
            var identity=new CacheCleanupDirectory(directory,Directory.GetCreationTimeUtc(directory).Ticks);
            foreach(var path in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                var a=File.GetAttributes(path);
                if(IsThumbnailCache(path,a))
                {
                    TryDeleteCache(path);
                    continue;
                }
                var other=Path.Combine(destination,Path.GetFileName(path));
                var b=File.GetAttributes(other);
                if(((a|b)&FileAttributes.ReparsePoint)!=0||(a&FileAttributes.Directory)!=(b&FileAttributes.Directory))
                    throw new IOException("Unverified cleanup entry: "+path);
                if((a&FileAttributes.Directory)!=0)Visit(path,other);
                else
                {
                    if(filesAlreadyMoved)throw new IOException("New or unfinished source file was not removed: "+path);
                    using(var guard=SourceFileLocks.EnterPair(path,other,token))
                        VerifyFile(path,other,token,delete:true);
                    fileRemoved?.Invoke(path);
                }
            }
            token.ThrowIfCancellationRequested();
            // The only permitted remainders are known caches and child
            // directories that themselves could not yet be removed.
            var known=pending.Select(d=>d.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach(var remainder in Directory.EnumerateFileSystemEntries(directory))
                if(!known.Contains(remainder)&&!IsThumbnailCache(remainder,File.GetAttributes(remainder)))
                    throw new IOException("Unverified cleanup entry: "+remainder);
            if(!TryDeleteEmptyDirectory(directory))pending.Add(identity);
        }
        Visit(source,target);
        return pending.ToArray();
    }

    private static void TryDeleteCache(string path)
    {
        try
        {
            var a=File.GetAttributes(path);
            if(!IsThumbnailCache(path,a))return;
            if((a&FileAttributes.ReadOnly)!=0)File.SetAttributes(path,a&~FileAttributes.ReadOnly);
            File.Delete(path);
        }
        catch(FileNotFoundException){}
        catch(DirectoryNotFoundException){}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {PCasaDiagnostics.Write("Folder.ThumbnailCacheDeferred",ex);}
    }

    private static bool TryDeleteEmptyDirectory(string directory)
    {
        if(Directory.EnumerateFileSystemEntries(directory).Any())return false;
        try
        {
            var a=File.GetAttributes(directory);
            if((a&FileAttributes.ReparsePoint)!=0)return false;
            if((a&FileAttributes.ReadOnly)!=0)File.SetAttributes(directory,a&~FileAttributes.ReadOnly);
            Directory.Delete(directory,false);
            return true;
        }
        catch(DirectoryNotFoundException){return true;}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {PCasaDiagnostics.Write("Folder.CacheDirectoryDeferred",ex);return false;}
    }

    // Retry never consults the target: all user files were already moved.
    // Unknown files or replaced directories are never removed, including
    // directories recreated by another application after this transfer.
    public static CacheCleanupDirectory[] RetryThumbnailCacheCleanup(
        CacheCleanupDirectory[] directories,CancellationToken token)
    {
        var pending=new List<CacheCleanupDirectory>();
        foreach(var identity in directories)
        {
            token.ThrowIfCancellationRequested();
            var directory=identity.Path;
            var presence=SourceFilePresence.Probe(directory);
            if(presence==FilePresence.ConfirmedMissing)continue;
            if(presence==FilePresence.Unknown){pending.Add(identity);continue;}
            try
            {
                RejectLinkedAncestors(directory);
                if(!Directory.Exists(directory)||Directory.GetCreationTimeUtc(directory).Ticks!=identity.CreationTicks)
                    continue;
                var known=pending.Select(d=>d.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var children=Directory.EnumerateFileSystemEntries(directory).ToArray();
                if(children.Any(path=>!known.Contains(path)&&!IsThumbnailCache(path,File.GetAttributes(path))))
                    continue; // new user content: leave the directory alone
                foreach(var path in children)
                    if(!known.Contains(path))TryDeleteCache(path);
                if(!TryDeleteEmptyDirectory(directory))pending.Add(identity);
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {PCasaDiagnostics.Write("Folder.CacheCleanupRetry",ex);pending.Add(identity);}
        }
        return pending.ToArray();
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
