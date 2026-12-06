using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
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
        var old=scope.GetValue(main);
        var rows=new[]{
            new MainWindow.ManualFaceReviewRow(new FacePersonOperations.Face(long.MaxValue-1,long.MaxValue-1,123,FaceAssignmentState.Automatic,.1,.1,.5,.5),"Anna"),
            new MainWindow.ManualFaceReviewRow(new FacePersonOperations.Face(long.MaxValue-2,long.MaxValue-2,123,FaceAssignmentState.Automatic,.1,.1,.5,.5),"Anna"),
            new MainWindow.ManualFaceReviewRow(new FacePersonOperations.Face(long.MaxValue-3,long.MaxValue-3,124,FaceAssignmentState.Automatic,.1,.1,.5,.5),"Bob")};
        var previousVisibility=panel.Visibility;
        var previousToggle=toggle.IsChecked;
        try
        {
            scope.SetValue(main,new HashSet<long>(rows.Select(r=>r.Face.ImageId)));
            panel.Visibility=Visibility.Visible;
            toggle.IsChecked=true;
            publish.Invoke(main,new object[]{rows,true});
            Pump(main);
            // Verify both mode transitions on the same live rows, BEFORE
            // the modal picker can trigger an asynchronous catalog refresh.
            toggle.IsChecked=false;Pump(main);
            if(rows.Any(r=>r.Grouped)||!Descendants<Button>(list).Any(b=>b.IsVisible&&ReferenceEquals(b.Tag,rows[0])&&Equals(b.Content,PCasa.App.Services.UiLanguage.T("Zuordnen"))))
                throw new Exception("Ungrouped view must show individual actions after switching modes.");
            if(Descendants<Button>(list).Any(b=>b.IsVisible&&b.Tag is MainWindow.ManualFaceReviewGroup))
                throw new Exception("Ungrouped view still displays group actions.");
            toggle.IsChecked=true;Pump(main);
            var group=rows[0].GroupKey!;
            if(!ReferenceEquals(group,rows[1].GroupKey)||ReferenceEquals(group,rows[2].GroupKey)||group.SelectedRows.Length!=2)
                throw new Exception("Grouped manual faces must start selected within their own identity.");
            var actions=Descendants<Button>(list).Where(b=>b.IsVisible&&ReferenceEquals(b.Tag,group)).ToArray();
            if(actions.Length!=3||actions.Any(b=>!b.IsEnabled))
                throw new Exception("Manual review must render exactly three enabled actions for each selected named group.");
            if(Descendants<Button>(list).Any(b=>b.IsVisible&&b.Tag is MainWindow.ManualFaceReviewRow))
                throw new Exception("Grouped review still displays duplicate individual actions.");
            var face=Descendants<ToggleButton>(list).First(b=>ReferenceEquals(b.Tag,rows[0]));
            face.IsChecked=false;Pump(main);
            if(group.SelectedRows.Length!=1||rows[0].IsSelected||!rows[1].IsSelected)
                throw new Exception("Face toggle failed to deselect only its own face.");
            var decision=type.GetMethod("DecisionRows",flags)!;
            var assign=actions.Single(b=>Equals(b.Content,PCasa.App.Services.UiLanguage.T("Zuordnen")));
            var selected=(MainWindow.ManualFaceReviewRow[])decision.Invoke(main,new object[]{assign})!;
            if(selected.Length!=1||!ReferenceEquals(selected[0],rows[1]))
                throw new Exception("Group button does not target exactly its selected faces.");
            // Execute the actual routed Click; a timer closes the actual
            // modal picker so the smoke runner can assert that it opened.
            bool opened=false;
            var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(20)};
            timer.Tick+=(_,_)=>{
                var dialog=Application.Current.Windows.OfType<Window>().FirstOrDefault(w=>w.IsVisible&&w.GetType().Name=="FaceGroupNameWindow");
                if(dialog is not null){opened=true;timer.Stop();dialog.Close();}
            };
            timer.Start();
            try{assign.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));}finally{timer.Stop();}
            if(!opened)throw new Exception("Actual grouped assign button failed to open the name picker.");
            // The picker cancellation reads the real catalog. Our artificial
            // rows deliberately do not exist there, so they must not be used
            // to assert presentation state after that asynchronous read.
        }
        finally
        {
            scope.SetValue(main,old);
            (type.GetField("_manualReviewLoad",flags)!.GetValue(main) as CancellationTokenSource)?.Cancel();
            publish.Invoke(main,new object[]{Array.Empty<MainWindow.ManualFaceReviewRow>(),true});
            panel.Visibility=previousVisibility;toggle.IsChecked=previousToggle;
        }
        Console.WriteLine("PASS: Real manual face groups, explicit selection and actual assignment dialog click.");
    }

    private static void Pump(Window window)
    {
        window.UpdateLayout();
        var frame=new DispatcherFrame();
        window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,new Action(()=>frame.Continue=false));
        Dispatcher.PushFrame(frame);
        window.UpdateLayout();
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T:DependencyObject
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
        {
            var child=VisualTreeHelper.GetChild(root,i);
            if(child is T t)yield return t;
            foreach(var item in Descendants<T>(child))yield return item;
        }
    }
}