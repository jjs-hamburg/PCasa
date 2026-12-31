using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Services;

internal static class ExternalEditSmokeFlow
{
    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(),
            "pcasa-alpha33-external-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var testDirectory = ExternalEditTransaction.UseTestDirectory(
            Path.Combine(root, "ExternalEdit"));
        var undoOptions = new UndoOptions
        {
            DirectoryPath = Path.Combine(root, "Undo"),
            MaximumVersionsPerImage = 5,
            MaximumBytes = 10 * 1024 * 1024
        };
        try
        {
            var photo = Path.Combine(root, "test-photo.jpg");
            var other = Path.Combine(root, "other.jpg");
            WriteJpeg(photo, 36);
            WriteJpeg(other, 52);
            var originalCreation = new DateTime(2024, 6, 15, 12, 0, 0,
                DateTimeKind.Utc);
            var externalEditTime = new DateTime(2026, 11, 17, 9, 10, 0,
                DateTimeKind.Utc);
            File.SetCreationTimeUtc(photo, originalCreation);
            var original = File.ReadAllBytes(photo);
            // The console smoke runner installs a WPF DispatcherSynchronizationContext.
            // This scheduler-only regression synchronously joins asynchronous workers;
            // run its orchestration without the UI context, as no window is involved.
            Task.Run(() => VerifyIndependentStaging(root, photo, original))
                .GetAwaiter().GetResult();
            // New AI images reuse the independent external publication path,
            // but must never copy the anchor's bytes or capture dates/keywords.
            var generatedResult=Path.Combine(root,"ai-output.jpg");
            var generatedTarget=Path.Combine(root,"20261229_Model_Prompt.jpg");
            WriteJpeg(generatedResult,191);
            var expectedOutput=File.ReadAllBytes(generatedResult);
            var generatedInfo=new FileInfo(generatedResult);
            var aiSnapshot=new ExternalEditSnapshot(Guid.NewGuid(),photo,"","",0,
                DateTime.UtcNow,DateTime.UtcNow,[]){GeneratedImage=true};
            var aiStaticPrivate=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static;
            var aiClaim=typeof(ExternalEditTransaction).GetMethod("ClaimIndependentResult",aiStaticPrivate)
                ??throw new Exception("Independent AI result staging missing.");
            var aiAccepted=(ExternalEditSnapshot)aiClaim.Invoke(null,[aiSnapshot,generatedResult,
                generatedInfo.Length,generatedInfo.LastWriteTimeUtc,"external:commit:"+Guid.NewGuid().ToString("N")])!;
            var aiCommit=typeof(ExternalEditTransaction).GetMethod("CommitAcceptedResult",aiStaticPrivate)
                ??throw new Exception("Independent AI result publication missing.");
            var aiPublished=(string?)aiCommit.Invoke(null,[aiAccepted,aiAccepted.BackupPath,ExternalEditDecision.SaveCopy,
                CancellationToken.None,null,(Action<string,string>)((_,_)=>{}),generatedTarget,null]);
            if(aiPublished!=generatedTarget||!File.ReadAllBytes(generatedTarget).SequenceEqual(expectedOutput)||
                !File.ReadAllBytes(photo).SequenceEqual(original)||Directory.Exists(aiAccepted.DirectoryPath)||
                File.GetCreationTimeUtc(generatedTarget)==originalCreation)
                throw new Exception("AI generation inherited anchor data or modified the source.");
            Console.WriteLine("PASS: new AI image uses durable copy publication without anchor metadata.");

            // Keep both: pick the numeric AI filename, publish once to it,
            // and leave the occupied target and anchor untouched.
            var occupiedBytes=File.ReadAllBytes(generatedTarget);
            WriteJpeg(generatedResult,117);
            var keepBytes=File.ReadAllBytes(generatedResult);
            ExternalEditSnapshot ClaimGenerated()
            {
                var info=new FileInfo(generatedResult);
                return (ExternalEditSnapshot)aiClaim.Invoke(null,[aiSnapshot with {Id=Guid.NewGuid()},generatedResult,
                    info.Length,info.LastWriteTimeUtc,"external:commit:"+Guid.NewGuid().ToString("N")])!;
            }
            string? PublishGenerated(ExternalEditSnapshot accepted,string target,string? existingHash)
                =>(string?)aiCommit.Invoke(null,[accepted,accepted.BackupPath,ExternalEditDecision.SaveCopy,
                    CancellationToken.None,null,(Action<string,string>)((_,_)=>{}),target,existingHash]);
            var keepTarget=PCasa.App.Services.Ai.AiFileName.NextAvailable(generatedTarget);
            if(Path.GetFileName(keepTarget)!="20261229_Model_Prompt-2.jpg"||
                PublishGenerated(ClaimGenerated(),keepTarget,null)!=keepTarget||
                !File.ReadAllBytes(keepTarget).SequenceEqual(keepBytes)||
                !File.ReadAllBytes(generatedTarget).SequenceEqual(occupiedBytes))
                throw new Exception("AI keep-both did not retain both images with numeric names.");

            // Overwrite uses the shared save-target fingerprint, not simply
            // permission to replace any file that may later appear at the path.
            var selected=RawDevelopment.ResolveOccupiedTarget(0,generatedTarget,
                RawOutputCollision.Overwrite,true,new HashSet<string>())!;
            WriteJpeg(generatedResult,83);
            var replaceBytes=File.ReadAllBytes(generatedResult);
            if(PublishGenerated(ClaimGenerated(),selected.Target,selected.ExistingHash)!=generatedTarget||
                !File.ReadAllBytes(generatedTarget).SequenceEqual(replaceBytes)||
                !File.ReadAllBytes(photo).SequenceEqual(original))
                throw new Exception("Confirmed AI overwrite did not publish exactly the selected copy.");
            var stale=RawDevelopment.ResolveOccupiedTarget(0,generatedTarget,
                RawOutputCollision.Overwrite,true,new HashSet<string>())!;
            WriteJpeg(generatedTarget,64);
            var intervening=File.ReadAllBytes(generatedTarget);
            try
            {
                PublishGenerated(ClaimGenerated(),stale.Target,stale.ExistingHash);
                throw new Exception("Stale AI overwrite confirmation was accepted.");
            }
            catch(System.Reflection.TargetInvocationException ex) when(ex.InnerException is IOException){}
            if(!File.ReadAllBytes(generatedTarget).SequenceEqual(intervening))
                throw new Exception("Stale AI overwrite modified another file.");
            Console.WriteLine("PASS: AI keep-both and confirmed overwrite respect the durable target identity.");


            // Windows ReplaceFile may return ERROR_UNABLE_TO_REMOVE_REPLACED
            // while a short-lived image reader lacks FILE_SHARE_DELETE.
            // Reuse the identical candidate after that reader exits; never
            // overwrite an original in-place or regenerate metadata.
            var lockedOriginal = Path.Combine(root, "replace-locked-original.bin");
            var lockedCandidate = Path.Combine(root, "replace-locked-candidate.bin");
            File.WriteAllText(lockedOriginal, "old");
            File.WriteAllText(lockedCandidate, "verified-new");
            var replaceMethod = typeof(JpegCropWriter).GetMethod(
                "ReplaceWithSharingRetry",
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic)
                ?? throw new Exception("Shared atomic file-replacement path is missing.");
            using (var blockedReader = new FileStream(lockedOriginal,
                FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var release = Task.Run(async () =>
                {
                    await Task.Delay(750);
                    blockedReader.Dispose();
                });
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    replaceMethod.Invoke(null,
                        [lockedCandidate, lockedOriginal, CancellationToken.None]);
                }
                catch (System.Reflection.TargetInvocationException ex)
                    when (ex.InnerException is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo
                        .Capture(ex.InnerException).Throw();
                    throw;
                }
                finally
                {
                    blockedReader.Dispose();
                    release.GetAwaiter().GetResult();
                }
                if (elapsed.ElapsedMilliseconds < 300)
                    throw new Exception(
                        "The file-sharing regression did not exercise the bounded retry.");
            }
            if (File.Exists(lockedCandidate) ||
                File.ReadAllText(lockedOriginal) != "verified-new")
                throw new Exception(
                    "Atomic replacement did not publish the validated bytes.");
            Console.WriteLine(
                "PASS: Windows transient sharing lock retries the same atomic candidate.");

            // One fixed folder, one fixed working name and one durable slot.
            var cancel = ExternalEditTransaction.Begin(photo);
            if (Path.GetFileName(cancel.BackupPath) != "photo.jpg" ||
                ExternalEditTransaction.FindPending()?.Id != cancel.Id ||
                !File.ReadAllBytes(cancel.BackupPath).SequenceEqual(original))
                throw new Exception("Fixed working image or durable session was not created.");
            try
            {
                ExternalEditTransaction.Begin(other);
                throw new Exception("A second external editing session was admitted.");
            }
            catch (InvalidOperationException) { }
            if (!File.Exists(cancel.BackupPath))
                throw new Exception("Blocked second editor destroyed the first session.");

            // The working input can be edited IN PLACE. Before must remain
            // the byte-for-byte version handed to the external application;
            // it must never be selected as an export candidate.
            if (!File.Exists(cancel.BeforePath) ||
                !File.ReadAllBytes(cancel.BeforePath).SequenceEqual(original))
                throw new Exception("External before snapshot does not match handed-off bytes.");
            WriteJpeg(cancel.BackupPath, 175);
            if (!File.ReadAllBytes(cancel.BeforePath).SequenceEqual(original) ||
                !File.ReadAllBytes(photo).SequenceEqual(original) ||
                ExternalEditTransaction.DetectResult(cancel) != cancel.BackupPath)
                throw new Exception("External edit changed the original or lost its working result.");
            if (ExternalEditTransaction.Commit(cancel, cancel.BackupPath,
                    ExternalEditDecision.Cancel) is not null ||
                !File.ReadAllBytes(photo).SequenceEqual(original) ||
                File.Exists(cancel.BackupPath))
                throw new Exception("Cancel failed to preserve original or clear the workspace.");

            // Two external programs, internal steps before, between and after,
            // one immutable original and one permanent archive entry.
            var chainPhoto = Path.Combine(root, "chain.jpg");
            WriteJpeg(chainPhoto, 80, 64);
            var chainOriginal = File.ReadAllBytes(chainPhoto);
            var chain = ExternalEditTransaction.Begin(chainPhoto,
                initialSteps: [new PhotoEditStep("brightness", Amount: .3)]);
            if (ExternalEditTransaction.DetectResult(chain) is not null ||
                File.ReadAllBytes(chain.BackupPath).SequenceEqual(chainOriginal) ||
                !File.ReadAllBytes(chainPhoto).SequenceEqual(chainOriginal))
                throw new Exception("Accepted internal edit was not handed off safely.");
            var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var capture = typeof(ExternalEditTransaction).GetMethod("CaptureHistoryResult", flags)!;
            var nextInput = typeof(ExternalEditTransaction).GetMethod("PrepareNextInput", flags)!;
            var materialize = typeof(JpegCropWriter).GetMethod("MaterializeWorkingImage", flags)!;
            string Capture(ExternalEditSnapshot snapshot)
            {
                var info = new FileInfo(snapshot.BackupPath);
                return (string)capture.Invoke(null, [snapshot, info.FullName, info.Length,
                    info.LastWriteTimeUtc, CancellationToken.None])!;
            }
            var cursor = new PhotoEditSession(123, EditableImageFormats.DecodeForEdit(chainPhoto));
            cursor.Apply(new PhotoEditStep("brightness", Amount: .3));
            WriteJpeg(chain.BackupPath, 120, 64);
            var firstResult = Capture(chain);
            cursor.Apply(new PhotoEditStep("external", ExternalPath: firstResult, ExternalName: "First"));
            cursor.Apply(new PhotoEditStep("contrast", Amount: .15));
            var nextRoot = Path.Combine(root, "SecondEditorExchange");
            var chainNext = (ExternalEditSnapshot)nextInput.Invoke(null, [chain,
                cursor.AppliedSteps.ToArray(), nextRoot, CancellationToken.None])!;
            if (chainNext.Id != chain.Id || !File.Exists(firstResult) ||
                ExternalEditTransaction.DetectResult(chainNext) is not null ||
                !File.ReadAllBytes(chainNext.BeforePath).SequenceEqual(chainOriginal))
                throw new Exception("Successive external input lost the original or previous result.");
            WriteJpeg(chainNext.BackupPath, 200, 64);
            var secondResult = Capture(chainNext);
            cursor.Apply(new PhotoEditStep("external", ExternalPath: secondResult, ExternalName: "Second"));
            cursor.Apply(new PhotoEditStep("saturation", Amount: .1));
            cursor.Undo(); cursor.Undo();
            if (cursor.LatestExternalPath != firstResult || cursor.Render().PixelWidth != 64)
                throw new Exception("Undo did not restore first external checkpoint.");
            cursor.Redo(); cursor.Redo();
            if (cursor.LatestExternalPath != secondResult || cursor.Render().PixelWidth != 64)
                throw new Exception("Redo did not restore second external checkpoint.");
            var final = (string)materialize.Invoke(null, [chainNext.BeforePath,
                Path.Combine(chainNext.DirectoryPath, ".pcasa-internal"), "result",
                cursor.AppliedSteps.ToArray(), CancellationToken.None])!;
            if (!File.ReadAllBytes(chainPhoto).SequenceEqual(chainOriginal) ||
                new UndoHistoryService(undoOptions).GetVersions(chainPhoto).Count != 0)
                throw new Exception("Temporary history wrote to the original or permanent archive.");
            ExternalEditTransaction.Commit(chainNext, final, ExternalEditDecision.Save, undoOptions: undoOptions);
            if (new UndoHistoryService(undoOptions).GetVersions(chainPhoto).Count != 1 ||
                File.Exists(firstResult) || File.Exists(secondResult) ||
                File.ReadAllBytes(chainPhoto).SequenceEqual(chainOriginal))
                throw new Exception("Combined Save did not retain exactly one original and delete temporary history.");
            Console.WriteLine("PASS: Internal and multiple external edit steps share Undo/Redo and one permanent original.");

            // A named export as used by Topaz is equally valid.
            var copied = ExternalEditTransaction.Begin(photo);
            var export = Path.Combine(copied.DirectoryPath, "photo-topaz.jpg");
            WriteJpeg(export, 170);
            File.SetLastWriteTimeUtc(export, externalEditTime);
            var copy = ExternalEditTransaction.Commit(copied, export,
                ExternalEditDecision.SaveCopy, undoOptions: undoOptions);
            if (copy is null || !File.Exists(copy) ||
                !copy.EndsWith("-Kopie.jpg", StringComparison.OrdinalIgnoreCase) ||
                File.ReadAllBytes(copy).SequenceEqual(original) ||
                !File.ReadAllBytes(photo).SequenceEqual(original) ||
                File.Exists(copied.BackupPath))
                throw new Exception("Save as Copy did not import a unique output and preserve original.");
            VerifyDates(copy, originalCreation, externalEditTime);

            // Explicit Save Copy always adds a suffix, even when the
            // changed output extension would have left the original stem free.
            var changedFormat = ExternalEditTransaction.Begin(photo);
            var png = Path.Combine(changedFormat.DirectoryPath, "photo.png");
            WritePng(png, 92);
            File.SetLastWriteTimeUtc(png, externalEditTime);
            var firstPng = ExternalEditTransaction.Commit(changedFormat, png,
                ExternalEditDecision.SaveCopy, undoOptions: undoOptions);
            if (firstPng is null ||
                !firstPng.EndsWith("test-photo-Kopie.png", StringComparison.OrdinalIgnoreCase))
                throw new Exception("Explicit Save Copy did not add its copy suffix after a format change.");
            VerifyDates(firstPng, originalCreation, externalEditTime);
            var firstPngBytes = File.ReadAllBytes(firstPng);

            var collision = ExternalEditTransaction.Begin(photo);
            var pngAgain = Path.Combine(collision.DirectoryPath, "second.png");
            WritePng(pngAgain, 105);
            File.SetLastWriteTimeUtc(pngAgain, externalEditTime);
            var secondPng = ExternalEditTransaction.Commit(collision, pngAgain,
                ExternalEditDecision.SaveCopy, undoOptions: undoOptions);
            if (secondPng is null ||
                !secondPng.EndsWith("test-photo-Kopie-2.png",
                    StringComparison.OrdinalIgnoreCase))
                throw new Exception("Format collision did not use gallery copy naming.");
            if (!File.ReadAllBytes(firstPng).SequenceEqual(firstPngBytes) ||
                !File.ReadAllBytes(photo).SequenceEqual(original))
                throw new Exception("Explicit Save Copy overwrote a previous copy or the original.");
            VerifyDates(secondPng, originalCreation, externalEditTime);

            // The very same PNG output may replace a JPEG as an actual
            // JPEG, without touching the result format in the copy workflow.
            var convertPhoto=Path.Combine(root,"format-conversion.jpg");
            WriteJpeg(convertPhoto,36);
            using(var dateWriter=new ExifToolKeywordWriter.Session())
                dateWriter.WriteExactExifDates(convertPhoto,new Dictionary<string,string?>
                {
                    ["EXIF:DateTimeOriginal"]="2011:03:27 06:56:30",
                    ["EXIF:CreateDate"]="2011:03:27 06:56:30",
                    ["EXIF:ModifyDate"]="2011:03:27 06:56:30",
                    ["EXIF:SubSecTimeOriginal"]="50",
                    ["EXIF:SubSecTimeDigitized"]="50",
                    ["EXIF:SubSecTime"]="50"
                });
            using(var tags=new ExifToolKeywordWriter.Session())tags.Write(convertPhoto,["original-tag"]);
            var convertOriginal=File.ReadAllBytes(convertPhoto);
            var copyFormat=ExternalEditTransaction.Begin(convertPhoto);
            var pngResult=Path.Combine(copyFormat.DirectoryPath,"render.png");
            WritePng(pngResult,170);
            var convertedCopy=ExternalEditTransaction.Commit(copyFormat,pngResult,ExternalEditDecision.SaveCopy,
                undoOptions:undoOptions)!;
            if(MetadataFileWriter.ImageContainer(convertedCopy)!=".png"||
                !File.ReadAllBytes(convertPhoto).SequenceEqual(convertOriginal))
                throw new Exception("Cross-container copy modified source or result format.");
            ExifDateMetadata.VerifyUnchanged(convertPhoto,convertedCopy);
            var replaceFormat=ExternalEditTransaction.Begin(convertPhoto);
            pngResult=Path.Combine(replaceFormat.DirectoryPath,"render.png");
            WritePng(pngResult,180);
            if(ExternalEditTransaction.Commit(replaceFormat,pngResult,ExternalEditDecision.Save,
                undoOptions:undoOptions)!=convertPhoto||MetadataFileWriter.ImageContainer(convertPhoto)!=".jpg")
                throw new Exception("Ordinary Save did not encode the original container.");
            ExifDateMetadata.VerifyUnchanged(convertedCopy,convertPhoto);
            using(var tags=new ExifToolKeywordWriter.Session())
                if(!tags.Read(convertPhoto).SequenceEqual(new[]{"original-tag"}))
                    throw new Exception("Cross-container replacement lost original tags.");
            if(!new UndoHistoryService(undoOptions).GetVersions(convertPhoto)
                .Any(v=>File.ReadAllBytes(v.SnapshotPath).SequenceEqual(convertOriginal)))
                throw new Exception("Cross-container replacement has no exact Undo snapshot.");

            var save = ExternalEditTransaction.Begin(photo);
            WriteJpeg(save.BackupPath, 225);
            var edited = File.ReadAllBytes(save.BackupPath);
            var saved = ExternalEditTransaction.Commit(save, save.BackupPath,
                ExternalEditDecision.Save, undoOptions: undoOptions);
            if (saved != photo || !File.ReadAllBytes(photo).SequenceEqual(edited) ||
                File.Exists(save.BackupPath))
                throw new Exception("Save failed to commit working pixels or clear the workspace.");
            var history = new UndoHistoryService(undoOptions).GetVersions(photo);
            if (!history.Any(v => v.Sha256 == save.OriginalSha256 &&
                    v.SourcePath.Equals(photo, StringComparison.OrdinalIgnoreCase)))
                throw new Exception("Save did not use the central Undo archive.");

            var unchanged = ExternalEditTransaction.Begin(photo);
            if (ExternalEditTransaction.DetectResult(unchanged) is not null)
                throw new Exception("Unchanged workspace was incorrectly accepted as edited.");
            ExternalEditTransaction.Commit(unchanged, null,
                ExternalEditDecision.Cancel);
            if (File.Exists(unchanged.BackupPath))
                throw new Exception("Unchanged workspace was not cleaned.");

            // A crash discards the unfinished work on next process start.
            // The edited bytes must never flow into the original implicitly.
            var stableOriginal = File.ReadAllBytes(photo);
            var oldRetired = Path.Combine(root, "ExternalEditRetired");
            Directory.CreateDirectory(oldRetired);
            File.WriteAllText(Path.Combine(oldRetired, "obsolete-session.json"), "{}");
            var legacyPanoramaRoot = Path.Combine(root, "Panorama");
            var legacySession = Path.Combine(legacyPanoramaRoot,
                "session-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(legacySession);
            File.WriteAllText(Path.Combine(legacySession, "old-copy.jpg"), "old");
            var unrelatedPanoramaFolder = Path.Combine(
                legacyPanoramaRoot, "manual-folder");
            Directory.CreateDirectory(unrelatedPanoramaFolder);
            File.WriteAllText(Path.Combine(
                unrelatedPanoramaFolder, "keep.txt"), "untouched");
            var crashed = ExternalEditTransaction.Begin(photo);
            WriteJpeg(crashed.BackupPath, 192);
            if (!ExternalEditTransaction.RetirePreviousProcessSession() ||
                ExternalEditTransaction.FindPending() is not null ||
                File.Exists(crashed.BackupPath) ||
                Directory.Exists(oldRetired) ||
                Directory.Exists(legacySession) ||
                !File.Exists(Path.Combine(unrelatedPanoramaFolder, "keep.txt")) ||
                !File.ReadAllBytes(photo).SequenceEqual(stableOriginal))
                throw new Exception("Crash recovery preserved an abandoned editor session.");
            var resumed = ExternalEditTransaction.Begin(photo);
            if (Directory.EnumerateDirectories(
                    ExternalEditTransaction.DirectoryPath, "session-*").Any())
                throw new Exception("New external session created a nested directory.");
            ExternalEditTransaction.Commit(resumed, null, ExternalEditDecision.Cancel);
            Console.WriteLine("PASS: Restart drops work, original safe, one flat exchange folder.");

            // A configurable dedicated exchange root itself is the workspace.
            // Unrelated user subdirectories must never be deleted.
            var exchangeRoot = Path.Combine(root, "User-exchange");
            Directory.CreateDirectory(exchangeRoot);
            var unowned = Path.Combine(exchangeRoot, "session-unowned-user-data");
            Directory.CreateDirectory(unowned);
            var sentinel = Path.Combine(unowned, "important.txt");
            File.WriteAllText(sentinel, "keep me");
            var custom = ExternalEditTransaction.Begin(photo,
                workspaceRoot: exchangeRoot);
            if (!string.Equals(custom.DirectoryPath,
                    exchangeRoot, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(custom.BeforePath) ||
                ExternalEditTransaction.FindPending()?.Id != custom.Id)
                throw new Exception("Custom exchange workspace was not properly isolated.");
            ExternalEditTransaction.Commit(custom, null, ExternalEditDecision.Cancel);
            ExternalEditTransaction.CleanupCompletedWorkspaces();
            if (File.Exists(custom.BackupPath) ||
                !File.Exists(sentinel) || !Directory.Exists(exchangeRoot))
                throw new Exception("Custom exchange cleanup damaged unrelated user files.");
            Console.WriteLine(
                "PASS: Exact immutable before bytes and one flat dedicated exchange workspace.");

            var orphan = ExternalEditTransaction.DirectoryPath;
            Directory.CreateDirectory(orphan);
            File.WriteAllText(Path.Combine(orphan, "stale.txt"), "stale");
            var newSession = ExternalEditTransaction.Begin(photo);
            // A new session must clear every abandoned output BEFORE staging.
            if (File.Exists(Path.Combine(orphan, "stale.txt")))
                throw new Exception("P0 editor launch reused a dirty workspace.");
            ExternalEditTransaction.Commit(newSession, null,
                ExternalEditDecision.Cancel);
            ExternalEditTransaction.CleanupCompletedWorkspaces();
            if (File.Exists(Path.Combine(orphan, "stale.txt")))
                throw new Exception("Orphan cleanup did not remove stale work.");

            // A locked former output must never be mistaken for a NEW edit.
            // Cancel completes even if Topaz still holds photo.jpg open, but
            // another Begin is blocked until the old file can be removed.
            var lockedCancel = ExternalEditTransaction.Begin(photo);
            using (var held = new FileStream(lockedCancel.BackupPath,
                       FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (ExternalEditTransaction.Commit(lockedCancel, null,
                    ExternalEditDecision.Cancel) is not null)
                    throw new Exception("Locked Cancel unexpectedly returned a saved path.");
                if (ExternalEditTransaction.FindPending() is not null)
                    throw new Exception("Locked Cancel left an active manifest.");
                if (!File.Exists(lockedCancel.BackupPath))
                    throw new Exception("Locked image was unexpectedly deleted.");
                try
                {
                    ExternalEditTransaction.Begin(other);
                    throw new Exception("Locked stale work was reused.");
                }
                catch (InvalidOperationException) { }
            }
            ExternalEditTransaction.CleanupCompletedWorkspaces();
            if (File.Exists(lockedCancel.BackupPath))
                throw new Exception("Released editor file could not be cleaned later.");
            var afterLockedCancel = ExternalEditTransaction.Begin(other);
            ExternalEditTransaction.Commit(afterLockedCancel, null,
                ExternalEditDecision.Cancel);

            // Saving may succeed while the editor still holds an ordinary
            // read handle without FILE_SHARE_DELETE. This is NOT a Save error.
            var lockedSave = ExternalEditTransaction.Begin(photo);
            WriteJpeg(lockedSave.BackupPath, 77);
            var expectedSaved = File.ReadAllBytes(lockedSave.BackupPath);
            using (var held = new FileStream(lockedSave.BackupPath,
                       FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var target = ExternalEditTransaction.Commit(lockedSave,
                    lockedSave.BackupPath, ExternalEditDecision.Save,
                    undoOptions: undoOptions);
                if (target != photo ||
                    !File.ReadAllBytes(photo).SequenceEqual(expectedSaved) ||
                    ExternalEditTransaction.FindPending() is not null)
                    throw new Exception("Locked cleanup incorrectly failed a completed Save.");
                try
                {
                    ExternalEditTransaction.Begin(other);
                    throw new Exception("Locked Save output was reused.");
                }
                catch (InvalidOperationException) { }
            }
            ExternalEditTransaction.CleanupCompletedWorkspaces();
            if (File.Exists(lockedSave.BackupPath))
                throw new Exception("Deferred locked Save workspace not cleaned.");
            var afterLockedSave = ExternalEditTransaction.Begin(other);
            ExternalEditTransaction.Commit(afterLockedSave, null,
                ExternalEditDecision.Cancel);

            // A locked ORIGINAL is different from a locked editor output:
            // a failed publication must retain the result, and the original
            // must still be safe to abandon while its handle is held.
            var lockedTarget=ExternalEditTransaction.Begin(photo);
            WriteJpeg(lockedTarget.BackupPath,111);
            var originalBeforeFailure=File.ReadAllBytes(photo);
            using(var heldTarget=new FileStream(photo,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                bool blocked=false;
                try
                {
                    ExternalEditTransaction.Commit(lockedTarget,lockedTarget.BackupPath,
                        ExternalEditDecision.Save,undoOptions:undoOptions);
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
                {
                    blocked=true;
                }
                if(!blocked||ExternalEditTransaction.FindPending()?.Id!=lockedTarget.Id||
                    !File.Exists(lockedTarget.BackupPath)||
                    !File.ReadAllBytes(photo).SequenceEqual(originalBeforeFailure))
                    throw new Exception("Failed target replacement lost the accepted result or original.");
                ExternalEditTransaction.Commit(lockedTarget,null,ExternalEditDecision.Cancel);
                if(ExternalEditTransaction.FindPending() is not null||
                    !File.ReadAllBytes(photo).SequenceEqual(originalBeforeFailure))
                    throw new Exception("Cancel depended on releasing the original's file handle.");
            }

            // A RAW input is staged verbatim for an explicitly RAW-enabled
            // external application. Cancel must never alter the camera file.
            var cameraRaw = Path.Combine(root, "camera.arw");
            var cameraBytes = new byte[] { 1, 33, 76, 9, 28, 119, 20 };
            File.WriteAllBytes(cameraRaw, cameraBytes);
            var rawSession = ExternalEditTransaction.Begin(cameraRaw);
            if (!File.ReadAllBytes(rawSession.BackupPath).SequenceEqual(cameraBytes) ||
                !rawSession.BackupPath.EndsWith(".arw", StringComparison.OrdinalIgnoreCase))
                throw new Exception("RAW source was not staged byte-for-byte.");
            // A DNG is a RAW output, not a still-image encoder extension.
            // Detect it before trying any preview/ExifTool operation.
            var dng = Path.Combine(rawSession.DirectoryPath, "photo.dng");
            File.WriteAllBytes(dng, [0x49, 0x49, 0x2A, 0x00]);
            if (ExternalEditTransaction.DetectResult(rawSession) != dng)
                throw new Exception("DNG output was not detected for RAW editing.");
            ExternalEditTransaction.Commit(rawSession, null, ExternalEditDecision.Cancel);
            if (!File.ReadAllBytes(cameraRaw).SequenceEqual(cameraBytes) ||
                ExternalEditTransaction.FindPending() is not null)
                throw new Exception("Cancel modified camera RAW or left active session.");

            // An internal crop/straighten must stage a PRIVATE file, even
            // while the external editor still holds its export without
            // FILE_SHARE_DELETE. The original export is immutable.
            var inner = ExternalEditTransaction.Begin(photo);
            // The real full-resolution edit renderer rejects tiny thumbnails.
            // Test the private workspace with a valid 64px editable output.
            WriteJpeg(inner.BackupPath, 101, 64);
            var exportedBytes = File.ReadAllBytes(inner.BackupPath);
            var editStager = typeof(JpegCropWriter).GetMethod(
                "EditExternalWorkspaceResult",
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic)
                ?? throw new Exception("Private internal-result staging missing.");
            string stagedPath;
            using (var editorHeld = new FileStream(inner.BackupPath,
                       FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                try
                {
                    stagedPath = (string)editStager.Invoke(null, [
                        inner.BackupPath, inner.DirectoryPath,
                        new PhotoEditStep[] {
                            new("brightness", Amount: 0.2)
                        }, CancellationToken.None])!;
                }
                catch (System.Reflection.TargetInvocationException ex)
                    when (ex.InnerException is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo
                        .Capture(ex.InnerException).Throw();
                    throw;
                }
                if (!Path.GetDirectoryName(stagedPath)!.EndsWith(
                        ".pcasa-internal", StringComparison.OrdinalIgnoreCase) ||
                    !File.ReadAllBytes(inner.BackupPath).SequenceEqual(exportedBytes) ||
                    !File.Exists(stagedPath))
                    throw new Exception(
                        "Internal edit modified an editor-owned external result.");
                var privateCopy = ExternalEditTransaction.Commit(inner, stagedPath,
                    ExternalEditDecision.SaveCopy, undoOptions: undoOptions);
                if (privateCopy is null || !File.Exists(privateCopy) ||
                    File.ReadAllBytes(privateCopy).SequenceEqual(exportedBytes))
                    throw new Exception(
                        "External Save Copy ignored the isolated internal edit.");
            }
            ExternalEditTransaction.CleanupCompletedWorkspaces();

            // A failed Save may persist its finalization intent before it
            // writes a byte. Cancel must be able to exit safely, without
            // applying that unfinished operation to the real original.
            var suspended = ExternalEditTransaction.Begin(photo);
            var preAbort = File.ReadAllBytes(photo);
            var writePending = typeof(ExternalEditTransaction).GetMethod(
                "WritePending", System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic)!;
            writePending.Invoke(null, [suspended with {
                Finalizing = ExternalEditDecision.Save,
                FinalTarget = photo
            }]);
            ExternalEditTransaction.Commit(suspended, null,
                ExternalEditDecision.Cancel);
            if (ExternalEditTransaction.FindPending() is not null ||
                !File.ReadAllBytes(photo).SequenceEqual(preAbort))
                throw new Exception(
                    "Canceled failed finalization trapped the editor or changed source.");

            // Conflict after accepting Save: the original was edited by
            // somebody else. Discard must preserve those newer bytes too.
            var conflictPhoto = Path.Combine(root, "conflicting-original.jpg");
            WriteJpeg(conflictPhoto, 41);
            var conflict = ExternalEditTransaction.Begin(conflictPhoto);
            var beforeConflict = File.ReadAllBytes(conflictPhoto);
            WriteJpeg(conflictPhoto, 83);
            var conflictBytes = File.ReadAllBytes(conflictPhoto);
            if (beforeConflict.SequenceEqual(conflictBytes))
                throw new Exception("Invalid conflicting-original fixture.");
            writePending.Invoke(null, [conflict with {
                Finalizing = ExternalEditDecision.Save, FinalTarget = conflictPhoto
            }]);
            ExternalEditTransaction.Commit(conflict, null, ExternalEditDecision.Cancel);
            if (ExternalEditTransaction.FindPending() is not null ||
                !File.ReadAllBytes(conflictPhoto).SequenceEqual(conflictBytes))
                throw new Exception("Conflicting original trapped the session or was overwritten on Cancel.");

            // RAW development paths preserve the original stem and use the
            // real export extension. Single and multi use the same mapping.
            var rawParent = Path.Combine(root, "Portugal");
            Directory.CreateDirectory(rawParent);
            var rawOriginal = Path.Combine(rawParent, "DSC1234.ARW");
            File.WriteAllBytes(rawOriginal, cameraBytes);
            var rawBatch = PanoramaTransaction.Begin([(123L, rawOriginal)], [], null, null,
                isPanorama: false, workspaceRoot: Path.Combine(root, "RawDevelopment"));
            try
            {
                var jpg = Path.ChangeExtension(rawBatch.Inputs[0], ".jpg");
                WriteJpeg(jpg, 83);
                var outputs = PanoramaTransaction.FindMultipleResults(rawBatch);
                var firstSnapshot = RawDevelopment.ReadStableOutputSnapshot(outputs);
                var secondSnapshot = RawDevelopment.ReadStableOutputSnapshot(outputs);
                if (firstSnapshot is null || secondSnapshot is null ||
                    !firstSnapshot.SequenceEqual(secondSnapshot) || firstSnapshot.Length != 1)
                    throw new Exception("Completed RAW export could not be observed stably.");
                using (var writing = new FileStream(jpg, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    if (RawDevelopment.ReadStableOutputSnapshot(outputs) is not null)
                        throw new Exception("RAW export was accepted while a writer still owned it.");
                if (outputs.Length != 1 || outputs[0].SourceIndex != 0 ||
                    PanoramaTransaction.CanSaveMultiple(rawBatch, outputs))
                    throw new Exception("RAW development output mapping failed.");
                var planned = RawDevelopment.Plan(rawBatch, outputs,
                    new RawOutputOptions(RawOutputLocation.Parallel));
                var expected = Path.Combine(root, "Portugal.jpg", "DSC1234.JPG");
                if (planned.Length != 1 || planned[0].Target != expected)
                    throw new Exception("RAW development parallel folder name changed.");
                Directory.CreateDirectory(Path.GetDirectoryName(expected)!);
                WriteJpeg(expected, 80);
                if (RawDevelopment.Plan(rawBatch, outputs,
                    new RawOutputOptions(RawOutputLocation.Parallel, Collision: RawOutputCollision.Skip)).Length != 0)
                    throw new Exception("RAW skip replaced an existing result.");
                var overwrite = RawDevelopment.Plan(rawBatch, outputs,
                    new RawOutputOptions(RawOutputLocation.Parallel, Collision: RawOutputCollision.Overwrite));
                if (overwrite.Single().ExistingHash is null || overwrite.Single().Target != expected)
                    throw new Exception("RAW overwrite lacked existing-file identity.");
                var copies = RawDevelopment.Plan(rawBatch, outputs,
                    new RawOutputOptions(RawOutputLocation.Parallel, Collision: RawOutputCollision.Copy));
                if (copies.Single().Target != Path.Combine(root, "Portugal.jpg", "DSC1234-Kopie.JPG"))
                    throw new Exception("RAW copy naming differs from existing naming rule.");
                var prefix = Path.Combine(root,"Developed");
                var tif = Path.ChangeExtension(jpg,".tif");
                if (RawDevelopment.Destination(rawOriginal,tif,
                        new RawOutputOptions(RawOutputLocation.Original, Prefix: prefix)) !=
                        Path.Combine(prefix,"Portugal","DSC1234.TIF") ||
                    RawDevelopment.Destination(rawOriginal,tif,
                        new RawOutputOptions(RawOutputLocation.Parallel, Prefix: prefix)) !=
                        Path.Combine(prefix,"Portugal.jpg","DSC1234.TIF") ||
                    RawDevelopment.Destination(rawOriginal,tif,
                        new RawOutputOptions(RawOutputLocation.Parallel, Prefix: prefix, RawFormatExtension:true)) !=
                        Path.Combine(prefix,"Portugal.TIF","DSC1234.TIF"))
                    throw new Exception("RAW prefix or independent directory extension failed.");
                if (RawDevelopment.ValidDirectoryExtension("") || RawDevelopment.ValidDirectoryExtension("."))
                    throw new Exception("Empty parallel extension accepted.");
                if (!File.ReadAllBytes(rawOriginal).SequenceEqual(cameraBytes))
                    throw new Exception("RAW development modified the original.");
            }
            finally { PanoramaTransaction.Cleanup(rawBatch); }

            // A stable 2/4 result set is incomplete, including duplicate
            // output formats for one source. Explicit partial acceptance
            // may move those files; a late third export must survive cleanup.
            var fourRaw=Enumerable.Range(1,4).Select(i=>
            {
                var path=Path.Combine(rawParent,"multi"+i+".ARW");
                File.WriteAllBytes(path,cameraBytes);
                return (Id:(long)(200+i),Path:path);
            }).ToArray();
            var multiRaw=PanoramaTransaction.Begin(fourRaw,[],null,null,
                isPanorama:false,workspaceRoot:Path.Combine(root,"MultiRaw"));
            try
            {
                var exportPaths=multiRaw.Inputs.Select(input=>Path.ChangeExtension(input,".jpg")).ToArray();
                WriteJpeg(exportPaths[0],81);
                WriteJpeg(exportPaths[1],82);
                var unmapped = Path.Combine(multiRaw.Directory, "unrelated.jpg");
                WriteJpeg(unmapped,84);
                var unmappedBytes = File.ReadAllBytes(unmapped);
                var partial=RawDevelopment.ReadStableOutputSnapshot(PanoramaTransaction.FindMultipleResults(multiRaw))!;
                if (partial.Length != 2 || partial.Any(output => output.Path == unmapped))
                    throw new Exception("An unmapped RAW export must not block or be attributed to a known source.");
                using (var activeWriter = File.Open(exportPaths[1], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var all = PanoramaTransaction.FindMultipleResults(multiRaw);
                    var ready = RawDevelopment.ReadStableOutputSnapshot(all, allowPartial: true);
                    if (RawDevelopment.ReadStableOutputSnapshot(all) is not null ||
                        ready is null || ready.Length != 1 || ready[0].SourceIndex != 0)
                        throw new Exception("An active RAW export must not block an independently completed file.");
                }
                if(partial.Length!=2||RawDevelopment.CoversAllSources(multiRaw,partial.Select(x=>x.SourceIndex))||
                    RawDevelopment.CoversAllSources(multiRaw,new[]{0,0,1,1})||
                    RawDevelopment.CoversAllSources(multiRaw,new[]{0,1,2,4})||
                    !RawDevelopment.CoversAllSources(multiRaw,new[]{3,2,1,0}))
                    throw new Exception("Batch completeness must cover four distinct valid sources.");
                var accepted=partial.Select(x=>x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var dest=Path.Combine(root,"MultiRawTargets");
                Directory.CreateDirectory(dest);
                foreach(var output in partial)
                {
                    var bytes=File.ReadAllBytes(output.Path);
                    var target=Path.Combine(dest,Path.GetFileName(output.Path));
                    using(var lease=File.Open(output.Path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete))
                    {
                        if(ServerSideFileMover.Move(output.Path,target)!=ServerSideFileMover.MoveMethod.Rename)
                            throw new Exception("Same-volume accepted batch export was copied.");
                    }
                    if(File.Exists(output.Path)||!File.ReadAllBytes(target).SequenceEqual(bytes))
                        throw new Exception("Batch move did not retain the accepted bytes.");
                }
                WriteJpeg(exportPaths[2],83);
                var lateBytes=File.ReadAllBytes(exportPaths[2]);
                var cleanup=typeof(PanoramaTransaction).GetMethod("CleanupAcceptedBatch",
                    System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
                var recovery=cleanup.Invoke(null,[multiRaw,partial,accepted,CancellationToken.None]) as string;
                if(recovery is null||!File.ReadAllBytes(Path.Combine(recovery,Path.GetFileName(exportPaths[2]))).SequenceEqual(lateBytes)||
                    !File.ReadAllBytes(Path.Combine(recovery,Path.GetFileName(unmapped))).SequenceEqual(unmappedBytes)||
                    fourRaw.Any(item=>!File.ReadAllBytes(item.Path).SequenceEqual(cameraBytes)))
                    throw new Exception("Late export or RAW original was lost during batch cleanup.");
            }
            finally{PanoramaTransaction.Cleanup(multiRaw);}

            var rawPanorama=PanoramaTransaction.Begin([(124L,rawOriginal),(125L,photo)], [], null, null,
                isPanorama:true,workspaceRoot:Path.Combine(root,"RawPanorama"));
            try
            {
                var output=new ExternalBatchOutput(0,Path.Combine(rawPanorama.Directory,"result.tif"));
                if(!RawDevelopment.RequiresOutputLocation(rawPanorama,output) ||
                    RawDevelopment.RequiresOutputLocation(rawPanorama,output with {Path=Path.ChangeExtension(output.Path,".arw")}) ||
                    RawDevelopment.Destination(rawPanorama,output,new RawOutputOptions(RawOutputLocation.Parallel)) !=
                        Path.Combine(root,"Portugal.Panorama","result-2px-Panorama.TIF"))
                    throw new Exception("Mixed RAW panorama output format or destination policy is incorrect.");
            }
            finally { PanoramaTransaction.Cleanup(rawPanorama); }

            // Panorama is the SAME flat workspace as a single external
            // session: no extra Panorama root and no session-GUID folder.
            var flatPano = PanoramaTransaction.Begin(
                [(1L, photo), (2L, other)], [], null, null);
            if (!flatPano.Directory.Equals(
                    ExternalEditTransaction.DirectoryPath,
                    StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(Path.Combine(flatPano.Directory,
                    ".pcasa-batch-session")) ||
                Directory.EnumerateDirectories(flatPano.Directory,
                    "session-*").Any())
                throw new Exception(
                    "Panorama did not share the one flat exchange directory.");
            try
            {
                ExternalEditTransaction.Begin(photo);
                throw new Exception(
                    "Single editor was launched over an active panorama.");
            }
            catch (InvalidOperationException) { }
            PanoramaTransaction.Cleanup(flatPano);
            if (File.Exists(Path.Combine(flatPano.Directory,
                    ".pcasa-batch-session")))
                throw new Exception("Panorama marker was not released.");
            var following = ExternalEditTransaction.Begin(photo);
            ExternalEditTransaction.Commit(following, null,
                ExternalEditDecision.Cancel);
            Console.WriteLine(
                "PASS: Locked editor output receives isolated internal edits; unfinished finalization cancels; flat shared panorama.");

            // Panorama and batch-edit program capabilities are independent.
            var panoramic = new ExternalEditorProgram("Pano", "pano.exe",
                "photo", Panorama: true);
            var batchEditor = new ExternalEditorProgram("Batch", "batch.exe",
                "photo", MultiEdit: true);
            var combined = new ExternalEditorProgram("Both", "both.exe",
                "photo", Panorama: true, MultiEdit: true);
            var selection = new[] { photo, other };
            var editorSettings = new ExternalEditorSettings
            {
                Programs = [panoramic, batchEditor, combined]
            };
            if (panoramic.MatchesMultiple(selection) ||
                !batchEditor.MatchesMultiple(selection) ||
                !combined.MatchesMultiple(selection) ||
                editorSettings.ForMultiple(selection).Count != 2 ||
                editorSettings.ForPanorama().Count != 2)
                throw new Exception("Panorama/multiple-edit program flags are conflated.");

            // Two staged images may have different output extensions or
            // editors may overwrite a staged file in place. Never map by
            // directory enumeration order; use staged/source identities.
            var batchRoot = Path.Combine(root, "Batch");
            var originals = new[] { File.ReadAllBytes(photo), File.ReadAllBytes(other) };
            var batch = PanoramaTransaction.Begin(
                [(1L, photo), (2L, other)], [], null, null,
                isPanorama: false, workspaceRoot: batchRoot);
            try
            {
                if (PanoramaTransaction.FindMultipleResults(batch).Length != 0)
                    throw new Exception(
                        "Unchanged copied inputs were reported as external batch results.");
                WriteJpeg(batch.Inputs[0], 205);
                var secondExport = Path.Combine(batch.Directory,
                    Path.GetFileNameWithoutExtension(batch.Inputs[1]) +
                    "-Enhanced.png");
                WritePng(secondExport, 120);
                var detected = PanoramaTransaction.FindMultipleResults(batch);
                if (detected.Length != 2 ||
                    detected.Count(x => x.SourceIndex == 0 &&
                        x.Path == batch.Inputs[0]) != 1 ||
                    detected.Count(x => x.SourceIndex == 1 &&
                        x.Path == secondExport) != 1)
                    throw new Exception("Multiple-edit output mapping lost a changed input/export.");
                if (PanoramaTransaction.CanSaveMultiple(batch, detected))
                    throw new Exception("Format-changing batch result was allowed to overwrite an original.");
                var sameFormat = new[]
                {
                    new ExternalBatchOutput(0, batch.Inputs[0]),
                    new ExternalBatchOutput(1, batch.Inputs[1])
                };
                if (!PanoramaTransaction.CanSaveMultiple(batch, sameFormat)||
                    !PanoramaTransaction.CanSaveMultiple(batch,[sameFormat[0]]))
                    throw new Exception("Same-format one-to-one full or partial batch cannot use Save.");
                var ambiguous = new[]
                {
                    new ExternalBatchOutput(0, batch.Inputs[0]),
                    new ExternalBatchOutput(0, batch.Inputs[0])
                };
                if (PanoramaTransaction.CanSaveMultiple(batch, ambiguous))
                    throw new Exception("Two results for one original enabled destructive Save.");
                if (PanoramaTransaction.CanSaveMultiple(batch with
                    { IsPanorama = true }, sameFormat))
                    throw new Exception("Panorama was offered in-place Save.");
                try
                {
                    PanoramaTransaction.MatchSourceIndex(batch, "unrelated.png");
                    throw new Exception("Unrelated result was assigned to an input.");
                }
                catch (InvalidDataException) { }
                if (!File.ReadAllBytes(photo).SequenceEqual(originals[0]) ||
                    !File.ReadAllBytes(other).SequenceEqual(originals[1]))
                    throw new Exception("Batch staging altered an original.");

                var intended = Path.Combine(root, "collision.jpg");
                WriteJpeg(intended, 33);
                if (ExternalCopyNames.NextAvailable(intended) !=
                    Path.Combine(root, "collision-Kopie.jpg"))
                    throw new Exception("Gallery and batch copy names diverged.");
                File.WriteAllText(Path.Combine(root, "collision-Kopie.jpg"), "reserved");
                if (ExternalCopyNames.NextAvailable(intended) !=
                    Path.Combine(root, "collision-Kopie-2.jpg"))
                    throw new Exception("Second collision did not allocate -Kopie-2.");
                var free = Path.Combine(root, "free-name.png");
                var firstCopy=ExternalCopyNames.NextAvailable(free,requireCopySuffix:true);
                var reserved=new HashSet<string>(StringComparer.OrdinalIgnoreCase){firstCopy};
                if(firstCopy!=Path.Combine(root,"free-name-Kopie.png")||
                    ExternalCopyNames.NextAvailable(free,reserved,requireCopySuffix:true)!=
                        Path.Combine(root,"free-name-Kopie-2.png"))
                    throw new Exception("Explicit batch copy failed to reserve unique suffixed names.");
                Directory.CreateDirectory(firstCopy);
                if(ExternalCopyNames.NextAvailable(free,requireCopySuffix:true)!=
                    Path.Combine(root,"free-name-Kopie-2.png"))
                    throw new Exception("Explicit copy did not skip a directory occupying its name.");
            }
            finally { PanoramaTransaction.Cleanup(batch); }

            // Only the explicit exchange directory is authoritative. A
            // separate file with ANY filename is a panorama result; an
            // unchanged input or a file in a foreign folder is NOT one.
            var panorama = PanoramaTransaction.Begin(
                [(1L, photo), (2L, other)], [], null, null,
                workspaceRoot: Path.Combine(root, "PanoramaTests"));
            try
            {
                if (PanoramaTransaction.FindResult(panorama) is not null)
                    throw new Exception(
                        "Unchanged source copies were reported as a panorama.");
                Directory.CreateDirectory(ExternalEditTransaction.DirectoryPath);
                var foreign = Path.Combine(ExternalEditTransaction.DirectoryPath,
                    "outside-this-session.jpg");
                WriteJpeg(foreign, 211);
                if (PanoramaTransaction.FindResult(panorama) is not null)
                    throw new Exception(
                        "Panorama illegally imported an export outside its exchange directory.");
                var output = Path.Combine(panorama.Directory, "arbitrary-output.jpg");
                WriteJpeg(output, 211);
                if (!PanoramaTransaction.CanEditSinglePanorama(panorama with
                    { Sources = [Path.ChangeExtension(photo, ".arw"), Path.ChangeExtension(other, ".arw")] },
                    [new ExternalBatchOutput(0, output)]) ||
                    PanoramaTransaction.CanEditSinglePanorama(panorama,
                        [new ExternalBatchOutput(0, Path.ChangeExtension(output, ".arw"))]) ||
                    PanoramaTransaction.CanEditSinglePanorama(panorama with { IsPanorama = false },
                        [new ExternalBatchOutput(0, output)]))
                    throw new Exception("Panorama editing must follow the actual single result format.");
                if (PanoramaTransaction.FindResult(panorama) != output)
                    throw new Exception(
                        "New panorama with unrelated filename was not discovered.");
                var competing = Path.Combine(panorama.Directory,
                    "second-panorama.jpg");
                WriteJpeg(competing, 177);
                var panoramaResults = PanoramaTransaction.FindPanoramaResults(panorama);
                if (panoramaResults.Length != 2 || !panoramaResults.Contains(output) ||
                    !panoramaResults.Contains(competing) ||
                    PanoramaTransaction.ResultStem(panorama, output, null) != "arbitrary-output-Panorama" ||
                    PanoramaTransaction.ResultStem(panorama, competing, null) != "second-Panorama" ||
                    PanoramaTransaction.CanEditSinglePanorama(panorama,
                        panoramaResults.Select(path => new ExternalBatchOutput(0, path)).ToArray()))
                    throw new Exception("Multiple panorama results must retain independent names and unknown source counts.");
                // The follow-up editor still requires a single unambiguous result.
                try
                {
                    PanoramaTransaction.FindResult(panorama);
                    throw new Exception(
                        "Ambiguous panorama exports were silently assigned.");
                }
                catch (InvalidDataException) { }
            }
            finally { PanoramaTransaction.Cleanup(panorama); }

            // The source may also be overwritten IN PLACE rather than
            // exported under a different name. Import must accept precisely
            // that changed local copy, and reject the other unchanged input.
            var overwrittenPanorama = PanoramaTransaction.Begin(
                [(1L, photo), (2L, other)], [], null, null,
                workspaceRoot: Path.Combine(root, "PanoramaOverwrite"));
            try
            {
                if (PanoramaTransaction.FindResult(overwrittenPanorama) is not null)
                    throw new Exception("Untouched panorama input was treated as output.");
                WriteJpeg(overwrittenPanorama.Inputs[0], 83);
                if (PanoramaTransaction.FindResult(overwrittenPanorama) !=
                    overwrittenPanorama.Inputs[0])
                    throw new Exception(
                        "Panorama result did not recognize overwritten same-name file.");
                var savedPanorama = PanoramaTransaction.Import(
                    overwrittenPanorama, overwrittenPanorama.Inputs[0]);
                if (!File.Exists(savedPanorama) ||
                    !File.ReadAllBytes(other).SequenceEqual(originals[1]))
                    throw new Exception(
                        "Overwritten panorama input was not published as a new result.");
            }
            finally { PanoramaTransaction.Cleanup(overwrittenPanorama); }

            // The follow-up editor receives only the generated JPG, can
            // reuse the same flat root or its own configured exchange root,
            // and never changes either camera original.
            var followupPano = PanoramaTransaction.Begin(
                [(1L, photo), (2L, other)], [], null, null,
                workspaceRoot: Path.Combine(root, "PanoramaFollowup"));
            var sourceBefore = File.ReadAllBytes(photo);
            var otherBefore = File.ReadAllBytes(other);
            PanoramaSession? followupSession = null;
            var checkpointMethod = typeof(PanoramaTransaction).GetMethod("CaptureResultCheckpoint", flags)!;
            var prepareFollowup = typeof(PanoramaTransaction).GetMethod("PrepareFollowup", flags)!;
            var cleanupFollowup = typeof(PanoramaTransaction).GetMethod("CleanupFollowup", flags)!;
            string CapturePanorama(string result)
            {
                var info = new FileInfo(result);
                return (string)checkpointMethod.Invoke(null, [followupPano, result, info.Length,
                    info.LastWriteTimeUtc, CancellationToken.None])!;
            }
            try
            {
                var panoramaFollowupExport = Path.Combine(followupPano.Directory, "export.jpg");
                WriteJpeg(panoramaFollowupExport, 80, 64);
                var baseBytes = File.ReadAllBytes(panoramaFollowupExport);
                var baseImage = CapturePanorama(panoramaFollowupExport);
                var edits = new PhotoEditSession(1L, EditableImageFormats.DecodeForEdit(baseImage));
                edits.Apply(new PhotoEditStep("brightness", Amount: .3));
                followupSession = (PanoramaSession)prepareFollowup.Invoke(null,
                    [followupPano, baseImage, edits.AppliedSteps.ToArray(), followupPano.Directory,
                        CancellationToken.None])!;
                if (followupSession.Id != followupPano.Id ||
                    PanoramaTransaction.FindResult(followupSession) is not null ||
                    File.ReadAllBytes(followupSession.Inputs[0]).SequenceEqual(baseBytes) ||
                    !File.ReadAllBytes(baseImage).SequenceEqual(baseBytes))
                    throw new Exception("Panorama follow-up lost its independent base or internal edits.");
                WriteJpeg(followupSession.Inputs[0], 150, 64);
                if (PanoramaTransaction.FindResult(followupSession) != followupSession.Inputs[0])
                    throw new Exception("Panorama follow-up did not detect the edited working image.");
                var checkpoint = CapturePanorama(followupSession.Inputs[0]);
                var checkpointBytes = File.ReadAllBytes(checkpoint);
                edits.Apply(new PhotoEditStep("external", ExternalPath: checkpoint));
                edits.Undo();
                if (edits.LatestExternalPath is not null) throw new Exception("Panorama undo failed.");
                edits.Redo();
                if (edits.LatestExternalPath != checkpoint) throw new Exception("Panorama redo failed.");
                cleanupFollowup.Invoke(null, [followupPano, followupSession]);
                followupSession = (PanoramaSession)prepareFollowup.Invoke(null,
                    [followupPano, baseImage, edits.AppliedSteps.ToArray(), Path.Combine(root, "PanoramaFollowupOther"),
                        CancellationToken.None])!;
                if (!File.ReadAllBytes(followupSession.Inputs[0]).SequenceEqual(checkpointBytes) ||
                    PanoramaTransaction.FindResult(followupSession) is not null)
                    throw new Exception("Successive panorama editor lost the accepted checkpoint.");
                cleanupFollowup.Invoke(null, [followupPano, followupSession]);
                followupSession = null;
                var staged = (string)materialize.Invoke(null, [baseImage,
                    Path.Combine(followupPano.Directory, ".pcasa-internal"), "final",
                    edits.AppliedSteps.ToArray(), CancellationToken.None])!;
                if (!File.ReadAllBytes(staged).SequenceEqual(checkpointBytes) ||
                    !File.ReadAllBytes(photo).SequenceEqual(sourceBefore) ||
                    !File.ReadAllBytes(other).SequenceEqual(otherBefore))
                    throw new Exception("Panorama edit materialization changed a camera original.");
            }
            finally
            {
                if (followupSession is not null)
                    cleanupFollowup.Invoke(null, [followupPano, followupSession]);
                PanoramaTransaction.Cleanup(followupPano);
            }

            // Alpha.49: never inherit Topaz's invented capture timestamps.
            // This regression exercises the real EXIF fields and real
            // SaveCopy/Save transactions, not a mocked metadata reader.
            var datedPhoto = Path.Combine(root, "20261119_140035.jpg");
            WriteJpeg(datedPhoto, 49, 64);
            var trueDates = new ExifDateMetadata.Fields(
                "2026:11:19 14:00:35", "2026:11:19 14:00:35",
                "2026:11:19 14:00:35");
            var fakeDates = new ExifDateMetadata.Fields(
                "2026:11:19 14:08:07", "2026:11:19 14:08:07",
                "2026:11:19 14:08:07");
            using (var writer = new ExifToolKeywordWriter.Session())
                writer.WriteExactExifDates(datedPhoto,
                    new Dictionary<string, string?>
                    {
                        ["EXIF:DateTimeOriginal"] = trueDates.DateTimeOriginal,
                        ["EXIF:CreateDate"] = trueDates.CreateDate,
                        ["EXIF:ModifyDate"] = trueDates.ModifyDate
                    });
            if (ExifDateMetadata.ReadFields(datedPhoto) != trueDates)
                throw new Exception("EXIF capture timestamp test image is invalid.");
            using var imageEditKeywords = new ExifToolKeywordWriter.Session();
            imageEditKeywords.Write(datedPhoto, ["Original-PCasa-Tag"]);
            var datedOriginalBytes = File.ReadAllBytes(datedPhoto);
            var topazCopy = ExternalEditTransaction.Begin(datedPhoto);
            WriteJpeg(topazCopy.BackupPath, 181, 64);
            using (var writer = new ExifToolKeywordWriter.Session())
                writer.WriteExactExifDates(topazCopy.BackupPath,
                    new Dictionary<string, string?>
                    {
                        ["EXIF:DateTimeOriginal"] = fakeDates.DateTimeOriginal,
                        ["EXIF:CreateDate"] = fakeDates.CreateDate,
                        ["EXIF:ModifyDate"] = fakeDates.ModifyDate
                    });
            imageEditKeywords.Write(topazCopy.BackupPath, ["Editor-only-Tag"]);
            var datedCopy = ExternalEditTransaction.Commit(
                topazCopy, topazCopy.BackupPath,
                ExternalEditDecision.SaveCopy, undoOptions: undoOptions)!;
            if (ExifDateMetadata.ReadFields(datedCopy) != trueDates ||
                ExifDateMetadata.ReadFields(datedPhoto) != trueDates ||
                !File.ReadAllBytes(datedPhoto).SequenceEqual(datedOriginalBytes) ||
                !imageEditKeywords.Read(datedCopy).SequenceEqual(new[] { "Original-PCasa-Tag" }))
                throw new Exception(
                    "Topaz SaveCopy changed original capture/digitization EXIF.");
            var topazSave = ExternalEditTransaction.Begin(datedPhoto);
            WriteJpeg(topazSave.BackupPath, 128, 64);
            using (var writer = new ExifToolKeywordWriter.Session())
                writer.WriteExactExifDates(topazSave.BackupPath,
                    new Dictionary<string, string?>
                    {
                        ["EXIF:DateTimeOriginal"] = fakeDates.DateTimeOriginal,
                        ["EXIF:CreateDate"] = fakeDates.CreateDate,
                        ["EXIF:ModifyDate"] = fakeDates.ModifyDate
                    });
            ExternalEditTransaction.Commit(topazSave, topazSave.BackupPath,
                ExternalEditDecision.Save, undoOptions: undoOptions);
            if (ExifDateMetadata.ReadFields(datedPhoto) != trueDates ||
                !imageEditKeywords.Read(datedPhoto).SequenceEqual(new[] { "Original-PCasa-Tag" }))
                throw new Exception("Topaz Save changed protected photo metadata.");
            var corrected = trueDates with
            {
                DateTimeOriginal = "2026:11:19 14:01:05"
            };
            var undoCountBeforeDateEdit = new UndoHistoryService(undoOptions)
                .GetVersions(datedCopy).Count();
            ExifDateMetadata.SaveExplicit(datedCopy, corrected,
                undoOptions: undoOptions);
            if (ExifDateMetadata.ReadFields(datedCopy) != corrected ||
                new UndoHistoryService(undoOptions).GetVersions(datedCopy).Count() != undoCountBeforeDateEdit)
                throw new Exception(
                    "Explicit EXIF correction failed or unexpectedly created an Undo snapshot.");
            var noDate = Path.Combine(root, "no-date.jpg");
            WriteJpeg(noDate, 58, 64);
            var noDateSession = ExternalEditTransaction.Begin(noDate);
            WriteJpeg(noDateSession.BackupPath, 118, 64);
            using (var writer = new ExifToolKeywordWriter.Session())
                writer.WriteExactExifDates(noDateSession.BackupPath,
                    new Dictionary<string, string?>
                    {
                        ["EXIF:DateTimeOriginal"] = fakeDates.DateTimeOriginal
                    });
            imageEditKeywords.Write(noDateSession.BackupPath, ["Editor-only-Tag"]);
            var noDateCopy = ExternalEditTransaction.Commit(noDateSession,
                noDateSession.BackupPath, ExternalEditDecision.SaveCopy,
                undoOptions: undoOptions)!;
            if (ExifDateMetadata.ReadFields(noDateCopy).DateTimeOriginal is not null ||
                imageEditKeywords.Read(noDateCopy).Count != 0)
                throw new Exception(
                    "External edit invented an EXIF capture date for a dateless photo.");
            var filenameCases = new[]
            {
                ("20261119_140035-Kopie.jpg", "2026:11:19 14:00:35"),
                ("IMG_20261119_140035.jpg", "2026:11:19 14:00:35"),
                ("PXL_20261119_140035123.jpg", "2026:11:19 14:00:35"),
                ("2026-11-19_14-00-35.jpg", "2026:11:19 14:00:35")
            };
            foreach (var (filename, expected) in filenameCases)
                if (PhotoDateFromFilename.Recognize(filename)?.AsExifDateTime != expected)
                    throw new Exception("Phone filename timestamp rejected: " + filename);
            if (PhotoDateFromFilename.Recognize("IMG-20261119-WA0001.jpg")
                    is not { Time: null } dateOnly ||
                dateOnly.Date != new DateOnly(2026, 11, 19) ||
                PhotoDateFromFilename.Recognize("IMG_20260230_256199.jpg") is not null)
                throw new Exception(
                    "Phone filename parser invented a time or accepted invalid fields.");
            Console.WriteLine(
                "PASS: Topaz Save/Copy preserves EXIF dates; explicit edits have Undo; phone filename conventions parsed.");

            Console.WriteLine(
                "PASS: Flat external exchange, timestamp/copy rules, DNG, batch mapping, and independent editor flags.");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private static void VerifyIndependentStaging(string root, string photo, byte[] original)
    {
        // RAW staging is byte-for-byte; no decoder or external EXE is needed.
        var raw = Path.Combine(root, "independent.arw");
        File.WriteAllBytes(raw, [1, 2, 3, 4, 5]);
        var blocked = Path.Combine(root, "blocked.jpg");
        // SourceFileLocks deliberately uses bounded stripes. Exercise unrelated
        // locks, not a random hash-stripe collision.
        while (ReferenceEquals(SourceFileLocks.ForPath(blocked), SourceFileLocks.ForPath(photo)) ||
               ReferenceEquals(SourceFileLocks.ForPath(blocked), SourceFileLocks.ForPath(raw)))
            blocked = Path.Combine(root, Guid.NewGuid().ToString("N") + ".jpg");
        File.WriteAllBytes(blocked, original);

        var scheduler = new PCasaScheduler();
        using var ownerEntered = new ManualResetEventSlim(false);
        using var releaseOwner = new ManualResetEventSlim(false);
        using var sameStageEntered = new ManualResetEventSlim(false);
        try
        {
            var owner = scheduler.EnqueueAsync("test:blocked-metadata",
                SchedulerPriority.Background, token =>
                {
                    using var source = SourceFileLocks.Enter(blocked, token);
                    ownerEntered.Set();
                    // Simulate native SMB/ExifTool I/O that cannot yield yet.
                    if (!releaseOwner.Wait(TimeSpan.FromSeconds(30)))
                        throw new TimeoutException("Test metadata owner was not released.");
                    return Task.CompletedTask;
                }, workKind: SchedulerWorkKind.Catalog);
            if (!ownerEntered.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Test metadata owner did not enter.");
            using var interaction = scheduler.BeginExternalEditInteraction();
            var single = scheduler.RunAsync("external:stage:test-single",
                SchedulerPriority.ManualAction,
                token => ExternalEditTransaction.Begin(photo, token),
                workKind: SchedulerWorkKind.ExternalStaging)
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (owner.IsCompleted || !File.ReadAllBytes(single.BackupPath).SequenceEqual(original))
                throw new Exception("Single external staging did not overlap the unrelated catalog owner.");
            ExternalEditTransaction.Commit(single, null, ExternalEditDecision.Cancel);

            var batch = scheduler.RunAsync("external:multi-stage:test-raw",
                SchedulerPriority.ManualAction,
                token => PanoramaTransaction.Begin([(1L, raw)], [], null, null,
                    token, isPanorama: false),
                workKind: SchedulerWorkKind.ExternalStaging)
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            try
            {
                if (owner.IsCompleted ||
                    !File.ReadAllBytes(batch.Inputs[0]).SequenceEqual(File.ReadAllBytes(raw)))
                    throw new Exception("RAW staging did not overlap the unrelated catalog owner.");
            }
            finally { PanoramaTransaction.Cleanup(batch); }

            var same = scheduler.RunAsync("external:stage:test-same-source",
                SchedulerPriority.ManualAction, token =>
                {
                    sameStageEntered.Set();
                    return ExternalEditTransaction.Begin(blocked, token);
                }, workKind: SchedulerWorkKind.ExternalStaging);
            if (!sameStageEntered.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Same-source staging was not independently dispatched.");
            if (same.Wait(TimeSpan.FromMilliseconds(200)))
                throw new Exception("External staging bypassed the original-file lock.");
            releaseOwner.Set();
            var session = same.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            ExternalEditTransaction.Commit(session, null, ExternalEditDecision.Cancel);
            if (!File.ReadAllBytes(blocked).SequenceEqual(original))
                throw new Exception("Staging modified the original.");
            Console.WriteLine("PASS: single and RAW staging bypass unrelated catalog work, not the source lock.");
        }
        finally
        {
            releaseOwner.Set();
            scheduler.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }
    }

    private static void VerifyDates(string path, DateTime creation,
        DateTime modified)
    {
        if (Math.Abs((File.GetCreationTimeUtc(path) - creation).TotalSeconds) > 2 ||
            File.GetLastWriteTimeUtc(path) <= modified)
            throw new Exception("Save Copy did not preserve creation and publish a new modification timestamp.");
    }

    private static void WritePng(string path, byte brightness)
    {
        const int width = 8, height = 8;
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = brightness;
            pixels[i + 1] = (byte)(255 - brightness);
            pixels[i + 2] = brightness;
            pixels[i + 3] = 255;
        }
        var image = BitmapSource.Create(width, height, 96, 96,
            PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new FileStream(path, FileMode.Create,
            FileAccess.Write, FileShare.None);
        encoder.Save(stream);
        stream.Flush(true);
    }

    private static void WriteJpeg(string path, byte brightness, int size = 8)
    {
        var width = size;
        var height = size;
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = brightness;
            pixels[i + 1] = (byte)(255 - brightness);
            pixels[i + 2] = brightness;
            pixels[i + 3] = 255;
        }
        var image = BitmapSource.Create(width, height, 96, 96,
            PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new JpegBitmapEncoder { QualityLevel = 94 };
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new FileStream(path, FileMode.Create,
            FileAccess.Write, FileShare.None);
        encoder.Save(stream);
        stream.Flush(true);
    }
}
