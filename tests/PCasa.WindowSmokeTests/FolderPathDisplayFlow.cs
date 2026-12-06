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
        Console.WriteLine("PASS: Full path labels are a pure presentation flag; expansion and selection unchanged.");
    }
}
