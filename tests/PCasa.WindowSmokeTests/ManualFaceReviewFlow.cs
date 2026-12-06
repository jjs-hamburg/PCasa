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
        var fileSelection=(HashSet<long>)type.GetField("_selectedImageIds",flags)!.GetValue(main)!;
        var originalFiles=fileSelection.ToArray();
        var blocked=type.GetProperty("FaceFileOperationsBlocked",flags)!;
        var surface=(BrowseGallerySurface)main.FindName("BrowseSurface")!;
        var scheduler=(PCasaScheduler)type.GetField("_scheduler",flags)!.GetValue(main)!;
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
            toggle.IsChecked=false;
            publish.Invoke(main,new object[]{rows,true});
            Pump(main);
            if(list.SelectionMode!=SelectionMode.Extended||actions.Children.OfType<Button>().Count()!=5)
                throw new Exception("One extended selection and one shared action bar required.");
            if(main.FindName("FolderSidebarPanel") is FrameworkElement sidebar&&sidebar.IsVisible)
                throw new Exception("Face workspace must hide folder sidebar.");
            fileSelection.Clear();fileSelection.Add(42);
            list.SelectedItems.Add(rows[0]);list.SelectedItems.Add(rows[1]);
            if(!fileSelection.SetEquals(new[]{42L}))
                throw new Exception("Selecting faces populated the global file selection.");
            if(blocked.GetValue(main) is not true||surface.FileDragAllowed?.Invoke()!=false)
                throw new Exception("Manual face workspace did not block native file gestures.");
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
            foreach(var method in new[]{"CopyGalleryFilesToClipboardAsync","PasteGalleryFilesAsync","DeleteSelectedImagesAsync","RenameImageAsync"})
            {
                object?[] parameters=method switch
                {
                    "CopyGalleryFilesToClipboardAsync"=>new object?[]{false},
                    "DeleteSelectedImagesAsync"=>new object?[]{new[]{42L}},
                    "RenameImageAsync"=>new object?[]{42L},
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
            var slots=(int[])typeof(FaceReviewWrapPanel)
                .GetMethod("BuildGroupedSlots",BindingFlags.Static|BindingFlags.NonPublic)!
                .Invoke(null,new object[]{new long?[]{123,123,null,124,124,null},4})!;
            if(!slots.SequenceEqual(new[]{0,1,4,8,9,12})||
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
            toggle.IsChecked=false;Pump(main);
            if(list.Items.Cast<MainWindow.ManualFaceReviewRow>().Any(row=>row.Grouped)||
                list.SelectedItems.Count!=3)
                throw new Exception("Ungrouping must restore the flat layout and preserve selection.");
            list.UnselectAll();
            if(assign.IsEnabled)throw new Exception("No selection must disable actions.");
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
                if(CanClose(true))throw new Exception("Empty review closed during an active analysis.");
                completion.SetResult();
                if(CanClose(false)||!CanClose(true))
                    throw new Exception("Closing must require a successful final read of the completed request.");
                completedField.SetValue(main,Task.FromCanceled(new CancellationToken(true)));
                if(CanClose(true))throw new Exception("Cancelled analysis must not auto-close.");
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
            toggle.IsChecked=previousToggle;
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
        var resources=Application.Current.Resources;
        var keys=new[]{"PcasaPanelBrush","PcasaTextBrush","PcasaPanelAltBrush","PcasaToolbarFrameBrush"};
        var old=keys.Select(k=>resources[k]).ToArray();
        try
        {
            foreach(bool light in new[]{false,true})
            {
                var colors=light?new[]{Colors.WhiteSmoke,Colors.Black,Colors.Gainsboro,Colors.Gray}
                    :new[]{Color.FromRgb(37,38,40),Colors.WhiteSmoke,Color.FromRgb(43,44,47),Colors.LightGray};
                for(int i=0;i<keys.Length;i++)resources[keys[i]]=new SolidColorBrush(colors[i]);
                Pump(main);
                var wrap=Descendants<FaceReviewWrapPanel>(list).Single();
                var scroll=Descendants<ScrollViewer>(list).First();
                bool Same(Brush brush,int i)=>brush is SolidColorBrush solid&&solid.Color==colors[i];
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
