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
    private sealed record FolderRenamePress(TreeView Tree,string Path,Point Position,long Timestamp,bool Rename);
    private sealed record FolderRenameClick(TreeView Tree,string Path,long Timestamp);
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
        public bool Validating { get; set; }
    }
    private InlineFolderRename? _inlineFolderRename;

    // Windows owns the normal double-click interval. Only two separate
    // clicks on the actual same name can enter edit mode, never a fast
    // double-click, an expander click, drag, icon or status badge.
    internal static bool IsSlowFolderRenameClick(double elapsedMs, uint doubleClickMs, int clickCount)
        => clickCount == 1 && elapsedMs > doubleClickMs &&
           elapsedMs <= doubleClickMs + 3000d;

    internal static bool IsSlowRenameClick(double elapsedMs,int clickCount)
        => IsSlowFolderRenameClick(elapsedMs,GetDoubleClickTime(),clickCount);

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

    // Use the rendered name rectangle rather than the event origin, which
    // can be the row or its Grid when WPF has captured the mouse.
    private static TextBlock? FolderRenameLabelAt(TreeView tree,TreeViewItem item,Point point)
    {
        if(FindFolderRenameLabel(item) is not {IsLoaded:true} label)return null;
        try
        {
            var bounds=label.TransformToAncestor(tree).TransformBounds(new Rect(label.RenderSize));
            return bounds.Contains(point)?label:null;
        }
        catch(InvalidOperationException){return null;}
    }

    private bool TrackFolderRenamePress(object sender, TreeViewItem? item, MouseButtonEventArgs e)
    {
        if (sender is not TreeView tree || item is null || FolderRenameIdentity(item) is not string identity ||
            FolderRenameLabelAt(tree,item,e.GetPosition(tree)) is null ||
            (item.Tag is FolderTreeTag tag&&!FolderTransferSourceAllowed(tag.FullPath)) || FaceFileOperationsBlocked ||
            Keyboard.Modifiers != ModifierKeys.None || e.ClickCount != 1)
        { ResetFolderRenameGesture(); return false; }
        var now=Stopwatch.GetTimestamp();
        bool rename=item.IsSelected && _folderRenameClick is { } previous &&
            ReferenceEquals(previous.Tree,tree)&&
            string.Equals(previous.Path,identity,StringComparison.OrdinalIgnoreCase)&&
            IsSlowRenameClick(Stopwatch.GetElapsedTime(previous.Timestamp,now).TotalMilliseconds,e.ClickCount);
        _folderRenamePress=new(tree,identity,e.GetPosition(tree),now,rename);
        return rename;
    }

    private void FinishFolderRenamePress(object sender, MouseButtonEventArgs e)
    {
        if (_folderRenamePress is not { } press) return;
        _folderRenamePress=null;
        var point=e.GetPosition(press.Tree);
        var item=FindInlineRenameAncestor<TreeViewItem>(press.Tree.InputHitTest(point) as DependencyObject);
        if(!ReferenceEquals(sender,press.Tree)||_folderDragActive||
           item is not {IsSelected:true}||
           !string.Equals(FolderRenameIdentity(item),press.Path,StringComparison.OrdinalIgnoreCase)||
           FolderRenameLabelAt(press.Tree,item,point) is not { } label||
           Math.Abs(point.X-press.Position.X)>=Math.Max(20,SystemParameters.MinimumHorizontalDragDistance)||
           Math.Abs(point.Y-press.Position.Y)>=Math.Max(20,SystemParameters.MinimumVerticalDragDistance))
        {ResetFolderRenameGesture();return;}
        if(press.Rename)
        {
            ResetFolderRenameGesture();
            BeginFolderInlineRename(item,label);
            e.Handled=true;
        }
        else _folderRenameClick=new(press.Tree,press.Path,press.Timestamp);
    }

    private static string? FolderRenameIdentity(TreeViewItem item) => item.Tag switch
    {
        FolderTreeTag tag=>tag.FullPath,
        VirtualFolderTag {Id.Length:>0} tag=>"virtual:"+tag.Id,
        _=>null
    };

    private void BeginFolderInlineRename(TreeViewItem item, TextBlock label)
    {
        if (FolderRenameIdentity(item) is not string identity ||
            (item.Tag is FolderTreeTag tag&&!FolderTransferSourceAllowed(tag.FullPath)) ||
            FaceFileOperationsBlocked || label.Parent is not Grid grid) return;
        EndFolderInlineRename(focusItem:false);
        var source=item.Tag is VirtualFolderTag?identity:Path.TrimEndingDirectorySeparator(identity);
        var name=item.Tag is VirtualFolderTag v?v.Name:Path.GetFileName(source);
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
        editor.Unloaded+=(_,_) =>
        {
            if (ReferenceEquals(_inlineFolderRename,session))
                EndFolderInlineRename(focusItem:false);
        };
        editor.TextChanged+=(_,_) =>
        {
            editor.ClearValue(Control.BorderBrushProperty);
        };
        editor.Focus();
        editor.SelectAll();
        _=Dispatcher.BeginInvoke(new Action(() =>
        {
            if (ReferenceEquals(_inlineFolderRename,session)&&editor.IsLoaded&&!editor.IsKeyboardFocusWithin)
            {Keyboard.Focus(editor);editor.SelectAll();}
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

    // Handle at the window's preview stage, even when the editor has
    // temporarily lost keyboard focus during tree navigation.
    private bool TryHandleFolderInlineRenameKey(KeyEventArgs e)
    {
        if(_inlineFolderRename is null||e.Handled||e.Key is not (Key.Enter or Key.Escape))return false;
        e.Handled=true;
        if(e.IsRepeat||_inlineFolderRename.Validating)return true;
        if(e.Key==Key.Escape)EndFolderInlineRename(focusItem:true);
        else _=CommitFolderInlineRenameAsync();
        return true;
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
        if (_inlineFolderRename is not { } session||session.Validating) return;
        var name=session.Editor.Text;
        if (!ValidInlineFolderName(name))
        { FolderInlineRenameError(session,UiLanguage.T("Ungültiger Ordnername.")); return; }
        if(session.Item.Tag is VirtualFolderTag virtualTag)
        {
            session.Validating=true;
            try
            {
                await Task.Run(()=>new PCasa.App.Data.VirtualFolderRepository(_database).Rename(virtualTag.Id,name));
                EndFolderInlineRename(focusItem:false);RebuildVirtualTrees();
                await ApplyTagFilterAsync(scrollToTop:false);
            }
            catch(Exception ex){FolderInlineRenameError(session,ex.Message);}
            finally{session.Validating=false;}
            return;
        }
        if (string.Equals(name,Path.GetFileName(session.Source),StringComparison.Ordinal))
        { EndFolderInlineRename(focusItem:true); return; }
        var parent=Path.GetDirectoryName(session.Source);
        if (parent is null) return;
        var target=Path.Combine(parent,name);
        // Keep the existing no-overwrite and no ambiguous case-only rename
        // policy. Actual worker revalidates the endpoints before moving.
        if (string.Equals(session.Source,target,StringComparison.OrdinalIgnoreCase))
        { FolderInlineRenameError(session,UiLanguage.T("Der Zielname ist bereits vorhanden: ")+target); return; }
        // Validate the target without blocking the UI. Invalid names or
        // existing targets retain the editor for correction. After a
        // successful check close it BEFORE awaiting the scheduler.
        session.Validating=true;
        session.Editor.IsReadOnly=true;
        try
        {
            var check=await Task.Run(() => (Source:Directory.Exists(session.Source),
                Target:SourceFilePresence.Probe(target)));
            if(_shutdownStarted)return;
            if(!check.Source||check.Target==FilePresence.Unknown)
            {FolderInlineRenameError(session,UiLanguage.T("Ordner ist nicht verfügbar."));return;}
            if(check.Target==FilePresence.Present)
            {FolderInlineRenameError(session,UiLanguage.T("Der Zielname ist bereits vorhanden: ")+target);return;}
            if(ReferenceEquals(_inlineFolderRename,session))EndFolderInlineRename(focusItem:true);
            await MoveCatalogFolderCoreAsync(session.Source,target,transfer:false,
                monitorTarget:FolderCopyMonitoringRequested(session.Source));
        }
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Rename.InlineFolder",ex);
            if(!_shutdownStarted)
            {
                if(ReferenceEquals(_inlineFolderRename,session))FolderInlineRenameError(session,ex.Message);
                else ShowFileActionError(ex);
            }
        }
        finally
        {
            session.Validating=false;
            if(ReferenceEquals(_inlineFolderRename,session))session.Editor.IsReadOnly=false;
        }
    }
}
