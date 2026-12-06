using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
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
        try
        {
            scope.SetValue(main,new HashSet<long>(rows.Select(r=>r.Face.ImageId)));
            type.GetMethod("EnterManualFaceLayout",flags)!.Invoke(main,null);
            toggle.IsChecked=false;
            publish.Invoke(main,new object[]{rows,true});
            Pump(main);
            if(list.SelectionMode!=SelectionMode.Extended||actions.Children.OfType<Button>().Count()!=5)
                throw new Exception("One extended selection and one shared action bar required.");
            if(main.FindName("FolderSidebarPanel") is FrameworkElement folder&&folder.IsVisible)
                throw new Exception("Face workspace must hide folder sidebar.");
            list.SelectedItems.Add(rows[0]);list.SelectedItems.Add(rows[1]);
            toggle.IsChecked=true;Pump(main);
            if(!list.Items.Cast<object>().SequenceEqual(new object[]{rows[0],rows[2],rows[1]})||
                list.SelectedItems.Count!=2||!list.SelectedItems.Contains(rows[0])||!list.SelectedItems.Contains(rows[1]))
                throw new Exception("Grouping must preserve the cross-group selection.");
            var selected=(MainWindow.ManualFaceReviewRow[])type.GetMethod("DecisionRows",flags)!.Invoke(main,new object[]{assign})!;
            if(selected.Length!=2||!selected.Contains(rows[0])||!selected.Contains(rows[1])||!assign.IsEnabled)
                throw new Exception("Shared action does not target selected faces.");
            list.SelectAll();
            if(list.SelectedItems.Count!=3)throw new Exception("Select all must include all faces.");
            list.UnselectAll();
            if(assign.IsEnabled)throw new Exception("No selection must disable actions.");
        }
        finally
        {
            scope.SetValue(main,old);
            publish.Invoke(main,new object[]{Array.Empty<MainWindow.ManualFaceReviewRow>(),true});
            type.GetMethod("LeaveManualFaceLayout",flags)!.Invoke(main,null);
            toggle.IsChecked=previousToggle;
        }
        Console.WriteLine("PASS: Unified face workspace, shared cross-group selection and sidebar layout.");
    }
    private static void Pump(Window window)
    {
        window.UpdateLayout();
        var frame=new DispatcherFrame();
        window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,new Action(()=>frame.Continue=false));
        Dispatcher.PushFrame(frame);window.UpdateLayout();
    }
}
