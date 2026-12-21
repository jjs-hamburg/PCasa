using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using PCasa.App;
using PCasa.App.Services;

internal static class FolderPathDisplayFlow
{
    internal static void Run(MainWindow main)
    {
        var culture=CultureInfo.GetCultureInfo("de-DE");
        const string path=@"S:\Orte\Malediven (2014)";
        if(FolderPathDisplay.Format("Malediven (2014) (1.234)",path,true,culture)!=path+" (1.234)"||
            FolderPathDisplay.Format("Malediven (2014)",path,true,culture)!=path||
            FolderPathDisplay.Format("Malediven (2014) (1.234)",path,false,culture)!="Malediven (2014) (1.234)")
            throw new Exception("Path presentation lost a count or mistook a literal folder name for a count.");
        var tree=(TreeView)main.FindName("FoldersTree")!;
        var flat=(TreeView)main.FindName("FlatFoldersTree")!;
        var button=(Button)main.FindName("FolderTreeToggleButton")!;
        var change=typeof(MainWindow).GetMethod("FolderTreeToggle_Click",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var old=FolderPathDisplay.GetShowFullPaths(tree);
        var selected=tree.SelectedItem;
        var flatSelected=flat.SelectedItem;
        IEnumerable<TreeViewItem> Nodes(ItemsControl root)
        {
            foreach(var item in root.Items.OfType<TreeViewItem>())
            {
                yield return item;
                foreach(var child in Nodes(item))yield return child;
            }
        }
        var nodes=Nodes(tree).Concat(Nodes(flat)).ToArray();
        var expanded=nodes.Select(n=>n.IsExpanded).ToArray();
        var headers=nodes.Select(n=>n.Header).ToArray();
        try
        {
            change.Invoke(main,new object[]{button,new RoutedEventArgs()});
            if(FolderPathDisplay.GetShowFullPaths(tree)==old||
               FolderPathDisplay.GetShowFullPaths(flat)==old)
                throw new Exception("Both views must switch the path-label flag immediately.");
            if(!nodes.SequenceEqual(Nodes(tree).Concat(Nodes(flat)))||
                !expanded.SequenceEqual(nodes.Select(n=>n.IsExpanded))||
                !headers.SequenceEqual(nodes.Select(n=>n.Header))||
                !ReferenceEquals(tree.SelectedItem,selected)||!ReferenceEquals(flat.SelectedItem,flatSelected))
                throw new Exception("Path display must never rebuild, expand or select a folder.");
        }
        finally
        {
            if(FolderPathDisplay.GetShowFullPaths(tree)!=old)
                change.Invoke(main,new object[]{button,new RoutedEventArgs()});
        }
        VerifyInlineRenameKeyboard(main);
        Console.WriteLine("PASS: Full path labels are a pure presentation flag; expansion and selection unchanged.");
    }

    private static void VerifyInlineRenameKeyboard(MainWindow main)
    {
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=typeof(MainWindow);
        var slow=type.GetMethod("IsSlowFolderRenameClick",BindingFlags.Static|BindingFlags.NonPublic)!;
        bool Slow(double elapsed,int count)=>(bool)slow.Invoke(null,new object[]{elapsed,500u,count})!;
        if(Slow(400,1)||Slow(800,2)||!Slow(800,1)||!Slow(2900,1)||Slow(4000,1))
            throw new Exception("Slow rename must tolerate a deliberate pause but reject regular double-clicks.");
        // No filesystem mutation needed: Enter on an unchanged name must
        // close the edit even when another control owns keyboard focus.
        var field=type.GetField("_inlineFolderRename",flags)!;
        var prior=field.GetValue(main);
        var sessionType=type.GetNestedType("InlineFolderRename",BindingFlags.NonPublic)!;
        var grid=new Grid();
        var label=new TextBlock{Visibility=Visibility.Hidden};
        var editor=new TextBox{Text="Rename test"};
        grid.Children.Add(label);grid.Children.Add(editor);
        var session=Activator.CreateInstance(sessionType,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,
            null,new object[]{new TreeViewItem(),label,editor,grid,@"C:\Rename test"},null)!;
        try
        {
            field.SetValue(main,session);
            var key=new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(main)!,0,System.Windows.Input.Key.Enter)
                {RoutedEvent=System.Windows.Input.Keyboard.PreviewKeyDownEvent};
            type.GetMethod("PhotoViewerWindow_PreviewKeyDown",flags)!.Invoke(main,new object[]{main,key});
            if(!key.Handled||field.GetValue(main) is not null||grid.Children.Contains(editor)||label.Visibility!=Visibility.Visible)
                throw new Exception("Return must finish the inline rename independently of the editor focus.");
        }
        finally{field.SetValue(main,prior);}
    }
}
