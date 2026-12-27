using System.Reflection;
using System.IO;
using PCasa.App.Controls;
using PCasa.App.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using PCasa.App;
using PCasa.App.Data;

internal static class ManualFaceReviewFlow
{
    internal static void Run(MainWindow main)
    {
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=typeof(MainWindow);
        // Block the real admission lane's worker deliberately. The UI
        // must still process an independent input-priority callback.
        using(var release=new ManualResetEventSlim(false))
        {
            var method=type.GetMethod("ReadOrAcceptAutomaticAsync",flags)!.MakeGenericMethod(typeof(int));
            var admission=(Task<int>)method.Invoke(main,new object[]{(Func<int>)(()=>
            {
                if(!release.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException("Admission fixture timeout");
                return 42;
            })})!;
            try
            {
                bool pulse=false;
                main.Dispatcher.BeginInvoke(DispatcherPriority.Input,new Action(()=>pulse=true));
                Pump(main);
                if(!pulse||admission.IsCompleted)
                    throw new Exception("Blocked automatic admission occupied the WPF dispatcher.");
            }
            finally{release.Set();}
            var until=DateTime.UtcNow.AddSeconds(15);
            while(!admission.IsCompleted&&DateTime.UtcNow<until){Pump(main);Thread.Sleep(10);}
            if(!admission.IsCompleted||admission.GetAwaiter().GetResult()!=42)
                throw new Exception("Automatic admission did not complete after release.");
        }
        var scope=type.GetField("_manualFaceReviewImages",flags)!;
        var publish=type.GetMethod("PublishManualFaceRows",flags)!;
        var panel=(Border)main.FindName("ManualFaceReviewPanel")!;
        var list=(ListBox)main.FindName("ManualFaceReviewList")!;
        var toggle=(CheckBox)main.FindName("ManualFaceGroupToggle")!;
        var actions=(Panel)main.FindName("ManualFaceActions")!;
        var assign=(Button)main.FindName("ManualFaceAssignButton")!;
        var rows=new[]{
            new MainWindow.ManualFaceReviewRow(new FacePersonOperations.Face(long.MaxValue-1,long.MaxValue-1,123,FaceAssignmentState.Automatic,.1,.1,.5,.5),"Anna"),
            new MainWindow.ManualFaceReviewRow(new FacePersonOperations.Face(long.MaxValue-2,long.MaxValue-2,124,FaceAssignmentState.Automatic,.1,.1,.5,.5),"Bob"),
            new MainWindow.ManualFaceReviewRow(new FacePersonOperations.Face(long.MaxValue-3,long.MaxValue-3,123,FaceAssignmentState.Automatic,.1,.1,.5,.5),"Anna")};
        var old=scope.GetValue(main);
        var previousToggle=toggle.IsChecked;
        var appearance=type.GetField("_appearance",flags)!.GetValue(main)!;
        var grouping=appearance.GetType().GetProperty("GroupFaceReview")!;
        var previousGrouping=(bool)grouping.GetValue(appearance)!;
        var fileSelection=(HashSet<long>)type.GetField("_selectedImageIds",flags)!.GetValue(main)!;
        var originalFiles=fileSelection.ToArray();
        var blocked=type.GetProperty("FaceFileOperationsBlocked",flags)!;
        var surface=(BrowseGallerySurface)main.FindName("BrowseSurface")!;
        var scheduler=(PCasaScheduler)type.GetField("_scheduler",flags)!.GetValue(main)!;
        // Alpha.207: an idle follow-up queued behind an import must be
        // retired immediately, not awaited until the catalog lane is free.
        var stopMatching=type.GetMethod("StopFaceMatchingFollowUpAsync",flags)!;
        var matchingTaskField=type.GetField("_faceMatchingTask",flags)!;
        var matchingCancellationField=type.GetField("_faceMatchingCancellation",flags)!;
        var openingField=type.GetField("_openingManualFaceReview",flags)!;
        bool previousOpening=(bool)openingField.GetValue(main)!;
        openingField.SetValue(main,true);
        void WaitFor(Task task,string message)
        {
            var until=DateTime.UtcNow.AddSeconds(5);
            while(!task.IsCompleted&&DateTime.UtcNow<until){Pump(main);Thread.Sleep(10);}
            if(!task.IsCompleted)throw new Exception(message);
            task.GetAwaiter().GetResult();
        }
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseImport=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? blocker=null;
        using(var cancelMatching=new CancellationTokenSource())
        {
            try
            {
                WaitFor((Task)stopMatching.Invoke(main,null)!,"Previous matching did not stop.");
                blocker=scheduler.EnqueueAsync("test:207:import",SchedulerPriority.ManualAction,async token=>
                {
                    started.TrySetResult();
                    await releaseImport.Task.WaitAsync(token);
                },workKind:SchedulerWorkKind.Catalog);
                WaitFor(started.Task,"Import fixture did not occupy the catalog lane.");
                bool matchingRan=false;
                var queued=scheduler.EnqueueAsync(FaceRegrouping.FollowUpKey,SchedulerPriority.Idle,token=>
                { matchingRan=true;return Task.CompletedTask; },cancellationToken:cancelMatching.Token,
                    workKind:SchedulerWorkKind.Catalog);
                async Task ObserveMatching(){try{await queued;}catch(OperationCanceledException){}}
                matchingCancellationField.SetValue(main,cancelMatching);
                matchingTaskField.SetValue(main,ObserveMatching());
                WaitFor((Task)stopMatching.Invoke(main,null)!,"Opening a face review waited behind the import.");
                if(!queued.IsCanceled||matchingRan||blocker.IsCompleted)
                    throw new Exception("Idle regrouping was not retired while the catalog lane remained busy.");
            }
            finally
            {
                matchingTaskField.SetValue(main,null);matchingCancellationField.SetValue(main,null);
                openingField.SetValue(main,previousOpening);
                releaseImport.TrySetResult();
                if(blocker is not null)WaitFor(blocker,"Import fixture did not finish.");
            }
        }
        var transfer=type.GetMethod("TransferGalleryFilesAsync",flags)!;
        var core=type.GetMethod("TransferGalleryFilesCoreAsync",flags)!;
        var folder=Path.Combine(Path.GetTempPath(),"PCasa-FaceTransfer-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var source=Path.Combine(folder,"test.jpg");
        File.WriteAllBytes(source,new byte[]{1,2,3,4});
        try
        {
            scope.SetValue(main,new HashSet<long>(rows.Select(r=>r.Face.ImageId)));
            type.GetMethod("EnterManualFaceLayout",flags)!.Invoke(main,null);
            var emptyPanel=(FrameworkElement)main.FindName("EmptyPanel")!;
            type.GetMethod("UpdateEmptyCatalogPanel",flags)!.Invoke(main,new object[]{true});
            if(emptyPanel.Visibility!=Visibility.Collapsed)
                throw new Exception("Empty-catalog notice must stay hidden before the first recognized face.");
            toggle.IsChecked=true;
            if(grouping.GetValue(appearance) is not true)
                throw new Exception("Grouping toggle did not persist its enabled state.");
            var savedAppearance=System.Text.Json.JsonSerializer.Serialize(appearance,appearance.GetType());
            var reloaded=System.Text.Json.JsonSerializer.Deserialize(savedAppearance,appearance.GetType())!;
            if(grouping.GetValue(reloaded) is not true)
                throw new Exception("Grouping state did not survive appearance serialization.");
            var progressPreference=appearance.GetType().GetProperty("ProgressHiddenByUser")!;
            var originalProgress=progressPreference.GetValue(appearance);
            try
            {
                foreach(bool hidden in new[]{true,false})
                {
                    type.GetMethod("OnProgressUserHiddenChanged",flags)!.Invoke(main,new object[]{hidden});
                    var settingsFile=(string)type.GetField("_appearanceFile",flags)!.GetValue(main)!;
                    var saved=File.ReadAllText(settingsFile);
                    var restored=System.Text.Json.JsonSerializer.Deserialize(saved,appearance.GetType())!;
                    if(!Equals(progressPreference.GetValue(restored),hidden))
                        throw new Exception("Progress visibility did not survive user-settings serialization.");
                }
            }
            finally
            {
                progressPreference.SetValue(appearance,originalProgress);
                type.GetMethod("SaveAppearance",flags)!.Invoke(main,null);
            }
            type.GetMethod("LeaveManualFaceLayout",flags)!.Invoke(main,null);
            toggle.IsChecked=false;
            type.GetMethod("EnterManualFaceLayout",flags)!.Invoke(main,null);
            if(toggle.IsChecked!=true)throw new Exception("Opening another face review lost the saved grouping preference.");
            toggle.IsChecked=false;
            if(grouping.GetValue(appearance) is not false)
                throw new Exception("Grouping toggle did not persist its disabled state.");
            publish.Invoke(main,new object[]{rows,true});
            Pump(main);
            if(list.SelectionMode!=SelectionMode.Extended||actions.Children.OfType<Button>().Count()!=6||DockPanel.GetDock(actions)!=Dock.Left||
                actions.Children[5]!=main.FindName("ManualFaceIgnoreAllButton")||
                DockPanel.GetDock((Button)main.FindName("ManualFaceCloseButton")!)!=Dock.Right)
                throw new Exception("One extended selection and one shared action bar required.");
            if(main.FindName("FolderSidebarPanel") is FrameworkElement sidebar&&sidebar.IsVisible)
                throw new Exception("Face workspace must hide folder sidebar.");
            fileSelection.Clear();fileSelection.Add(42);
            var frameSelect=type.GetMethod("SelectFaceFromGalleryFrame",flags)!;
            if(frameSelect.Invoke(main,new object[]{rows[0].Face.ImageId,rows[0].Face.Id,System.Windows.Input.ModifierKeys.None}) is not true||
               frameSelect.Invoke(main,new object[]{rows[1].Face.ImageId,rows[1].Face.Id,System.Windows.Input.ModifierKeys.Control}) is not true||
               list.SelectedItems.Count!=2||!list.SelectedItems.Contains(rows[0])||!list.SelectedItems.Contains(rows[1]))
                throw new Exception("Clicking gallery face frames did not select the corresponding faces.");
            list.SelectedItems.Clear();
            list.SelectedItems.Add(rows[0]);list.SelectedItems.Add(rows[1]);
            var selectedFrames=(IReadOnlySet<long>)typeof(BrowseGallerySurface)
                .GetMethod("CaptureSelectedReviewFaces",flags)!.Invoke(surface,null)!;
            var allFrames=(IReadOnlyDictionary<long,FacePersonFilter.Bounds[]>)typeof(BrowseGallerySurface)
                .GetMethod("CaptureReviewBounds",flags)!.Invoke(surface,null)!;
            if(!selectedFrames.SetEquals(new[]{rows[0].Face.Id,rows[1].Face.Id})||
                allFrames.Values.SelectMany(f=>f).Count()!=3)
                throw new Exception("Crop selection must preserve the authoritative face bounds.");
            var visible=typeof(BrowseGallerySurface).GetMethod("VisibleReviewFaces",flags)!;
            var highlights=(IReadOnlySet<long>)type.GetMethod("ManualReviewPhotoHighlights",flags)!.Invoke(main,null)!;
            if(!highlights.SetEquals(new[]{rows[0].Face.ImageId,rows[1].Face.ImageId})||
                ((IEnumerable<FacePersonFilter.Bounds>)visible.Invoke(surface,new object[]{rows[2].Face.ImageId})!).Any())
                throw new Exception("Crop selection must highlight only source photos and hide unselected frames.");
            var inlineHost=(Grid)main.FindName("MainLayout")!;
            var inline=new Grid();
            var previewType=type.Assembly.GetType("PCasa.App.FaceReviewPhotoWindow")!;
            previewType.GetMethod("AttachInlinePreview",BindingFlags.Static|BindingFlags.NonPublic)!
                .Invoke(null,new object[]{inlineHost,inline});
            try
            {
                if(inline.IsHitTestVisible||Grid.GetRowSpan(inline)!=inlineHost.RowDefinitions.Count||
                    Panel.GetZIndex(inline)!=int.MaxValue||!inlineHost.Children.Contains(inline))
                    throw new Exception("Held preview must cover the existing window without owning mouse input.");
            }
            finally{inlineHost.Children.Remove(inline);}
            if(!fileSelection.SetEquals(new[]{42L}))
                throw new Exception("Selecting faces populated the global file selection.");
            if(blocked.GetValue(main) is not true||surface.FileDragAllowed?.Invoke()!=true)
                throw new Exception("Manual face workspace must allow only its copy-drag exception.");
            var dragSelection=type.GetMethod("ManualReviewDragSelection",flags)!;
            if(((long[])dragSelection.Invoke(main,new object[]{42L})!).Length!=0||
                !((long[])dragSelection.Invoke(main,new object[]{rows[0].Face.ImageId})!).SequenceEqual(new[]{rows[0].Face.ImageId}))
                throw new Exception("Review drag leaked global file selection or out-of-scope photos.");
            var cropClick=type.GetMethod("SelectManualReviewCrop",flags)!;
            cropClick.Invoke(main,new object[]{rows[0],System.Windows.Input.ModifierKeys.None});
            if(list.SelectedItems.Count!=1||!list.SelectedItems.Contains(rows[0]))
                throw new Exception("Plain click must select the clicked face.");
            cropClick.Invoke(main,new object[]{rows[0],System.Windows.Input.ModifierKeys.None});
            if(list.SelectedItems.Count!=1||!list.SelectedItems.Contains(rows[0]))
                throw new Exception("Plain re-click must not toggle selection.");
            ((FaceReviewListBox)list).ClearFaceSelection();
            if(list.SelectedItems.Count!=0||((IReadOnlySet<long>)type.GetMethod("ManualReviewPhotoHighlights",flags)!.Invoke(main,null)!).Count!=0)
                throw new Exception("Empty space selection must clear highlights.");
            list.SelectedItems.Add(rows[0]);list.SelectedItems.Add(rows[1]);
            var before=scheduler.Snapshot().Where(j=>j.Key.StartsWith("gallery:file-transfer:")||
                j.Key.StartsWith("gallery:delete:")).Select(j=>j.Key).ToHashSet();
            // The same live entry point used by real Drop, Paste and Duplicate
            // must reject even direct invocations. Also check the core overload.
            foreach(var move in new[]{false,true})
            {
                var t=(Task)transfer.Invoke(main,new object[]{new[]{source},folder,move})!;
                var c=(Task)core.Invoke(main,new object[]{new[]{source},folder,move,false,false})!;
                if(!t.IsCompletedSuccessfully||!c.IsCompletedSuccessfully)
                    throw new Exception("Face transfer reached asynchronous admission.");
            }
            // Exercise the real gesture/clipboard entry points in addition
            // to both transfer overloads; none may admit even a pending job.
            type.GetMethod("BrowseSurface_ImagesDragRequested",flags)!.Invoke(main,
                new object[]{surface,new BrowseImageClickedEventArgs(42,System.Windows.Input.ModifierKeys.Control)});
            foreach(var method in new[]{"CopyGalleryFilesToClipboardAsync","PasteGalleryFilesAsync","DeleteSelectedImagesAsync","RenameImageAsync","RenameImageWithNameAsync"})
            {
                object?[] parameters=method switch
                {
                    "CopyGalleryFilesToClipboardAsync"=>new object?[]{false},
                    "DeleteSelectedImagesAsync"=>new object?[]{"FaceReviewProtectedFixture",new[]{42L},null},
                    "RenameImageAsync"=>new object?[]{42L},
                    "RenameImageWithNameAsync"=>new object?[]{42L,"renamed"},
                    _=>Array.Empty<object?>()
                };
                if(type.GetMethod(method,flags)!.Invoke(main,parameters) is not Task {IsCompletedSuccessfully:true})
                    throw new Exception("Protected entry point did not immediately reject "+method);
            }
            type.GetMethod("DuplicateImage",flags)!.Invoke(main,new object[]{42L});
            if(!before.SetEquals(scheduler.Snapshot().Where(j=>j.Key.StartsWith("gallery:file-transfer:")||
                    j.Key.StartsWith("gallery:delete:")).Select(j=>j.Key))||
                Directory.GetFiles(folder).Length!=1||!File.ReadAllBytes(source).SequenceEqual(new byte[]{1,2,3,4}))
                throw new Exception("Face selection created a file operation or changed the source.");
            toggle.IsChecked=true;Pump(main);
            AssertFacePalette(main,list);
            // The virtual panel must visibly separate existing groups, not
            // merely reorder a flat list of identical-looking tiles.
            var layout=(Array)typeof(FaceReviewWrapPanel)
                .GetMethod("BuildGroupedLayout",BindingFlags.Static|BindingFlags.NonPublic)!
                .Invoke(null,new object[]{new long?[]{123,123,124,124,null,null,null,125,125,125,125,125},4})!;
            int G(int i,string property)=>(int)layout.GetValue(i)!.GetType().GetProperty(property)!.GetValue(layout.GetValue(i))!;
            if(layout.Length!=4||G(0,"Column")!=0||G(0,"Columns")!=2||
                G(1,"Column")!=2||G(1,"Shelf")!=G(0,"Shelf")||
                G(2,"Row")!=1||!Equals(layout.GetValue(2)!.GetType().GetProperty("IsGroup")!.GetValue(layout.GetValue(2)),false)||G(3,"Columns")!=4||G(3,"Rows")!=2||G(3,"Row")!=2||
                list.Items.Cast<MainWindow.ManualFaceReviewRow>().Any(row=>!row.Grouped))
                throw new Exception("Grouped face layout does not separate identities.");
            if(!list.Items.Cast<object>().SequenceEqual(new object[]{rows[0],rows[2],rows[1]})||
                list.SelectedItems.Count!=2||!list.SelectedItems.Contains(rows[0])||!list.SelectedItems.Contains(rows[1]))
                throw new Exception("Grouping must preserve the cross-group selection.");
            var selected=(MainWindow.ManualFaceReviewRow[])type.GetMethod("DecisionRows",flags)!.Invoke(main,new object[]{assign})!;
            if(selected.Length!=2||!selected.Contains(rows[0])||!selected.Contains(rows[1])||!assign.IsEnabled)
                throw new Exception("Shared action does not target selected faces.");
            var groupedList=(FaceReviewListBox)list;
            groupedList.SelectFaceGroup(0,2,false,false);
            if(list.SelectedItems.Count!=2||!list.SelectedItems.Contains(rows[0])||!list.SelectedItems.Contains(rows[2]))
                throw new Exception("Group header did not select the whole identity.");
            groupedList.SelectFaceGroup(2,1,true,false);
            if(list.SelectedItems.Count!=3)throw new Exception("Ctrl group selection did not extend selection.");
            list.SelectedItems.Remove(rows[2]);
            if(list.SelectedItems.Count!=2||list.SelectedItems.Contains(rows[2]))
                throw new Exception("Individual deselection within a group failed.");
            groupedList.SelectFaceGroup(2,1,true,false);
            if(list.SelectedItems.Count!=1||!list.SelectedItems.Contains(rows[0]))
                throw new Exception("Ctrl group selection did not toggle whole group.");
            list.SelectAll();
            if(list.SelectedItems.Count!=3)throw new Exception("Select all must include all faces.");
            if(!fileSelection.SetEquals(new[]{42L}))
                throw new Exception("Group selection changed the file-operation selection.");
            var moveGroup=type.GetMethod("MoveManualFaceGroup",flags)!;
            var undoGroup=type.GetMethod("UndoManualFaceGrouping",flags)!;
            var firstIdentity=rows[0].Face.PersonId;
            var otherIdentity=rows[1].Face.PersonId;
            if(moveGroup.Invoke(main,new object?[]{new[]{rows[1].Face.Id},rows[0],true}) is not true||
                rows[0].DisplayGroupId!=firstIdentity||rows[0].DisplayGroupId!=rows[1].DisplayGroupId||
                rows[0].DisplayGroupId!=rows[2].DisplayGroupId||
                rows[0].Face.PersonId!=firstIdentity||rows[1].Face.PersonId!=otherIdentity||
                rows[0].DisplayGroupName!=rows[0].Name||rows[1].Name!="Bob"||
                type.GetMethod("CanConfirmManualRows",flags)!.Invoke(main,new object[]{new[]{rows[0],rows[1]}}) is not true||
                !Equals(type.GetMethod("ManualFaceConfirmTarget",flags)!.Invoke(main,new object[]{rows[1]}),firstIdentity))
                throw new Exception("Manual grouping must preserve proposals and original person identities.");
            if(moveGroup.Invoke(main,new object?[]{new[]{rows[1].Face.Id},null,false}) is not true||
                rows[1].DisplayGroupId is not null)
                throw new Exception("Dragging into empty space must detach the face.");
            if(undoGroup.Invoke(main,null) is not true||rows[1].DisplayGroupId!=rows[0].DisplayGroupId||
                undoGroup.Invoke(main,null) is not true||rows[1].DisplayGroupId==rows[0].DisplayGroupId)
                throw new Exception("Undo did not restore the previous face grouping.");
            var preferredMerge=type.GetMethod("PreferredManualMergeGroup",BindingFlags.Static|BindingFlags.NonPublic)!;
            var mergeGroups=type.GetMethod("MergeManualFaceGroups",flags)!;
            if(preferredMerge.Invoke(null,new object[]{rows[0],rows[1]}) is not null)
                throw new Exception("Different named groups must request a name choice.");
            if(mergeGroups.Invoke(main,new object[]{123L,124L,123L}) is not true||
                rows.Any(r=>r.DisplayGroupId!=123||r.DisplayGroupName!="Anna")||
                rows[1].Face.PersonId!=124||
                undoGroup.Invoke(main,null) is not true||rows[1].DisplayGroupId!=124)
                throw new Exception("Merging whole groups with the source name must be atomic and undoable.");
            if(mergeGroups.Invoke(main,new object[]{123L,124L,124L}) is not true||
                rows.Any(r=>r.DisplayGroupId!=124||r.DisplayGroupName!="Bob")||
                !Equals(type.GetMethod("ManualFaceConfirmTarget",flags)!.Invoke(main,new object[]{rows[0]}),124L)||
                undoGroup.Invoke(main,null) is not true||rows[0].DisplayGroupId!=123)
                throw new Exception("Merging whole groups with the target name must preserve confirmation and undo.");
            // Reproduce the reported failure: two rejected named suggestions
            // from the SAME original group form a new unnamed group.
            if(moveGroup.Invoke(main,new object?[]{new[]{rows[0].Face.Id,rows[2].Face.Id},null,false}) is not true||
                moveGroup.Invoke(main,new object?[]{new[]{rows[0].Face.Id},rows[2],true}) is not true||
                rows[0].DisplayGroupId is not long manualGroup||rows[2].DisplayGroupId!=manualGroup||
                rows[0].DisplayGroupName!="?"||rows[2].DisplayGroupName!="?"||
                type.GetMethod("CanConfirmManualRows",flags)!.Invoke(main,new object[]{new[]{rows[0]}}) is not false)
                throw new Exception("New manual group must not inherit the rejected original name.");
            var mergeResults=type.GetMethod("MergeManualFaceReviewResults",flags)!;
            var changedRow=new MainWindow.ManualFaceReviewRow(rows[0].Face with {PersonId=124},"Bob");
            var newcomer=new MainWindow.ManualFaceReviewRow(new FacePersonOperations.Face(107,rows[0].Face.ImageId,122,
                FaceAssignmentState.Automatic,.1,.1,.5,.5),"Anna");
            // Latest raw identity changed, one old row is temporarily absent,
            // and a lower-numbered person with the same name arrives.
            mergeResults.Invoke(main,new object[]{new[]{changedRow,rows[1],newcomer}});
            if(changedRow.DisplayGroupId!=manualGroup||rows[2].DisplayGroupId!=manualGroup||
                changedRow.DisplayGroupName!="?"||newcomer.DisplayGroupId!=123||
                list.Items.Count!=4||!list.Items.Contains(rows[2]))
                throw new Exception("An incremental result moved or removed an existing review face.");
            if(undoGroup.Invoke(main,null) is not true||changedRow.DisplayGroupId is not null||
                rows[2].DisplayGroupId is not null||newcomer.DisplayGroupId!=123||
                undoGroup.Invoke(main,null) is not true||changedRow.DisplayGroupId!=123||
                rows[2].DisplayGroupId!=123||newcomer.DisplayGroupId!=123)
                throw new Exception("Undo must affect only manual movement, not later recognition results.");
            publish.Invoke(main,new object[]{rows,false});
            if(type.GetProperty("FaceMatchingMayRun",flags)!.GetValue(main) is not false)
                throw new Exception("Idle regrouping must be fenced throughout a manual review.");
            toggle.IsChecked=false;Pump(main);
            if(list.Items.Cast<MainWindow.ManualFaceReviewRow>().Any(row=>row.Grouped)||
                list.SelectedItems.Count!=3)
                throw new Exception("Ungrouping must restore the flat layout and preserve selection.");
            list.UnselectAll();
            if(assign.IsEnabled)throw new Exception("No selection must disable actions.");
            var photoSelection=(HashSet<long>)type.GetField("_manualPhotoSelection",flags)!.GetValue(main)!;
            var projection=type.GetMethod("PublishManualFaceProjection",flags)!;
            var ignoreAll=(Button)main.FindName("ManualFaceIgnoreAllButton")!;
            var nav=(FrameworkElement)main.FindName("GalleryNavigationCommands")!;
            if(nav.Visibility!=Visibility.Collapsed||ignoreAll.Visibility!=Visibility.Visible||ignoreAll.IsEnabled)
                throw new Exception("Manual review must hide navigation and unscoped bulk action.");
            var confirmed=new MainWindow.ManualFaceReviewRow(new FacePersonOperations.Face(101,rows[0].Face.ImageId,125,FaceAssignmentState.Confirmed,.1,.1,.5,.5),"Confirmed");
            var u1=new MainWindow.ManualFaceReviewRow(new FacePersonOperations.Face(102,rows[0].Face.ImageId,201,FaceAssignmentState.Automatic,.1,.1,.5,.5),"?");
            var u2=new MainWindow.ManualFaceReviewRow(new FacePersonOperations.Face(103,rows[1].Face.ImageId,202,FaceAssignmentState.Automatic,.1,.1,.5,.5),"?");
            var c1=new MainWindow.ManualFaceReviewRow(new FacePersonOperations.Face(104,rows[1].Face.ImageId,203,FaceAssignmentState.Automatic,.1,.1,.5,.5),"?");
            var c2=new MainWindow.ManualFaceReviewRow(new FacePersonOperations.Face(105,rows[2].Face.ImageId,203,FaceAssignmentState.Automatic,.1,.1,.5,.5),"?");
            var fullRows=rows.Concat(new[]{confirmed,u1,u2,c1,c2}).ToArray();
            publish.Invoke(main,new object[]{fullRows,true});
            var boundsToggle=(CheckBox)main.FindName("ManualFaceBoundsToggle")!;
            var previousBounds=boundsToggle.IsChecked;
            try
            {
                boundsToggle.IsChecked=true;
                list.SelectedItems.Add(rows[0]);
                var shown=((IEnumerable<FacePersonFilter.Bounds>)visible.Invoke(surface,new object[]{rows[0].Face.ImageId})!).ToArray();
                if(shown.Length!=1||shown[0].FaceId!=rows[0].Face.Id)
                    throw new Exception("Unselected faces in a selected photo must not have visible outlines.");
                list.UnselectAll();
                shown=((IEnumerable<FacePersonFilter.Bounds>)visible.Invoke(surface,new object[]{rows[0].Face.ImageId})!).ToArray();
                if(shown.Length!=3)
                    throw new Exception("Clearing the crop selection must restore all face outlines.");
                boundsToggle.IsChecked=false;
                if(((IEnumerable<FacePersonFilter.Bounds>)visible.Invoke(surface,new object[]{rows[0].Face.ImageId})!).Count()!=3)
                    throw new Exception("The enlargement-only bounds toggle must not hide gallery outlines.");
            }
            finally{boundsToggle.IsChecked=previousBounds;}
            toggle.IsChecked=true;
            if(u1.DisplayGroupId is not null||u2.DisplayGroupId is not null||c1.DisplayGroupId!=203||c2.DisplayGroupId!=203)
                throw new Exception("Singleton unknown faces need one shared display group, distinct from real clusters.");
            if(u1.HasDisplayGroup||u2.HasDisplayGroup||!c1.HasDisplayGroup||!c2.HasDisplayGroup)
                throw new Exception("Only real groups may have a card; loose faces must remain separate.");
            if(!Equals(preferredMerge.Invoke(null,new object[]{rows[0],c1}),123L)||
               !Equals(preferredMerge.Invoke(null,new object[]{c1,rows[0]}),123L)||
                mergeGroups.Invoke(main,new object[]{123L,203L,203L}) is not false||
                mergeGroups.Invoke(main,new object[]{203L,123L,123L}) is not true||
                c1.DisplayGroupId!=123||c2.DisplayGroupId!=123||c1.DisplayGroupName!="Anna"||
                undoGroup.Invoke(main,null) is not true||c1.DisplayGroupId!=203)
                throw new Exception("A single named group must retain its name in either drag direction.");
            if(mergeGroups.Invoke(main,new object[]{123L,124L,999L}) is not false||
                rows[0].DisplayGroupId!=123||rows[1].DisplayGroupId!=124)
                throw new Exception("An invalid or cancelled merge must leave groups unchanged.");
            // Two unnamed groups: create the second by grouping two loose faces.
            if(moveGroup.Invoke(main,new object?[]{new[]{u1.Face.Id},u2,true}) is not true||
               u1.DisplayGroupId is not long synthetic||u2.DisplayGroupId!=synthetic||
               !Equals(preferredMerge.Invoke(null,new object[]{u1,c1}),203L)||
                mergeGroups.Invoke(main,new object[]{synthetic,203L,203L}) is not true||
                new[]{u1,u2,c1,c2}.Any(r=>r.DisplayGroupId!=203||r.DisplayGroupName!="?")||
                undoGroup.Invoke(main,null) is not true||undoGroup.Invoke(main,null) is not true||
                u1.HasDisplayGroup||u2.HasDisplayGroup)
                throw new Exception("Two unnamed groups must merge without acquiring a name.");
            photoSelection.Add(rows[0].Face.ImageId);
            projection.Invoke(main,new object[]{false});
            if(!list.Items.Cast<MainWindow.ManualFaceReviewRow>().ToHashSet().SetEquals(new[]{rows[0],confirmed,u1})||
                ignoreAll.Visibility!=Visibility.Visible||!ignoreAll.IsEnabled||
                !fileSelection.SetEquals(new[]{42L}))
                throw new Exception("Photo selection must project only its faces without selecting files.");
            // Header drag uses full identity membership and the same action
            // predicates as individual drops, even with a photo projection.
            var groupRows=(MainWindow.ManualFaceReviewRow[])type.GetMethod("ManualGroupRows",flags)!
                .Invoke(main,new object[]{123L})!;
            if(groupRows.Length!=2||!groupRows.Contains(rows[2]))
                throw new Exception("Whole-group drag lost non-visible members.");
            var draggedGroup=type.GetField("_manualDraggedGroup",flags)!;
            var draggedFaces=type.GetField("_manualDragFaces",flags)!;
            try
            {
                draggedGroup.SetValue(main,123L);
                draggedFaces.SetValue(main,groupRows.Select(r=>r.Face.Id).ToArray());
                type.GetMethod("UpdateManualFaceActionState",flags)!.Invoke(main,null);
                var canDrop=type.GetMethod("CanDropOnFaceAction",flags)!;
                foreach(var name in new[]{"ManualFaceConfirmButton","ManualFaceAssignButton","ManualFaceIgnoreButton","ManualFaceDeleteButton"})
                    if(canDrop.Invoke(main,new object[]{main.FindName(name)!,groupRows}) is not true)
                        throw new Exception("Whole-group drag cannot use the existing action "+name);
            }
            finally
            {
                draggedGroup.SetValue(main,null);draggedFaces.SetValue(main,null);
                type.GetMethod("UpdateManualFaceActionState",flags)!.Invoke(main,null);
            }
            var candidates=(MainWindow.ManualFaceReviewRow[])type.GetMethod("ManualIgnoreAllCandidates",flags)!.Invoke(main,null)!;
            if(!candidates.ToHashSet().SetEquals(new[]{rows[0],u1}))
                throw new Exception("Bulk ignore included confirmed or unrelated faces.");
            if(((MainWindow.ManualFaceReviewRow[])type.GetField("_manualFaceRows",flags)!.GetValue(main)!).Length!=fullRows.Length)
                throw new Exception("Photo filter modified authoritative review scope.");
            publish.Invoke(main,new object[]{fullRows,true});
            if(!photoSelection.Contains(rows[0].Face.ImageId)||list.Items.Count!=3)
                throw new Exception("Incremental refresh lost photo selection.");
            photoSelection.Clear();
            projection.Invoke(main,new object[]{false});
            if(list.Items.Count!=fullRows.Length||ignoreAll.Visibility!=Visibility.Visible||ignoreAll.IsEnabled)
                throw new Exception("Clearing the photo selection must restore all faces.");
            var filterField=type.GetField("_manualReviewFaceFilter",flags)!;
            var previousFilter=filterField.GetValue(main);
            try
            {
                filterField.SetValue(main,"FacesIgnored");
                var ignored=new MainWindow.ManualFaceReviewRow(new FacePersonOperations.Face(106,rows[0].Face.ImageId,null,FaceAssignmentState.Ignored,.1,.1,.5,.5),"?",true);
                publish.Invoke(main,new object[]{new[]{ignored},true});
                list.SelectedItems.Add(ignored);
                if(!assign.IsEnabled||assign.Visibility!=Visibility.Visible||ignoreAll.Visibility!=Visibility.Collapsed)
                    throw new Exception("Ignored faces must remain assignable individually.");
            }
            finally{filterField.SetValue(main,previousFilter);}
            // A transient held photo must fence even an already requested
            // background review refresh, without advancing the selection.
            publish.Invoke(main,new object[]{rows,true});
            list.SelectedItem=rows[0];
            var hold=type.GetMethod("SetManualFaceHoldActive",flags)!;
            var deferred=type.GetField("_manualFaceHoldRefreshDeferred",flags)!;
            hold.Invoke(main,new object[]{true});
            try
            {
                var refresh=(Task<bool>)type.GetMethod("RefreshManualFaceReviewCoreAsync",flags)!.Invoke(main,null)!;
                if(!refresh.IsCompletedSuccessfully||refresh.Result||
                    !(bool)deferred.GetValue(main)!||list.SelectedItems.Count!=1||
                    !list.SelectedItems.Contains(rows[0]))
                    throw new Exception("Held photo did not fence the background selection refresh.");
            }
            finally
            {
                // These synthetic row IDs are not catalog rows; no real
                // publication should be started after this fixture.
                deferred.SetValue(main,false);
                hold.Invoke(main,new object[]{false});
            }
            // A committed decision removes only its item; selection advances
            // while the same collection and the remaining group stay alive.
            photoSelection.Clear();
            toggle.IsChecked=true;
            publish.Invoke(main,new object[]{rows,true});Pump(main);
            var sourceCollection=list.ItemsSource;
            int resets=0;
            var changes=(System.Collections.Specialized.INotifyCollectionChanged)sourceCollection;
            System.Collections.Specialized.NotifyCollectionChangedEventHandler changed=(_,e)=>
            {if(e.Action==System.Collections.Specialized.NotifyCollectionChangedAction.Reset)resets++;};
            changes.CollectionChanged+=changed;
            try
            {
                list.SelectedItem=rows[0];
                type.GetField("_manualNextFace",flags)!.SetValue(main,rows[2].Face.Id);
                type.GetField("_manualAdvanceSelection",flags)!.SetValue(main,true);
                list.IsEnabled=false;
                try{publish.Invoke(main,new object[]{new[]{rows[1],rows[2]},false});}
                finally{list.IsEnabled=true;}
                if(!ReferenceEquals(sourceCollection,list.ItemsSource)||resets!=0||
                    list.Items.Count!=2||!ReferenceEquals(list.Items[0],rows[2])||
                    list.SelectedItems.Count!=1||!list.SelectedItems.Contains(rows[2]))
                    throw new Exception("Decision reset the list, reordered the group, or lost the next selection.");
            }
            finally{changes.CollectionChanged-=changed;}
            // Simulate an empty intermediate review after a user decision.
            // Neither temporary emptiness nor a failed/cancelled request can
            // authorize closing; a final catalog read is independently required.
            var completedField=type.GetField("_manualReviewAnalysisCompletion",flags)!;
            var minimumField=type.GetField("_manualReviewMinimumCompletedUtc",flags)!;
            var done=(HashSet<long>)type.GetField("_manualReviewDone",flags)!.GetValue(main)!;
            var oldDone=done.ToArray();
            var oldCompleted=completedField.GetValue(main);
            var oldMinimum=minimumField.GetValue(main);
            try
            {
                publish.Invoke(main,new object[]{Array.Empty<MainWindow.ManualFaceReviewRow>(),true});
                done.Add(rows[0].Face.Id);
                minimumField.SetValue(main,DateTime.UtcNow.ToString("O"));
                var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                completedField.SetValue(main,completion.Task);
                var canClose=type.GetMethod("CanAutoCloseManualFaceReview",flags)!;
                bool CanClose(bool fresh)=>(bool)canClose.Invoke(main,new[]{scope.GetValue(main),(object)fresh})!;
                if(CanClose(false))throw new Exception("Empty review closed without a final catalog read.");
                // A successfully completed task alone is not the final-read
                // proof. The actual journal is exercised in the live flow.
                completion.SetResult();
                if(CanClose(false)||!CanClose(true))
                    throw new Exception("Closing must require a successful final read of the completed request.");
                done.Clear();
                if(!CanClose(true))throw new Exception("A completed zero-face review must close without requiring a previous decision.");
                completedField.SetValue(main,Task.FromCanceled(new CancellationToken(true)));
                if(CanClose(false))throw new Exception("Cancelled analysis without final read must not auto-close.");
            }
            finally
            {
                completedField.SetValue(main,oldCompleted);
                minimumField.SetValue(main,oldMinimum);
                done.Clear();done.UnionWith(oldDone);
            }
        }
        finally
        {
            scope.SetValue(main,old);
            publish.Invoke(main,new object[]{Array.Empty<MainWindow.ManualFaceReviewRow>(),true});
            type.GetMethod("LeaveManualFaceLayout",flags)!.Invoke(main,null);
            if(((FrameworkElement)main.FindName("GalleryNavigationCommands")!).Visibility!=Visibility.Visible)
                throw new Exception("Normal gallery navigation was not restored.");
            grouping.SetValue(appearance,previousGrouping);
            toggle.IsChecked=previousToggle;
            type.GetMethod("SaveAppearance",flags)!.Invoke(main,null);
            fileSelection.Clear();fileSelection.UnionWith(originalFiles);
            type.GetMethod("ApplyGallerySelection",flags)!.Invoke(main,null);
            Directory.Delete(folder,true);
        }
        Console.WriteLine("PASS: Unified face workspace, shared cross-group selection and sidebar layout.");
    }
    private static void AssertFacePalette(Window main,ListBox list)
    {
        IEnumerable<T> Descendants<T>(DependencyObject root) where T:DependencyObject
        {
            for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            {
                var child=VisualTreeHelper.GetChild(root,i);
                if(child is T found)yield return found;
                foreach(var nested in Descendants<T>(child))yield return nested;
            }
        }
        var faceList=(FaceReviewListBox)list;
        var previousShadow=faceList.ShadowStrength;
        try
        {
            foreach(var strength in new[]{"Aus","Dezent","Normal","Stark"})
            {
                faceList.ShadowStrength=strength;Pump(main);
                var wrap=Descendants<FaceReviewWrapPanel>(list).Single();
                var images=Descendants<FaceReviewShadowImage>(list).ToArray();
                if(wrap.ShadowStrength!=strength||images.Length==0||
                   images.Any(i=>i.ShadowStrength!=strength||i.Effect is not null||
                       i.DataContext is MainWindow.ManualFaceReviewRow row&&i.HasGroup!=row.HasDisplayGroup)||
                   wrap.Effect is not null)
                    throw new Exception("Face image and group shadows must follow shared settings without ancestor effects.");
            }
        }
        finally{faceList.ShadowStrength=previousShadow;Pump(main);}
        var resources=Application.Current.Resources;
        var keys=new[]{"PcasaPanelBrush","PcasaFaceGroupTextBrush","PcasaFaceGroupBrush","PcasaToolbarFrameBrush"};
        var old=keys.Select(k=>resources[k]).ToArray();
        try
        {
            foreach(bool light in new[]{false,true})
            {
                var colors=light?new[]{Colors.WhiteSmoke,Colors.WhiteSmoke,Color.FromRgb(73,75,78),Colors.Gray}
                    :new[]{Color.FromRgb(37,38,40),Color.FromRgb(32,33,34),Color.FromRgb(201,204,207),Colors.LightGray};
                for(int i=0;i<keys.Length;i++)resources[keys[i]]=new SolidColorBrush(colors[i]);
                Pump(main);
                var wrap=Descendants<FaceReviewWrapPanel>(list).Single();
                var scroll=Descendants<ScrollViewer>(list).First();
                bool Same(Brush brush,int i)=>brush is SolidColorBrush solid&&solid.Color==colors[i];
                var cardFill=(SolidColorBrush)wrap.GroupHeaderBrush;
                var textFill=(SolidColorBrush)wrap.GroupTextBrush;
                if(light?(cardFill.Color.R>=colors[0].R||textFill.Color.R<=cardFill.Color.R):
                    (cardFill.Color.R<=colors[0].R||textFill.Color.R>=cardFill.Color.R))
                    throw new Exception("Face card and caption must contrast with the surrounding theme.");
                if(!Same(list.Background,0)||!Same(scroll.Background,0)||!Same(wrap.Background,0)||
                    !Same(wrap.GroupTextBrush,1)||!Same(wrap.GroupHeaderBrush,2)||!Same(wrap.GroupDividerBrush,3))
                    throw new Exception("Face viewport and group drawing must follow live PCasa palette replacements.");
            }
        }
        finally
        {
            for(int i=0;i<keys.Length;i++)resources[keys[i]]=old[i];
            Pump(main);
        }
    }

    private static void Pump(Window window)
    {
        window.UpdateLayout();
        var frame=new DispatcherFrame();
        window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,new Action(()=>frame.Continue=false));
        Dispatcher.PushFrame(frame);window.UpdateLayout();
    }
}
