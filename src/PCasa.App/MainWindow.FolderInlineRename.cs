using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed record FolderRenamePress(TreeView Tree, TreeViewItem Item, TextBlock Label,
        Point Position, long Timestamp, bool Rename);
    private sealed record FolderRenameClick(TreeViewItem Item, long Timestamp);
    private FolderRenamePress? _folderRenamePress;
    private FolderRenameClick? _folderRenameClick;

    private sealed class InlineFolderRename(TreeViewItem item, TextBlock label, TextBox editor,
        Grid grid, string source)
    {
        public TreeViewItem Item { get; } = item;
        public TextBlock Label { get; } = label;
        public TextBox Editor { get; } = editor;
        public Grid Grid { get; } = grid;
        public string Source { get; } = source;
        public bool Committing { get; set; }
    }
    private InlineFolderRename? _inlineFolderRename;

    // Windows owns the normal double-click interval. Only two separate
    // clicks on the actual same name can enter edit mode, never a fast
    // double-click, an expander click, drag, icon or status badge.
    internal static bool IsSlowFolderRenameClick(double elapsedMs, uint doubleClickMs, int clickCount)
        => clickCount == 1 && elapsedMs > doubleClickMs &&
           elapsedMs <= doubleClickMs + 1500d;

    private void ResetFolderRenameGesture()
    {
        _folderRenamePress = null;
        _folderRenameClick = null;
    }

    private static T? FindInlineRenameAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T result) return result;
            element = element is FrameworkContentElement content ? content.Parent
                : element is Visual or System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        return null;
    }

    private static TextBlock? FindFolderRenameLabel(DependencyObject node)
    {
        if (node is TextBlock { Name: "FolderNameText" } label) return label;
        for (int i=0; i<VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child=VisualTreeHelper.GetChild(node,i);
            if (child is TreeViewItem) continue;
            if (FindFolderRenameLabel(child) is { } found) return found;
        }
        return null;
    }

    private bool TrackFolderRenamePress(object sender, TreeViewItem? item,
        DependencyObject source, MouseButtonEventArgs e)
    {
        if (sender is not TreeView tree || item?.Tag is not FolderTreeTag tag ||
            FindInlineRenameAncestor<TextBlock>(source) is not { Name: "FolderNameText" } label ||
            !FolderTransferSourceAllowed(tag.FullPath) || FaceFileOperationsBlocked ||
            Keyboard.Modifiers != ModifierKeys.None || e.ClickCount != 1)
        { ResetFolderRenameGesture(); return false; }
        var now=Stopwatch.GetTimestamp();
        bool rename=item.IsSelected && _folderRenameClick is { } previous &&
            ReferenceEquals(previous.Item,item) &&
            IsSlowFolderRenameClick(Stopwatch.GetElapsedTime(previous.Timestamp,now).TotalMilliseconds,
                GetDoubleClickTime(),e.ClickCount);
        _folderRenamePress=new(tree,item,label,e.GetPosition(tree),now,rename);
        return rename;
    }

    private void FinishFolderRenamePress(object sender, MouseButtonEventArgs e)
    {
        if (_folderRenamePress is not { } press) return;
        _folderRenamePress=null;
        if (!ReferenceEquals(sender,press.Tree) || _folderDragActive || !press.Item.IsSelected ||
            !press.Label.IsLoaded || !ReferenceEquals(FindInlineRenameAncestor<TextBlock>(
                e.OriginalSource as DependencyObject),press.Label))
        { ResetFolderRenameGesture(); return; }
        var point=e.GetPosition(press.Tree);
        if (Math.Abs(point.X-press.Position.X)>=SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(point.Y-press.Position.Y)>=SystemParameters.MinimumVerticalDragDistance)
        { ResetFolderRenameGesture(); return; }
        if (press.Rename)
        {
            ResetFolderRenameGesture();
            BeginFolderInlineRename(press.Item,press.Label);
            e.Handled=true;
        }
        else _folderRenameClick=new(press.Item,press.Timestamp);
    }

    private void BeginFolderInlineRename(TreeViewItem item, TextBlock label)
    {
        if (item.Tag is not FolderTreeTag tag || !FolderTransferSourceAllowed(tag.FullPath) ||
            FaceFileOperationsBlocked || label.Parent is not Grid grid) return;
        if (_inlineFolderRename is { Committing:true }) return;
        EndFolderInlineRename(focusItem:false);
        var source=Path.TrimEndingDirectorySeparator(tag.FullPath);
        var name=Path.GetFileName(source);
        if (string.IsNullOrEmpty(name)) return;
        var editor=new TextBox
        {
            Text=name, FontFamily=label.FontFamily, FontSize=label.FontSize,
            FontWeight=label.FontWeight, Padding=new Thickness(0),
            Margin=new Thickness(0), BorderThickness=new Thickness(1),
            MinHeight=0, Height=20, VerticalContentAlignment=VerticalAlignment.Center,
            HorizontalAlignment=HorizontalAlignment.Stretch, VerticalAlignment=VerticalAlignment.Center,
            AcceptsReturn=false, AcceptsTab=false, TextWrapping=TextWrapping.NoWrap
        };
        var menu=new ContextMenu();
        foreach(var (title,command) in new[]
        {
            ("Ausschneiden",ApplicationCommands.Cut),("Kopieren",ApplicationCommands.Copy),
            ("Einfügen",ApplicationCommands.Paste),("Alles auswählen",ApplicationCommands.SelectAll)
        })
            menu.Items.Add(new MenuItem { Header=UiLanguage.T(title), Command=command, CommandTarget=editor });
        editor.ContextMenu=menu;
        Grid.SetColumn(editor,Grid.GetColumn(label));
        label.Visibility=Visibility.Hidden;
        grid.Children.Add(editor);
        var session=new InlineFolderRename(item,label,editor,grid,source);
        _inlineFolderRename=session;
        editor.PreviewKeyDown+=FolderInlineRename_KeyDown;
        editor.Unloaded+=(_,_) =>
        {
            if (ReferenceEquals(_inlineFolderRename,session))
                EndFolderInlineRename(focusItem:false);
        };
        editor.TextChanged+=(_,_) =>
        {
            if (!session.Committing) editor.ClearValue(Control.BorderBrushProperty);
        };
        editor.Focus();
        editor.SelectAll();
        _=Dispatcher.BeginInvoke(new Action(() =>
        {
            if (ReferenceEquals(_inlineFolderRename,session) && editor.IsLoaded)
            { editor.Focus(); editor.SelectAll(); }
        }),DispatcherPriority.Input);
    }

    private void EndFolderInlineRename(bool focusItem)
    {
        ResetFolderRenameGesture();
        if (_inlineFolderRename is not { } session) return;
        _inlineFolderRename=null;
        session.Label.Visibility=Visibility.Visible;
        session.Grid.Children.Remove(session.Editor);
        if (focusItem && session.Item.IsLoaded) session.Item.Focus();
    }

    // Windows reserved device names also remain reserved before an extension.
    internal static bool ValidInlineFolderName(string name)
    {
        if (!ValidRenamePart(name) || name.Length>255) return false;
        var stem=name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return false;
        return !(stem.Length==4 && (stem.StartsWith("COM",StringComparison.Ordinal) ||
            stem.StartsWith("LPT",StringComparison.Ordinal)) && "123456789¹²³".Contains(stem[3]));
    }

    private void FolderInlineRename_KeyDown(object sender, KeyEventArgs e)
    {
        if (_inlineFolderRename is not { } session || !ReferenceEquals(sender,session.Editor)) return;
        if (e.Key==Key.Escape)
        {
            e.Handled=true;
            if (!session.Committing) EndFolderInlineRename(focusItem:true);
        }
        else if (e.Key==Key.Enter)
        {
            e.Handled=true;
            if (!session.Committing) _=CommitFolderInlineRenameAsync();
        }
    }

    private void FolderInlineRenameError(InlineFolderRename session, string message)
    {
        StatusText.Text=message;
        if (!ReferenceEquals(_inlineFolderRename,session)) return;
        session.Editor.SetCurrentValue(Control.BorderBrushProperty,Brushes.IndianRed);
        session.Editor.IsReadOnly=false;
        session.Editor.Focus();
        session.Editor.SelectAll();
    }

    private async Task CommitFolderInlineRenameAsync()
    {
        if (_inlineFolderRename is not { } session || session.Committing) return;
        var name=session.Editor.Text;
        if (!ValidInlineFolderName(name))
        { FolderInlineRenameError(session,UiLanguage.T("Ungültiger Ordnername.")); return; }
        if (string.Equals(name,Path.GetFileName(session.Source),StringComparison.Ordinal))
        { EndFolderInlineRename(focusItem:true); return; }
        var parent=Path.GetDirectoryName(session.Source);
        if (parent is null) return;
        var target=Path.Combine(parent,name);
        // Keep the existing no-overwrite and no ambiguous case-only rename
        // policy. Actual worker revalidates the endpoints before moving.
        if (string.Equals(session.Source,target,StringComparison.OrdinalIgnoreCase))
        { FolderInlineRenameError(session,UiLanguage.T("Der Zielname ist bereits vorhanden: ")+target); return; }
        session.Committing=true;
        session.Editor.IsReadOnly=true;
        try
        {
            var check=await Task.Run(() => (Source:Directory.Exists(session.Source),
                Target:SourceFilePresence.Probe(target)));
            if (!ReferenceEquals(_inlineFolderRename,session)) return;
            if (!check.Source || check.Target==FilePresence.Unknown)
            { FolderInlineRenameError(session,UiLanguage.T("Ordner ist nicht verfügbar.")); return; }
            if (check.Target==FilePresence.Present)
            { FolderInlineRenameError(session,UiLanguage.T("Der Zielname ist bereits vorhanden: ")+target); return; }
            if (FaceFileOperationsBlocked) return;
            bool ok=await MoveCatalogFolderCoreWithErrorAsync(session.Source,target,transfer:false,
                monitorTarget:FolderCopyMonitoringRequested(session.Source),
                reportError:ex=>FolderInlineRenameError(session,ex.Message));
            if (ok && ReferenceEquals(_inlineFolderRename,session))
                EndFolderInlineRename(focusItem:true);
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Rename.InlineFolder",ex);
            FolderInlineRenameError(session,ex.Message);
        }
        finally
        {
            session.Committing=false;
            if (ReferenceEquals(_inlineFolderRename,session)) session.Editor.IsReadOnly=false;
        }
    }
}
