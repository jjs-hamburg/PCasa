using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private const string FolderTransferFormat="PCasa.FolderTreeTransfer.v1";
    private string? _folderDragSource;
    private Point _folderDragStart;
    private bool _folderDragActive;
    private MainWindow? NativeFolderDragSource => WorkspaceWindows.FirstOrDefault(w => w._folderDragActive);
    private MainWindow? _folderRightDropWindow;
    private bool _folderDragRight;
    private (string Source,string Target,DragDropEffects Choices,bool Monitor)? _folderRightDrop;
    private ContextMenu? _folderRightDropMenu;
    private DispatcherTimer? _folderDropHighlightTimer;
    private DispatcherTimer? _folderDragScrollTimer;
    private DispatcherTimer? _folderDragExpandTimer;
    private string? _folderDragExpandPath;
    private ScrollViewer? _folderDragScroller;
    private Action? _folderDragScrollRefresh;
    private TreeView? _folderDragTargetTree;
    private DragDropEffects _folderDragResolvedEffect;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FolderDragCursorPoint { public int X; public int Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint="GetCursorPos")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetFolderDragCursorPos(out FolderDragCursorPoint point);

    private static Point? FolderDragCursorRelativeTo(FrameworkElement element)
        => GetFolderDragCursorPos(out var point) && PresentationSource.FromVisual(element) is not null
            ? element.PointFromScreen(new Point(point.X, point.Y)) : null;

    // Real folder rows use pixel scrolling. At the inner edge the movement
    // is gentle; it accelerates continuously toward the physical view edge.
    // The timer, not the frequency of mouse messages, determines the speed.
    internal static double FolderDragScrollDelta(double y, double height)
    {
        if (height <= 0 || y < 0 || y > height) return 0;
        double edge = Math.Min(96, height / 4);
        double depth = y < edge ? (edge - y) / edge :
            y > height - edge ? (y - height + edge) / edge : 0;
        if (depth <= 0) return 0;
        return (y < edge ? -1 : 1) * (2 + 94 * depth * depth);
    }

    private void UpdateFolderDragAutoScroll(ScrollViewer scroller, Point pointer, Action refreshTarget)
    {
        if (pointer.X < 0 || pointer.X > scroller.ActualWidth ||
            FolderDragScrollDelta(pointer.Y, scroller.ViewportHeight) == 0)
        {
            StopFolderDragAutoScroll();
            return;
        }
        _folderDragScroller = scroller;
        _folderDragScrollRefresh = refreshTarget;
        if (_folderDragScrollTimer is null)
        {
            _folderDragScrollTimer = new DispatcherTimer(DispatcherPriority.Background)
                { Interval = TimeSpan.FromMilliseconds(30) };
            _folderDragScrollTimer.Tick += FolderDragAutoScrollTick;
        }
        _folderDragScrollTimer.Start();
    }

    private void StopFolderDragAutoScroll()
    {
        _folderDragScrollTimer?.Stop();
        _folderDragScroller = null;
        _folderDragScrollRefresh = null;
    }

    private void UpdateFolderDragExpansion(TreeViewItem? item)
    {
        if(NativeFolderDragSource is null||item is not {IsExpanded:false,HasItems:true,Tag:FolderTreeTag tag})
        {StopFolderDragExpansion();return;}
        if(string.Equals(_folderDragExpandPath,tag.FullPath,StringComparison.OrdinalIgnoreCase))return;
        StopFolderDragExpansion();
        _folderDragExpandPath=tag.FullPath;
        if(_folderDragExpandTimer is null)
        {
            _folderDragExpandTimer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(650)};
            _folderDragExpandTimer.Tick+=FolderDragExpandTick;
        }
        _folderDragExpandTimer.Start();
    }

    private void StopFolderDragExpansion()
    {
        _folderDragExpandTimer?.Stop();
        _folderDragExpandPath=null;
    }

    private void FolderDragExpandTick(object? sender,EventArgs e)
    {
        var path=_folderDragExpandPath;
        StopFolderDragExpansion();
        // Re-hit-test at the stationary pointer: a scroll or tree rebuild
        // may have moved the row. Expand only the still-hovered real folder.
        if(NativeFolderDragSource is null||path is null||_shutdownStarted||
           FolderDragCursorRelativeTo(FoldersTree) is not Point point||
           TreeDropItemAt(FoldersTree,point,requireMonitored:false) is not {IsExpanded:false,HasItems:true,Tag:FolderTreeTag tag} item||
           !string.Equals(path,tag.FullPath,StringComparison.OrdinalIgnoreCase))return;
        item.IsExpanded=true;
    }

    private void FolderDragAutoScrollTick(object? sender, EventArgs e)
    {
        if ((NativeFolderDragSource is null && NativeGalleryDragSource is null) || _shutdownStarted ||
            _folderDragScroller is not { IsVisible: true } scroller ||
            _folderDragScrollRefresh is not { } refreshTarget ||
            FolderDragCursorRelativeTo(scroller) is not Point pointer)
        {
            StopFolderDragAutoScroll();
            return;
        }
        double delta = FolderDragScrollDelta(pointer.Y, scroller.ViewportHeight);
        if (delta == 0 || pointer.X < 0 || pointer.X > scroller.ActualWidth)
        {
            StopFolderDragAutoScroll();
            return;
        }
        double next = Math.Clamp(scroller.VerticalOffset + delta, 0, scroller.ScrollableHeight);
        if (next != scroller.VerticalOffset)
        {
            scroller.ScrollToVerticalOffset(next);
        }
        // At a stationary pointer the row can still change as the list
        // scrolls. Hit-test the current view; the drop also hit-tests again.
        refreshTarget();
    }

    private static bool FolderTransferSourceAllowed(string path)
        => !string.IsNullOrEmpty(Path.GetFileName(Path.TrimEndingDirectorySeparator(path))) &&
           !IsConvertedVirtualFolderRoot(path)&&!FolderTreeCopyService.IsStagingPath(path);

    private bool FolderMoveAllowed(string source,string targetParent)
    {
        var from=DisplayedMonitoredRoot(source);
        return FolderTransferSourceAllowed(source)&&
            !_dropTargetProjection.Any(entry=>entry.Folder.Id!=from?.Id&&
                FolderExclusionRules.IsAtOrBelow(entry.Folder.LocalPath,source));
    }

    private bool FolderTransferTargetAllowed(string source,string targetParent,bool move)
        =>!FaceFileOperationsBlocked&&FolderTreeCopyService.CanCopyToParent(source,targetParent)&&
          (!move||FolderMoveAllowed(source,targetParent));

    internal static DragDropEffects FolderDropEffect(string source,string target,DragDropKeyStates keys)
    {
        bool ctrl=(keys&DragDropKeyStates.ControlKey)!=0,shift=(keys&DragDropKeyStates.ShiftKey)!=0;
        if(ctrl&&shift)return DragDropEffects.None; // no link creation
        return shift||!ctrl&&string.Equals(Path.GetPathRoot(source),Path.GetPathRoot(target),StringComparison.OrdinalIgnoreCase)
            ?DragDropEffects.Move:DragDropEffects.Copy;
    }

    // Native FileDrop remains COPY-only so Explorer never moves a monitored
    // folder outside the durable PCasa transfer. The semantic move decision
    // is nevertheless shown with Windows' plain move arrow, not the plus.
    internal static DragDropEffects FolderNativeTransportEffect(DragDropEffects resolved)
        => resolved==DragDropEffects.None?DragDropEffects.None:DragDropEffects.Copy;

    internal static bool FolderUsesMoveCursor(DragDropEffects resolved,DragDropEffects native)
        => resolved==DragDropEffects.Move&&(native&(DragDropEffects.Copy|DragDropEffects.Move))==DragDropEffects.Copy;

    private void FolderTransfer_GiveFeedback(object sender,GiveFeedbackEventArgs e)
    {
        if(WorkspaceWindows.Any(window=>window._folderDragTargetTree is not null&&FolderUsesMoveCursor(window._folderDragResolvedEffect,e.Effects)))
        {
            e.UseDefaultCursors=false;
            Mouse.SetCursor(Cursors.Arrow);
        }
        else e.UseDefaultCursors=true;
        e.Handled=true;
    }

    private void FolderTransfer_PreviewMouseLeftButtonUp(object sender,MouseButtonEventArgs e)
    {
        if (!_folderDragRight) _folderDragSource=null;
        FinishFolderRenamePress(sender, e);
    }
    private void FolderTransfer_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_folderDragRight && !_folderDragActive) _folderDragSource=null;
    }

    private void FolderTransfer_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_folderDragActive || _folderRightDrop is not null || _folderRightDropMenu is not null)
            e.Handled=true;
    }

    private void FolderTransfer_QueryContinueDrag(object sender, QueryContinueDragEventArgs e)
    {
        if (!_folderDragActive || !_folderDragRight) return;
        e.Action = e.EscapePressed || (e.KeyStates&DragDropKeyStates.LeftMouseButton)!=0
            ? DragAction.Cancel
            : (e.KeyStates&DragDropKeyStates.RightMouseButton)==0
                ? DragAction.Drop : DragAction.Continue;
        e.Handled=true;
    }

    private void FolderTransfer_MouseLeave(object sender,MouseEventArgs e)
    {
        if(!_folderDragActive)_folderDragSource=null;
    }

    private void FolderTransfer_PreviewMouseMove(object sender,MouseEventArgs e)
    {
        if ((_folderDragRight ? e.RightButton : e.LeftButton)!=MouseButtonState.Pressed)
        { _folderDragSource=null;return; }
        if(_folderDragSource is not string source||_folderDragActive||FaceFileOperationsBlocked)return;
        var tree=sender as TreeView??FoldersTree;
        var point=e.GetPosition(tree);
        if(Math.Abs(point.X-_folderDragStart.X)<Math.Max(20,SystemParameters.MinimumHorizontalDragDistance)&&
           Math.Abs(point.Y-_folderDragStart.Y)<Math.Max(20,SystemParameters.MinimumVerticalDragDistance))return;
        ResetFolderRenameGesture();
        _folderDragSource=null;_folderDragActive=true;
        _folderRightDrop=null;
        _folderRightDropWindow=null;
        _folderDropHighlightTimer?.Stop();
        _folderDragTargetTree=null;_folderDragResolvedEffect=DragDropEffects.None;
        using var interaction=_scheduler.BeginNativeDragInteraction();
        tree.GiveFeedback+=FolderTransfer_GiveFeedback;
        try
        {
            // Explorer receives real file paths, but only the catalog's own
            // drop handler may perform a move. OLE is copy-only outside PCasa.
            var data=new DataObject(FolderTransferFormat,source);
            data.SetData(DataFormats.FileDrop,new[]{source});
            DragDrop.DoDragDrop(tree,data,DragDropEffects.Copy);
        }
        catch(Exception ex){_folderRightDrop=null;PCasaDiagnostics.Write("Folder.TransferDrag",ex);}
        finally
        {
            tree.GiveFeedback-=FolderTransfer_GiveFeedback;
            _folderDragActive=false;
            _folderDragRight=false;
            foreach(var window in WorkspaceWindows.ToArray())
            {
                window._folderDragTargetTree=null;window._folderDragResolvedEffect=DragDropEffects.None;
                window.StopFolderDragExpansion();
                window.StopFolderDragAutoScroll();
                if(window._folderDropHighlightTimer?.IsEnabled!=true)window.HighlightDropFolder(null);
            }
        }
        // Open the choice menu only after the nested native drag loop ends.
        // Neither the native drop effect nor dismissing the menu moves files.
        if (_folderRightDrop is { } choice)
        {
            _=Dispatcher.BeginInvoke(new Action(()=>
            {
                _folderRightDrop=null;
                (_folderRightDropWindow ?? this).ShowFolderRightDropMenu(choice.Source,choice.Target,choice.Choices,choice.Monitor);
                _folderRightDropWindow=null;
            }),DispatcherPriority.Input);
        }
        e.Handled=true;
    }

    private bool TryFolderTransferDragOver(object sender,DragEventArgs e)
    {
        if(!e.Data.GetDataPresent(FolderTransferFormat,false))return false;
        e.Handled=true;e.Effects=DragDropEffects.None;
        if(sender is not TreeView tree||(!ReferenceEquals(tree,FoldersTree)&&!ReferenceEquals(tree,FlatFoldersTree))||
           NativeFolderDragSource is null||e.Data.GetData(FolderTransferFormat,false) is not string source)
        {
            _folderDragTargetTree=null;_folderDragResolvedEffect=DragDropEffects.None;
            StopFolderDragAutoScroll();StopFolderDragExpansion();HighlightDropFolder(null);return true;
        }
        _folderDragTargetTree=tree;
        const DragDropEffects operations=DragDropEffects.Copy|DragDropEffects.Move;
        if(FindTreeScrollViewer(tree) is { } scroller)
        {
            var keys=e.KeyStates;
            UpdateFolderDragAutoScroll(scroller,e.GetPosition(scroller),()=>
            {
                if(ReferenceEquals(_folderDragTargetTree,tree)&&FolderDragCursorRelativeTo(tree) is Point pointer)
                    _folderDragResolvedEffect=ResolveFolderTransferDropTarget(tree,pointer,source,keys,operations);
            });
        }
        else StopFolderDragAutoScroll();
        _folderDragResolvedEffect=ResolveFolderTransferDropTarget(tree,e.GetPosition(tree),source,e.KeyStates,operations);
        e.Effects=FolderNativeTransportEffect(_folderDragResolvedEffect);
        return true;
    }

    private DragDropEffects ResolveFolderTransferDropTarget(TreeView tree,Point pointer,string source,
        DragDropKeyStates keys,DragDropEffects allowed)
    {
        var item=TreeDropItemAt(tree,pointer,requireMonitored:false);
        if(item?.Tag is FolderTreeTag tag)
        {
            // The immediate row may reject a drop (e.g. the source's parent),
            // while one of its children is a valid destination.
            if(ReferenceEquals(tree,FoldersTree)&&!FolderExclusionRules.IsAtOrBelow(tag.FullPath,source))
                UpdateFolderDragExpansion(item);
            else StopFolderDragExpansion();
            var effect=NativeFolderDragSource?._folderDragRight==true
                ? FolderRightDragFeedback(FolderDropOperations(source,tag.FullPath,allowed))
                : FolderDropEffect(source,tag.FullPath,keys);
            if(effect!=DragDropEffects.None&&(allowed&effect)!=0&&
               FolderTransferTargetAllowed(source,tag.FullPath,effect==DragDropEffects.Move))
            {HighlightDropFolder(item);return effect;}
        }
        else StopFolderDragExpansion();
        HighlightDropFolder(null);
        return DragDropEffects.None;
    }

    private bool TryFolderTransferDrop(object sender,DragEventArgs e)
    {
        if(!e.Data.GetDataPresent(FolderTransferFormat,false))return false;
        TryFolderTransferDragOver(sender,e);
        StopFolderDragExpansion();
        StopFolderDragAutoScroll();
        var resolved=_folderDragResolvedEffect;
        if(resolved==DragDropEffects.None||_highlightedDropFolder?.Tag is not FolderTreeTag target||
           e.Data.GetData(FolderTransferFormat,false) is not string source)return true;
        bool move=resolved==DragDropEffects.Move;
        if (NativeFolderDragSource is { _folderDragRight: true } dragSource)
        {
            var choices=FolderDropOperations(source,target.FullPath,DragDropEffects.Copy|DragDropEffects.Move);
            if (choices!=DragDropEffects.None)
            {
                dragSource._folderRightDrop=(source,target.FullPath,choices,FolderCopyMonitoringRequested(source));
                dragSource._folderRightDropWindow=this;
            }
            return true;
        }
        _folderDropHighlightTimer??=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(650)};
        _folderDropHighlightTimer.Stop();
        _folderDropHighlightTimer.Tick-=ClearFolderDropHighlight;
        _folderDropHighlightTimer.Tick+=ClearFolderDropHighlight;
        _folderDropHighlightTimer.Start();
        _=Dispatcher.BeginInvoke(new Action(()=>_=TransferFolderAsync(source,target.FullPath,move)),DispatcherPriority.Background);
        return true;
    }

    private DragDropEffects FolderDropOperations(string source,string target,DragDropEffects allowed)
    {
        var choices=DragDropEffects.None;
        if ((allowed&DragDropEffects.Copy)!=0&&FolderTransferTargetAllowed(source,target,false))
            choices|=DragDropEffects.Copy;
        if ((allowed&DragDropEffects.Move)!=0&&FolderTransferTargetAllowed(source,target,true))
            choices|=DragDropEffects.Move;
        return choices;
    }

    // Right-drag feedback is provisional; the menu alone selects the operation.
    private static DragDropEffects FolderRightDragFeedback(DragDropEffects choices)
        => (choices&DragDropEffects.Copy)!=0 ? DragDropEffects.Copy :
           (choices&DragDropEffects.Move)!=0 ? DragDropEffects.Move : DragDropEffects.None;

    private static ContextMenu CreateTransferDropChoiceMenu(DragDropEffects choices,Action<bool> execute)
    {
        var menu=new ContextMenu();
        menu.SetResourceReference(Control.BackgroundProperty,"PcasaPanelBrush");
        foreach (var (title,effect) in new[]
        {
            ("Kopieren",DragDropEffects.Copy),("Verschieben",DragDropEffects.Move)
        })
        {
            var item=new MenuItem{Header=UiLanguage.T(title),IsEnabled=(choices&effect)!=0};
            item.Click+=(_,_)=> { if (item.IsEnabled) execute(effect==DragDropEffects.Move); };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var cancel=new MenuItem{Header=UiLanguage.T("Abbrechen")};
        cancel.Click+=(_,_)=>menu.IsOpen=false;
        menu.Items.Add(cancel);
        return menu;
    }

    private void ShowFolderRightDropMenu(string source,string target,DragDropEffects choices,bool monitor)
    {
        if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
        var menu=CreateTransferDropChoiceMenu(choices,move=>
        {
            // Revalidate after the user has spent time in the menu.
            if (FolderTransferTargetAllowed(source,target,move))
                _=Dispatcher.BeginInvoke(new Action(()=>_=TransferFolderCoreAsync(source,target,move,monitor)),
                    DispatcherPriority.Background);
        });
        _folderRightDropMenu=menu;
        menu.PlacementTarget=FoldersTree;
        menu.Placement=System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.Closed+=(_,_)=> { if (ReferenceEquals(_folderRightDropMenu,menu)) _folderRightDropMenu=null; };
        menu.IsOpen=true;
    }

    private void ClearFolderDropHighlight(object? sender,EventArgs e)
    {
        _folderDropHighlightTimer?.Stop();HighlightDropFolder(null);
    }

    // Capture the source-view decision at the gesture, not at a later paste
    // or when a persisted job is recovered. Exclusions are effective rules.
    private bool FolderCopyMonitoringRequested(string source)
    {
        if(!_explorerModeActive)return true;
        var owner=DisplayedMonitoredRoot(source);
        return owner is not null&&!FolderExclusionRules.IsExcluded(source,
            DisplayedExcludedPaths(owner.Id),DisplayedIncludedPaths(owner.Id));
    }

    private static bool IsRemovableFolderTarget(string target)
    {
        var root=Path.GetPathRoot(target)??throw new IOException("Invalid folder destination.");
        // UNC shares are network destinations, not local removable drives.
        if(root.StartsWith(@"\\",StringComparison.Ordinal))return false;
        var type=new DriveInfo(root).DriveType;
        if(type is DriveType.Unknown or DriveType.NoRootDirectory)
            throw new DurablePackageRetryException("Destination drive type not available: "+root);
        return type==DriveType.Removable;
    }

    private void CopyFolderToClipboard(bool cut,FolderTreeTag? selected=null)
    {
        if(RejectFaceFileOperation("FolderClipboard")||(selected??ContextFolder()) is not { } folder||
           !FolderTransferSourceAllowed(folder.FullPath))return;
        try
        {
            var data=new DataObject(FolderTransferFormat,folder.FullPath);
            data.SetData(FolderTransferFormat+".Move",cut?"1":"0");
            data.SetData(FolderTransferFormat+".Monitor",FolderCopyMonitoringRequested(folder.FullPath)?"1":"0");
            Clipboard.SetDataObject(data,true);
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private static (string Path,bool Move,bool? Monitor)? ReadFolderClipboard()
    {
        try
        {
            if(Clipboard.GetData(FolderTransferFormat) is string path)
                return (path,Equals(Clipboard.GetData(FolderTransferFormat+".Move"),"1"),
                    Clipboard.GetData(FolderTransferFormat+".Monitor") is string monitor?monitor=="1":null);
        }
        catch(Exception ex){PCasaDiagnostics.Write("Folder.Clipboard",ex);}
        return null;
    }

    private async Task PasteFolderAsync(FolderTreeTag? selected=null)
    {
        if(RejectFaceFileOperation("FolderPaste")||(selected??ContextFolder()) is not { } target)return;
        if(ReadFolderClipboard() is not { } request)return;
        if(await TransferFolderCoreAsync(request.Path,target.FullPath,request.Move,
            request.Monitor??FolderCopyMonitoringRequested(request.Path))&&request.Move)
        {
            try{if(ReadFolderClipboard()==request)Clipboard.Clear();}
            catch(Exception ex){PCasaDiagnostics.Write("Folder.ClipboardClear",ex);}
        }
    }

    private void FolderTransfer_Cut_Click(object sender,RoutedEventArgs e)=>CopyFolderToClipboard(true);
    private void FolderTransfer_Copy_Click(object sender,RoutedEventArgs e)=>CopyFolderToClipboard(false);
    private async void FolderTransfer_Paste_Click(object sender,RoutedEventArgs e)=>await PasteFolderAsync();

    private void UpdateFolderTransferMenu(FolderTreeTag? tag)
    {
        var state=FolderTransferMenuState(tag);
        ContextCopyFolderMenuItem.IsEnabled=state.Copy;
        ContextCutFolderMenuItem.IsEnabled=state.Cut;
        ContextPasteFolderMenuItem.IsEnabled=state.Paste;
    }

    private (bool Copy,bool Cut,bool Paste) FolderTransferMenuState(FolderTreeTag? tag)
    {
        var path=tag?.FullPath;
        bool source=path is not null&&!FaceFileOperationsBlocked&&FolderTransferSourceAllowed(path);
        var owner=path is not null?DisplayedMonitoredRoot(path):null;
        bool cut=source&&!_dropTargetProjection.Any(entry=>entry.Folder.Id!=owner?.Id&&
            FolderExclusionRules.IsAtOrBelow(entry.Folder.LocalPath,path!));
        bool paste=path is not null&&ReadFolderClipboard() is { } request&&FolderTransferTargetAllowed(request.Path,path,request.Move);
        return (source,cut,paste);
    }

    private Task<bool> TransferFolderAsync(string source,string parent,bool move)
        =>TransferFolderCoreAsync(source,parent,move,FolderCopyMonitoringRequested(source));

    private async Task<bool> TransferFolderCoreAsync(string source,string parent,bool move,bool monitorTarget)
    {
        if(RejectFaceFileOperation("FolderTransfer",source))return false;
        if(move&&!FolderMoveAllowed(source,parent))
        {
            ShowFileActionError(new IOException(UiLanguage.T("Ungültiges Ordnerziel.")));
            return false;
        }
        if(!FolderTransferTargetAllowed(source,parent,move))return false;
        var target=Path.Combine(parent,Path.GetFileName(Path.TrimEndingDirectorySeparator(source)));
        if(move)return await MoveCatalogFolderCoreAsync(source,target,transfer:true,monitorTarget);
        // A new explicit drag of the same source to the same target may
        // retry an unresolved recipe. Do not accumulate identical failed
        // intents, or discard a partial copy that owns physical files.
        try
        {
            var pending=await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).Pending()
                .Where(row=>row.Type=="folder-copy-v2")
                .Select(row=>(Row:row,Recipe:JsonSerializer.Deserialize<ProgressiveFolderCopyRecipe>(row.Payload)))
                .Where(item=>item.Recipe is not null&&
                    string.Equals(item.Recipe.Source,source,StringComparison.OrdinalIgnoreCase)&&
                    string.Equals(item.Recipe.Target,target,StringComparison.OrdinalIgnoreCase))
                .OrderBy(item=>item.Row.Sequence).ToArray());
            // Explicit new copy after proven physical deletion: do not
            // revive the old manifest, file receipts or cursor.
            var retired=new HashSet<string>(StringComparer.Ordinal);
            foreach(var old in pending.Where(item=>(item.Row.State is "deferred" or "paused")&&
                (item.Recipe!.Started||item.Row.CompletedSteps>0)))
            {
                if(!await Task.Run(()=>FolderTreeCopyService.ProgressiveTargetRemoved(target,old.Row.Key)))continue;
                if(await _scheduler.DeleteDurableTaskAsync(old.Row.Key))
                {
                    retired.Add(old.Row.Key);
                    PCasaDiagnostics.WriteMessage("Folder.CopyRetired",$"Key={old.Row.Key}; Target={target}");
                }
            }
            pending=pending.Where(item=>!retired.Contains(item.Row.Key)).ToArray();
            if(pending.Length>0)
            {
                var started=pending.Where(item=>item.Recipe!.Started||item.Row.CompletedSteps>0||
                    item.Row.State is "running" or "queued").ToArray();
                if(started.Length>1)
                    throw new IOException("Mehrere offene Kopieraufträge für dieses Ziel. Bitte Taskmanager prüfen.");
                var selected=started.Length==1?started[0]:pending[0];
                foreach(var duplicate in pending.Where(item=>item.Row.Key!=selected.Row.Key&&
                    item.Row.State=="deferred"&&!item.Recipe!.Started&&item.Row.CompletedSteps==0))
                    await _scheduler.DeleteDurableTaskAsync(duplicate.Row.Key);
                if(selected.Row.State=="deferred")
                {
                    if(!await Task.Run(()=>_scheduler.RetryDurableTask(selected.Row.Key)))
                    {
                        _taskManagerWindow?.RequestRefresh();
                        return false;
                    }
                }
                else if(selected.Row.State=="paused")
                {
                    if(!await Task.Run(()=>_scheduler.ResumeDurableTask(selected.Row.Key)))
                    {
                        _taskManagerWindow?.RequestRefresh();
                        return false;
                    }
                }
                _taskManagerWindow?.RequestRefresh();
                return true;
            }
        }
        catch(Exception ex){ShowFileActionError(ex);return false;}
        var key="folder:copy:"+Guid.NewGuid().ToString("N");
        BeginVisibleManualOperationForDirectory(key,UiLanguage.T("Ordner kopieren"),0,target);
        PCasaDiagnostics.WriteMessage("Folder.CopyRequested",$"Key={key}; Source={source}; Target={target}; MonitorRequested={monitorTarget}");
        bool completed=false;
        int decodeFailures=0;
        var displayedOwner=DisplayedMonitoredRoot(target);
        bool newRegistration=monitorTarget&&(displayedOwner is null||
            FolderExclusionRules.IsExcluded(target,DisplayedExcludedPaths(displayedOwner.Id),
                DisplayedIncludedPaths(displayedOwner.Id)));
        try
        {
            var completion=await _scheduler.AdmitDurableRecipeAsync(key,"folder-copy-v2",
                JsonSerializer.Serialize(new ProgressiveFolderCopyRecipe(source,target,AutoMonitorTarget:monitorTarget)),SchedulerPriority.ManualAction);
            await completion;
            var committed=await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).CompletedPayload(key));
            if(committed is null)return false;
            decodeFailures=JsonSerializer.Deserialize<ProgressiveFolderCopyRecipe>(committed)?.DecodeFailures?.Length??0;
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
            {
                if(newRegistration)await RefreshFolderMutationProjectionAsync(copiedTarget:target);
                else foreach(var window in WorkspaceWindows.ToArray())
                    await window.RefreshProgressiveFolderCopyProjectionAsync(target);
            }
            completed=true;
            return true;
        }
        catch(OperationCanceledException){return false;}
        catch(Exception ex)
        {
            _taskManagerWindow?.RequestRefresh();
            ShowFileActionError(ex);
            return false;
        }
        finally
        {
            EndVisibleManualOperation(key);
            // EndManualOperation can itself publish presenter text. The
            // confirmed success must be the last status for this operation.
            if(completed&&!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
                PublishTransferCompletionStatus(UiLanguage.T("Ordner kopiert: ")+target+
                    (decodeFailures>0?" · "+UiLanguage.Format("{0} Dateien mit Bildlesefehlern",decodeFailures):string.Empty));
        }
    }

    private void ValidateFolderMoveOnWorker(string key,string source,string target,MonitoredFolder? owner,bool extended=false)
    {
        var parent=Path.GetDirectoryName(target)??throw new IOException("Invalid folder destination.");
        var roots=_folderRepository.GetAll();
        var targetOwner=FolderExclusionRules.FindOwner(target,roots);
        if(!FolderTransferSourceAllowed(source)||FolderTreeCopyService.IsStagingPath(target)||
           roots.Any(root=>(!extended||root.Id!=owner?.Id)&&FolderExclusionRules.IsAtOrBelow(root.LocalPath,source)||
                FolderExclusionRules.IsAtOrBelow(root.LocalPath,target))||
           FolderExclusionRules.IsAtOrBelow(target,source)||
           (!extended&&(owner is null||targetOwner is null||
                FolderExclusionRules.IsExcluded(source,_folderRepository.GetExcludedPaths(owner.Id),_folderRepository.GetIncludedPaths(owner.Id))||
                FolderExclusionRules.IsExcluded(target,_folderRepository.GetExcludedPaths(targetOwner.Id),_folderRepository.GetIncludedPaths(targetOwner.Id)))))
            throw new IOException(UiLanguage.T("Ungültiges Ordnerziel."));
        FolderTreeCopyService.RejectLinkedAncestors(source);
        FolderTreeCopyService.RejectLinkedAncestors(parent);
        // Existing ID-based metadata jobs resolve the new image path.
        // Do not invalidate an accepted recipe that contains a literal
        // source/destination path in the moving subtree.
        foreach(var pending in new DurablePackageJournal(_database).Pending())
        {
            if(pending.Key==key)continue;
            using var document=JsonDocument.Parse(pending.Payload);
            if(ReferencesSubtree(document.RootElement))
                throw new IOException(UiLanguage.T("Der Ordner wird von einem anderen vorgemerkten Auftrag verwendet."));
        }
        bool ReferencesSubtree(JsonElement element)
        {
            if(element.ValueKind==JsonValueKind.String)
            {
                var value=element.GetString();
                if(string.IsNullOrEmpty(value)||!Path.IsPathFullyQualified(value))return false;
                try{return FolderExclusionRules.IsAtOrBelow(value,source)||FolderExclusionRules.IsAtOrBelow(value,target);}
                catch(ArgumentException){return false;}
                catch(NotSupportedException){return false;}
            }
            if(element.ValueKind==JsonValueKind.Array)return element.EnumerateArray().Any(ReferencesSubtree);
            if(element.ValueKind==JsonValueKind.Object)return element.EnumerateObject().Any(property=>ReferencesSubtree(property.Value));
            return false;
        }
        // A stale catalog destination is a collision too; never move disk
        // data first and discover that the atomic SQLite rebase cannot commit.
        if(FolderCatalogTargetExists(target))throw new IOException(UiLanguage.T("Der Zielordner existiert bereits."));
    }

    private bool FolderCatalogTargetExists(string target,bool ignoreExclusionRules=false)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT EXISTS(SELECT 1 FROM images WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM photo_folders WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM created_photo_directories WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM monitored_folders WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM excluded_folders WHERE $ignoreExclusions=0 AND (local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE)
                UNION ALL SELECT 1 FROM included_folders WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM face_folder_rules WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM initial_scan_directories WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM initial_scan_file_cursors WHERE local_directory=$p COLLATE NOCASE OR substr(local_directory,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM scan_directory_first_pass WHERE local_directory=$p COLLATE NOCASE OR substr(local_directory,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM scan_directory_verified WHERE local_directory=$p COLLATE NOCASE OR substr(local_directory,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM scan_resume_directories WHERE local_directory=$p COLLATE NOCASE OR substr(local_directory,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM automatic_change_jobs WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM automatic_file_package_progress WHERE directory=$p COLLATE NOCASE OR substr(directory,1,length($prefix))=$prefix COLLATE NOCASE);
            """;
        cmd.Parameters.AddWithValue("$p",target);cmd.Parameters.AddWithValue("$prefix",target+Path.DirectorySeparatorChar);
        cmd.Parameters.AddWithValue("$ignoreExclusions",ignoreExclusionRules?1:0);
        return Convert.ToInt32(cmd.ExecuteScalar())!=0;
    }

    // A folder move has ONE durable scheduler identity and uses the existing
    // folder rename receipt for the atomic catalog phase. A cross-volume
    // copy is verified while the source still has its original name.
    private sealed record FolderMoveRecipe(string Source,string Target,
        long? FromRoot=null,long? ToRoot=null,string? CanonicalSource=null,string? CanonicalTarget=null,
        bool CopyPublished=false,bool CrossVolume=false,bool? AutoMonitorTarget=null,bool RenameOnly=false,
        bool KeepSourceRoot=false,bool DetachSource=false,bool MonitorDestination=false,
        bool SourceWasMonitored=false,long? SourceCreationTicks=null,bool TargetIsNetwork=false,
        bool TargetWasMonitored=false,
        bool RegistrationStarted=false,long? RegisteredTargetId=null,
        long? RegisteredTargetGeneration=null,bool AcknowledgeRegistrationImport=false,
        bool Prepared=false,FolderTreeCopyService.CopyEntry[]? Entries=null,
        bool InPlaceCacheCleanup=false,FolderTreeCopyService.CacheCleanupDirectory[]? CacheCleanup=null,
        bool PerFileMove=false,long? MoveOwnerId=null);

    // A canceled job does not roll back completed files or continue moving
    // new ones. The scheduler has settled the worker before calling this.
    private void ReconcileCanceledFolderMove(DurablePackageRecord record)
    {
        var key=record.Key;
        var request=JsonSerializer.Deserialize<FolderMoveRecipe>(record.Payload)
            ??throw new InvalidDataException("Invalid folder move recipe.");
        var rename=new CatalogRenameService(_database);
        var receipt=rename.PendingRenames().FirstOrDefault(row=>row.Id==key);
        if(receipt is null)return; // never started, or physical/catalog move finalized
        var source=request.Source;var target=request.Target;
        var quarantine=FolderTreeCopyService.QuarantinePath(source,key);
        var sourcePresence=SourceFilePresence.Probe(source);
        var targetPresence=SourceFilePresence.Probe(target);
        var quarantinePresence=SourceFilePresence.Probe(quarantine);
        if(sourcePresence==FilePresence.Unknown||targetPresence==FilePresence.Unknown||
            quarantinePresence==FilePresence.Unknown)
            throw new IOException("Folder move endpoints are temporarily unavailable.");
        if(quarantinePresence==FilePresence.Present)
        {
            if(sourcePresence!=FilePresence.ConfirmedMissing||
                request.SourceCreationTicks is long ticks&&Directory.GetCreationTimeUtc(quarantine).Ticks!=ticks)
                throw new IOException("Quarantined directory identity cannot be verified.");
            FolderTreeCopyService.RejectLinkedAncestors(quarantine);
            FolderTreeCopyService.RejectLinkedAncestors(Path.GetDirectoryName(source)!);
            Directory.Move(quarantine,source);
            sourcePresence=FilePresence.Present;
        }
        // An interrupted same-volume atomic rename has no half-moved files.
        // Before catalog publication restore its verified original name.
        if(!receipt.CatalogApplied&&!request.CrossVolume&&sourcePresence==FilePresence.ConfirmedMissing&&
            targetPresence==FilePresence.Present)
        {
            if(request.SourceCreationTicks is long ticks&&Directory.GetCreationTimeUtc(target).Ticks!=ticks)
                throw new IOException("Moved directory identity cannot be verified.");
            FolderTreeCopyService.RejectLinkedAncestors(target);
            FolderTreeCopyService.RejectLinkedAncestors(Path.GetDirectoryName(source)!);
            Directory.Move(target,source);
            sourcePresence=FilePresence.Present;targetPresence=FilePresence.ConfirmedMissing;
        }
        if(!receipt.CatalogApplied&&request.Entries is { } entries&&
            (request.PerFileMove||request.InPlaceCacheCleanup))
        {
            var checkpoints=_durableGalleryTransfers.ReadReceipts(key);
            var roots=_folderRepository.GetAll();
            var owner=FolderExclusionRules.FindOwner(target,roots);
            if(request.MonitorDestination&&request.KeepSourceRoot&&targetPresence==FilePresence.Present&&
                checkpoints.Values.Any(row=>row.Move&&row.Phase is "indexed" or "materialized" or "executing"))
            {
                if(owner is null||FolderExclusionRules.IsExcluded(target,_folderRepository.GetExcludedPaths(owner.Id),
                    _folderRepository.GetIncludedPaths(owner.Id)))
                {
                    new FolderManagerSelectionService(_database).EnsureMonitoredFolder(target,CancellationToken.None,key);
                    owner=FolderExclusionRules.FindOwner(target,_folderRepository.GetAll())
                        ??throw new IOException("Destination monitoring registration failed.");
                }
            }
            foreach(var (ordinal,checkpoint) in checkpoints)
            {
                if(ordinal<0||ordinal>=entries.Length)throw new InvalidDataException("Invalid folder copy checkpoint ordinal.");
                var entry=entries[ordinal];
                if(entry.Directory||FolderTreeCopyService.IsThumbnailCache(entry)||checkpoint.Phase is "planned" or "skipped")continue;
                if(checkpoint.Phase=="indexed"&&request.PerFileMove&&!request.KeepSourceRoot)continue;
                var (from,to)=ProgressiveEntryPaths(source,target,entry);
                if(!string.Equals(from,checkpoint.Source,StringComparison.OrdinalIgnoreCase)||
                    !string.Equals(to,checkpoint.Destination,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Folder move checkpoint identity changed.");
                using var guard=SourceFileLocks.EnterPair(from,to,CancellationToken.None);
                var fromPresence=SourceFilePresence.ProbeWithinRoot(from,Path.GetDirectoryName(source)!);
                if(fromPresence==FilePresence.Present)continue; // do not delete an uncommitted source
                if(fromPresence!=FilePresence.ConfirmedMissing||SourceFilePresence.ProbeWithinRoot(to,Path.GetDirectoryName(target)!)!=FilePresence.Present)
                    throw new IOException("Unverified folder move: "+from);
                if(CatalogImageIdAtPath(from) is long imageId)
                {
                    if(request.MonitorDestination)
                    {
                        if(owner is null||CatalogImageIdAtPath(to) is not null)
                            throw new IOException("Move catalog destination changed: "+to);
                        if(!_imageCatalog.RelocateImage(imageId,from,to,owner,CancellationToken.None,checkpoint.RelocationId))
                            throw new IOException("Move catalog reconciliation failed: "+to);
                    }
                    else if(request.DetachSource)new CatalogRemovalService(_database).DetachImage(imageId,from);
                }
                else if(request.MonitorDestination&&owner is not null&&CatalogMediaFormats.IsSupported(to)&&
                    CatalogImageIdAtPath(to) is null)
                {
                    var scan=ScanTransferredFile(owner,to,CancellationToken.None,key);
                    if(scan.HasUncataloguedFailures)throw new IOException("Move catalog reconciliation failed: "+to);
                }
            }
        }
        // The published target remains, including verified files from legacy
        // copy-first moves. No recursive deletion of either original path.
        if(request.CrossVolume)
            FolderTreeCopyService.FinishCanceledMoveTarget(target,key,sourcePresence==FilePresence.Present);
    }

    private SchedulerTaskPackage BuildFolderMovePackage(string key,string payload)
    {
        var request=JsonSerializer.Deserialize<FolderMoveRecipe>(payload)??throw new InvalidDataException("Invalid folder move recipe.");
        var rename=new CatalogRenameService(_database);
        var package=new SchedulerTaskPackage(key);
        string source=request.Source,target=request.Target;
        string quarantine=FolderTreeCopyService.QuarantinePath(source,key);
        int FileCount()=>request.Entries?.Count(entry=>!entry.Directory&&!FolderTreeCopyService.IsThumbnailCache(entry))??0;
        int MoveTotal()=>request.PerFileMove?FileCount():request.AutoMonitorTarget.HasValue?FileCount()+3:2;
        int MoveProgress(int remaining)=>request.PerFileMove?MoveTotal():MoveTotal()-remaining;
        Action<string> MovePhase(string phase,string path,bool countKnown=true)
        {
            // Cleanup can resume with a subset of the original source.
            // Report the files actually removed, without a false denominator.
            int checkedFiles=0,total=countKnown?FileCount():0;
            _scheduler.ReportProgress(key,phase,0,total,path);
            return file=>_scheduler.ReportProgress(key,phase,++checkedFiles,total,file);
        }
        package.AddStep(token=>
        {
            token.ThrowIfCancellationRequested();
            // The durable child receipts restore progress below. Do not
            // reset an already published copy or an interrupted move to zero.
            if(request.Entries is null)
                _scheduler.ReportProgress(key,"Ordner verschieben",0,
                    request.AutoMonitorTarget.HasValue?0:MoveTotal(),source);
            var receipt=rename.PendingRenames().FirstOrDefault(row=>row.Id==key);
            // A committed move may have removed or relocated its old owner.
            // Recovery must not require the old source configuration again.
            if(receipt?.CatalogApplied==true)
            {
                _scheduler.ReportProgress(key,"Ordner verschieben",MoveProgress(request.AutoMonitorTarget.HasValue?2:1),MoveTotal(),target);
                return Task.CompletedTask;
            }
            var roots=_folderRepository.GetAll();
            var from=FolderExclusionRules.FindOwner(source,roots);
            var to=FolderExclusionRules.FindOwner(target,roots);
            bool extended=request.AutoMonitorTarget.HasValue;
            bool Effective(MonitoredFolder? owner,string path)=>owner is not null&&
                !FolderExclusionRules.IsExcluded(path,_folderRepository.GetExcludedPaths(owner.Id),
                    _folderRepository.GetIncludedPaths(owner.Id));
            if(!extended&&(from is null||to is null))throw new IOException("Monitored folder ownership changed.");
            if(receipt is null)
            {
                ValidateFolderMoveOnWorker(key,source,target,from,extended);
                if(SourceFilePresence.Probe(source)!=FilePresence.Present||!Directory.Exists(source)||
                   SourceFilePresence.Probe(target)!=FilePresence.ConfirmedMissing||
                   SourceFilePresence.Probe(quarantine)!=FilePresence.ConfirmedMissing)
                    throw new IOException("Folder transfer endpoints are not verified.");
                bool sourceMonitored=Effective(from,source);
                bool targetMonitored=Effective(to,target);
                bool removable=extended&&!request.RenameOnly&&IsRemovableFolderTarget(target);
                // Never silently alter an independently configured destination.
                if(removable&&targetMonitored)
                    throw new IOException("Removable target is already monitored; remove that monitoring first.");
                bool monitor=extended?(request.RenameOnly?sourceMonitored:
                    !removable&&(request.AutoMonitorTarget==true||sourceMonitored||targetMonitored)):true;
                bool keepRoot=extended&&monitor&&from is not null&&
                    string.Equals(FolderExclusionRules.Normalize(from.LocalPath),source,StringComparison.OrdinalIgnoreCase);
                // Included descendants inside an excluded source are real
                // monitored subtrees, not a physical-only folder.
                if(extended&&from is not null&&!sourceMonitored&&
                    _folderRepository.GetIncludedPaths(from.Id).Any(path=>FolderExclusionRules.IsAtOrBelow(path,source)))
                    throw new IOException("Excluded source contains independently included directories.");
                var classifiedTarget=PathClassifier.Classify(target);
                request=request with {FromRoot=from?.Id??0,ToRoot=to?.Id??0,
                    CanonicalSource=from is null?PathClassifier.Classify(source).CanonicalPath:
                        FolderScanner.ResolveCanonicalFullPath(from,source),
                    CanonicalTarget=to is null?classifiedTarget.CanonicalPath:
                        FolderScanner.ResolveCanonicalFullPath(to,target),
                    CrossVolume=!string.Equals(Path.GetPathRoot(source),Path.GetPathRoot(target),StringComparison.OrdinalIgnoreCase),
                    PerFileMove=extended&&!string.Equals(Path.GetPathRoot(source),Path.GetPathRoot(target),StringComparison.OrdinalIgnoreCase),
                    KeepSourceRoot=keepRoot,DetachSource=extended&&from is not null&&(!monitor||!sourceMonitored),
                    MonitorDestination=monitor,SourceWasMonitored=sourceMonitored,TargetWasMonitored=targetMonitored,
                    SourceCreationTicks=extended?Directory.GetCreationTimeUtc(source).Ticks:null,
                    TargetIsNetwork=classifiedTarget.IsNetwork};
                if(FolderExclusionRules.IsAtOrBelow(request.CanonicalTarget!,request.CanonicalSource!))
                    throw new IOException("Destination resolves to the same source subtree.");
                // Alias collisions must fail before touching physical data.
                if(extended&&(CanonicalMoveCollision(request.CanonicalTarget!,keepRoot)||
                    from is null&&CanonicalMoveCollision(request.CanonicalSource!,false)))
                    throw new IOException("Folder transfer canonical path is already catalogued.");
                PersistWriteRecipe(key,request);
                rename.PrepareDirectoryRename(key,source,target,request.CanonicalSource!,request.CanonicalTarget!);
                receipt=rename.PendingRenames().Single(row=>row.Id==key);
            }
            if(request.FromRoot!=(from?.Id??0)||
               (request.ToRoot!=(to?.Id??0)&&
                   !(extended&&request.RegistrationStarted&&to is not null&&
                     (request.RegisteredTargetId==to.Id||string.Equals(to.LocalPath,target,StringComparison.OrdinalIgnoreCase))))||
               request.CanonicalSource!=receipt.CanonicalSource||request.CanonicalTarget!=receipt.CanonicalTarget||
               extended&&(request.SourceWasMonitored!=Effective(from,source)||
                   !request.RegistrationStarted&&request.TargetWasMonitored!=Effective(to,target)))
                throw new IOException("Folder transfer ownership changed after preparation.");
            void EnsureDestinationMonitoring()
            {
                if(request.MonitorDestination&&!request.KeepSourceRoot&&!Effective(to,target))
                {
                    request=request with {RegistrationStarted=true};PersistWriteRecipe(key,request);
                    var registration=new FolderManagerSelectionService(_database).EnsureMonitoredFolder(target,token,key);
                    to=FolderExclusionRules.FindOwner(target,_folderRepository.GetAll());
                    if(!Effective(to,target))throw new IOException("Destination monitoring registration failed.");
                    var generation=_folderRepository.GetSourceState(to!.CanonicalPath);
                    request=request with {RegisteredTargetId=to.Id,
                        RegisteredTargetGeneration=generation?.Generation,
                        AcknowledgeRegistrationImport=registration.CreatedRoot||registration.AcknowledgeTargetedPending};
                    PersistWriteRecipe(key,request);
                }
            }
            if(!receipt.CatalogApplied)
            {
                if(request.CrossVolume)
                {
                    if(request.PerFileMove)
                    {
                        if(!request.CopyPublished)
                        {
                            if(request.SourceCreationTicks is long creation&&
                                Directory.GetCreationTimeUtc(source).Ticks!=creation)
                                throw new IOException("Move source was replaced.");
                            FolderTreeCopyService.PrepareProgressiveTarget(source,target,key,request.Prepared,token);
                            if(!request.Prepared)
                            {
                                request=request with {Prepared=true};PersistWriteRecipe(key,request);
                            }
                            if(request.Entries is null)
                            {
                                request=request with {Entries=FolderTreeCopyService.PlanProgressiveCopy(source,key,token,package.YieldAtCheckpoint)};
                                PersistWriteRecipe(key,request);
                            }
                            EnsureDestinationMonitoring();
                            var owner=request.KeepSourceRoot||!request.MonitorDestination?null:to;
                            long ownerId=owner?.Id??0;
                            if(request.MoveOwnerId is long existing&&existing!=ownerId)
                                throw new IOException("Move target monitoring changed.");
                            if(request.MoveOwnerId is null)
                            {
                                request=request with {MoveOwnerId=ownerId};PersistWriteRecipe(key,request);
                            }
                            if(owner is not null)
                            {
                                if(!string.Equals(owner.LocalPath,target,StringComparison.OrdinalIgnoreCase))
                                    _folderRepository.RegisterCreatedDirectory(owner.Id,target);
                                if(request.RegistrationStarted)
                                {
                                    var snapshot=ReadFolderTreeConfigurationSnapshot();
                                    if(!Dispatcher.HasShutdownStarted)
                                        _=Dispatcher.BeginInvoke(new Action(()=>
                                        {
                                            if(_shutdownStarted)return;
                                            _dropTargetProjection=snapshot;
                                            _dragTargetValidity.Clear();
                                            RefreshFolderTree(preserveGalleryAnchor:true);
                                        }),DispatcherPriority.Normal);
                                }
                                else PublishCopiedFolderRoot(target);
                            }
                            else PublishPhysicalCopyRoot(target);
                            var completed=ReadCompletedProgressiveEntries(key,source,target,request.Entries,ownerId,token);
                            int moved=completed.Count(ordinal=>!request.Entries[ordinal].Directory&&
                                !FolderTreeCopyService.IsThumbnailCache(request.Entries[ordinal])),total=MoveTotal();
                            _scheduler.ReportProgress(key,"Ordner verschieben",moved,total,target);
                            var tier=_activeBrowseTier;
                            var excluded=from is null?Array.Empty<string>():_folderRepository.GetExcludedPaths(from.Id);
                            var included=from is null?Array.Empty<string>():_folderRepository.GetIncludedPaths(from.Id);
                            var targetExcluded=owner is null?Array.Empty<string>():_folderRepository.GetExcludedPaths(owner.Id);
                            var targetIncluded=owner is null?Array.Empty<string>():_folderRepository.GetIncludedPaths(owner.Id);
                            for(int ordinal=0;ordinal<request.Entries.Length;ordinal++)
                            {
                                package.YieldAtCheckpoint();
                                token.ThrowIfCancellationRequested();
                                var entry=request.Entries[ordinal];
                                if(FolderTreeCopyService.IsThumbnailCache(entry)||completed.Contains(ordinal))continue;
                                bool scanUncatalogued=(!request.SourceWasMonitored||
                                    !FolderExclusionRules.IsExcluded(Path.Combine(source,entry.RelativePath),excluded,included))&&
                                    !FolderExclusionRules.IsExcluded(Path.Combine(target,entry.RelativePath),targetExcluded,targetIncluded);
                                var item=MaterializeProgressiveMoveEntry(key,ordinal,source,target,entry,owner,
                                    request.DetachSource,tier,scanUncatalogued);
                                if(!entry.Directory)
                                    _scheduler.ReportProgress(key,"Ordner verschieben",++moved,total,item.Destination);
                            }
                            request=request with {CopyPublished=true,InPlaceCacheCleanup=true};
                            PersistWriteRecipe(key,request);
                        }
                        FolderTreeCopyService.FinishProgressiveTarget(target,key);
                    }
                    else if(extended)
                    {
                        // Same directly published, individually journalled
                        // physical copy as an ordinary folder copy. The
                        // catalog stays at the source until quarantine.
                        if(!request.CopyPublished)
                        {
                            if(request.SourceCreationTicks is long originalCreation&&
                                Directory.GetCreationTimeUtc(source).Ticks!=originalCreation)
                                throw new IOException("Move source was replaced.");
                            FolderTreeCopyService.PrepareProgressiveTarget(source,target,key,request.Prepared,token);
                            if(!request.Prepared)
                            {
                                request=request with {Prepared=true};PersistWriteRecipe(key,request);
                            }
                            if(request.Entries is null)
                            {
                                request=request with {Entries=FolderTreeCopyService.PlanProgressiveCopy(source,key,token,package.YieldAtCheckpoint)};
                                PersistWriteRecipe(key,request);
                            }
                            var completed=ReadCompletedProgressiveEntries(key,source,target,request.Entries,request.ToRoot??0,token);
                            int copied=completed.Count(ordinal=>!request.Entries[ordinal].Directory&&
                                !FolderTreeCopyService.IsThumbnailCache(request.Entries[ordinal])),total=MoveTotal();
                            _scheduler.ReportProgress(key,"Ordner verschieben",copied,total,target);
                            for(int ordinal=0;ordinal<request.Entries.Length;ordinal++)
                            {
                                package.YieldAtCheckpoint();
                                token.ThrowIfCancellationRequested();
                                var entry=request.Entries[ordinal];
                                // A pre-upgrade manifest can already contain the cache.
                                // Retain every original ordinal; never replay a cache copy.
                                if(FolderTreeCopyService.IsThumbnailCache(entry)||completed.Contains(ordinal))continue;
                                var item=MaterializeProgressiveEntry(key,ordinal,source,target,entry,request.ToRoot??0,token);
                                // Here "indexed" means the durable physical
                                // child is complete; catalog rebase is atomic
                                // for the whole tree in the following phase.
                                if(item.Phase!="indexed")
                                    _durableGalleryTransfers.Advance(key,ordinal,"materialized","indexed");
                                if(!entry.Directory)
                                    _scheduler.ReportProgress(key,"Ordner verschieben",++copied,total,item.Destination);
                            }
                            package.YieldAtCheckpoint();
                            request=request with {CopyPublished=true};PersistWriteRecipe(key,request);
                        }
                        FolderTreeCopyService.FinishProgressiveTarget(target,key);
                    }
                    else if(!request.CopyPublished)
                    {
                        FolderTreeCopyService.Materialize(source,target,key,false,()=>
                        {
                            request=request with {CopyPublished=true};PersistWriteRecipe(key,request);
                        },token);
                    }
                    // Replay finalizes the stage marker if publication was
                    // persisted immediately before a process interruption.
                    if(!extended)FolderTreeCopyService.Materialize(source,target,key,true,()=>{},token);
                    if(!request.InPlaceCacheCleanup&&SourceFilePresence.Probe(source)==FilePresence.Present&&
                       SourceFilePresence.Probe(quarantine)==FilePresence.ConfirmedMissing)
                    {
                        if(request.SourceCreationTicks is long originalCreation&&
                            Directory.GetCreationTimeUtc(source).Ticks!=originalCreation)
                            throw new IOException("Move source was replaced.");
                        bool hasCache=FolderTreeCopyService.VerifyTreesIgnoringThumbnailCache(source,target,token,
                            MovePhase("Ordner verschieben – Kopie prüfen",target));
                        token.ThrowIfCancellationRequested();
                        try { Directory.Move(source,quarantine); }
                        catch(Exception ex) when(hasCache&&request.SourceCreationTicks.HasValue&&
                            (SourceAvailabilityGate.IsTemporaryFileLock(ex)||ex is UnauthorizedAccessException||
                             ex is IOException&&(uint)ex.HResult==0x80070005u))
                        {
                            // A directory rename can be denied while Explorer
                            // holds a cache. Do not infer success from the error.
                            // The verified copy plus durable intent authorize
                            // per-file source cleanup at the original location.
                            if(SourceFilePresence.Probe(source)!=FilePresence.Present||
                                SourceFilePresence.Probe(quarantine)!=FilePresence.ConfirmedMissing||
                                SourceFilePresence.Probe(target)!=FilePresence.Present)
                                throw;
                            FolderTreeCopyService.VerifyTreesIgnoringThumbnailCache(source,target,token,
                            MovePhase("Ordner verschieben – Kopie prüfen",target));
                            request=request with {InPlaceCacheCleanup=true};PersistWriteRecipe(key,request);
                        }
                    }
                    if(request.InPlaceCacheCleanup)
                    {
                        if(SourceFilePresence.Probe(target)!=FilePresence.Present||
                            SourceFilePresence.Probe(quarantine)!=FilePresence.ConfirmedMissing)
                            throw new IOException("Cannot verify move destination.");
                        var presence=SourceFilePresence.Probe(source);
                        if(presence==FilePresence.Unknown)
                            throw new DurablePackageRetryException("Move source is temporarily unavailable.");
                        if(presence==FilePresence.Present)
                        {
                            if(Directory.GetCreationTimeUtc(source).Ticks!=request.SourceCreationTicks)
                                throw new IOException("Move source was replaced.");
                            var remainder=FolderTreeCopyService.RemoveVerifiedSourceIgnoringThumbnailCache(source,target,token,
                                request.PerFileMove?null:MovePhase("Ordner verschieben – Quelle entfernen",source,countKnown:false),
                                filesAlreadyMoved:request.PerFileMove);
                            request=request with {CacheCleanup=remainder};PersistWriteRecipe(key,request);
                        }
                    }
                    else
                    {
                        if(SourceFilePresence.Probe(source)!=FilePresence.ConfirmedMissing||
                           SourceFilePresence.Probe(quarantine)!=FilePresence.Present||
                           SourceFilePresence.Probe(target)!=FilePresence.Present)
                            throw new IOException("Cannot verify the quarantined source and destination.");
                        if(request.SourceCreationTicks is long quarantineCreation&&Directory.GetCreationTimeUtc(quarantine).Ticks!=quarantineCreation)
                            throw new IOException("Quarantined directory identity cannot be verified.");
                        // Revalidate after the atomic source rename. Never
                        // remove the target if the ordinary files differ.
                        try { FolderTreeCopyService.VerifyTreesIgnoringThumbnailCache(quarantine,target,token,
                            MovePhase("Ordner verschieben – Quelle prüfen",target)); }
                        catch
                        {
                            if(SourceFilePresence.Probe(source)==FilePresence.ConfirmedMissing&&
                               SourceFilePresence.Probe(quarantine)==FilePresence.Present)
                                Directory.Move(quarantine,source);
                            throw;
                        }
                    }
                }
                else
                {
                    if(SourceFilePresence.Probe(source)==FilePresence.Present&&
                       SourceFilePresence.Probe(target)==FilePresence.ConfirmedMissing)
                    {
                        token.ThrowIfCancellationRequested();
                        if(request.SourceCreationTicks is long sourceCreation&&Directory.GetCreationTimeUtc(source).Ticks!=sourceCreation)
                            throw new IOException("Move source was replaced.");
                        FolderTreeCopyService.RejectLinkedAncestors(source);
                        FolderTreeCopyService.RejectLinkedAncestors(Path.GetDirectoryName(target)!);
                        Directory.Move(source,target);
                    }
                    if(SourceFilePresence.Probe(source)!=FilePresence.ConfirmedMissing||
                       SourceFilePresence.Probe(target)!=FilePresence.Present||!Directory.Exists(target))
                        throw new IOException("Cannot verify the physical folder move.");
                    if(request.SourceCreationTicks is long targetCreation&&Directory.GetCreationTimeUtc(target).Ticks!=targetCreation)
                        throw new IOException("Moved directory identity cannot be verified.");
                }
                // No token check between the final verified state and its
                // catalog commit. Recovery retains the same primary keys.
                if(!extended)
                    rename.RebaseDirectory(source,target,receipt.CanonicalSource,receipt.CanonicalTarget,key,to!.Id);
                else
                {
                    EnsureDestinationMonitoring();
                    if(request.DetachSource&&from is not null)
                    {
                        var removal=new CatalogRemovalService(_database);
                        if(string.Equals(FolderExclusionRules.Normalize(from.LocalPath),source,StringComparison.OrdinalIgnoreCase))
                            removal.DetachMonitoredFolder(from.Id,key,source);
                        else removal.DetachPhysicallyDeletedDirectory(from.Id,source,CancellationToken.None,key);
                    }
                    else if(from is null)
                        rename.MarkPhysicalOnlyMoveApplied(key,source);
                    else
                        rename.RebaseDirectory(source,target,receipt.CanonicalSource,receipt.CanonicalTarget,key,
                            request.KeepSourceRoot?from.Id:to?.Id,request.KeepSourceRoot?request.TargetIsNetwork:null,
                            progressive:request.PerFileMove&&!request.KeepSourceRoot);
                }
            }
            _scheduler.ReportProgress(key,"Ordner verschieben",MoveProgress(request.AutoMonitorTarget.HasValue?2:1),MoveTotal(),target);
            return Task.CompletedTask;
        });
        package.AddStep(token=>
        {
            token.ThrowIfCancellationRequested();
            var receipt=rename.PendingRenames().FirstOrDefault(row=>row.Id==key);
            if(receipt is null)return Task.CompletedTask; // finalized before last cursor commit
            if(!receipt.CatalogApplied)throw new IOException("Folder catalog move is incomplete.");
            if(request.CrossVolume&&!request.InPlaceCacheCleanup)
            {
                var presence=SourceFilePresence.Probe(quarantine);
                if(presence==FilePresence.Unknown)
                    throw new DurablePackageRetryException("Quarantined source is not reachable.");
                if(presence==FilePresence.Present)
                {
                    if(request.SourceCreationTicks is long creation&&Directory.GetCreationTimeUtc(quarantine).Ticks!=creation)
                        throw new IOException("Quarantined directory identity cannot be verified.");
                    var remainder=FolderTreeCopyService.RemoveVerifiedSourceIgnoringThumbnailCache(quarantine,target,token,
                        MovePhase("Ordner verschieben – Quelle entfernen",target,countKnown:false));
                    request=request with {CacheCleanup=remainder};PersistWriteRecipe(key,request);
                }
            }
            new UndoHistoryService(UndoOptions.Load()).RebaseSourcePaths(source,target,subtree:true);
            Dispatcher.Invoke(()=>RebaseRenamedTreePreferences(source,target,receipt.CanonicalSource,receipt.CanonicalTarget));
            rename.CompleteDirectoryRename(key);
            _scheduler.ReportProgress(key,"Ordner verschieben",MoveProgress(request.AutoMonitorTarget.HasValue?1:0),MoveTotal(),target);
            return Task.CompletedTask;
        });
        // A newly monitored physical-only source has no reusable catalog
        // IDs. Reconcile only the actual destination, within this identity.
        package.AddStep(async token=>
        {
            if(request.AutoMonitorTarget.HasValue&&request.MonitorDestination)
            {
                var owner=FolderExclusionRules.FindOwner(target,_folderRepository.GetAll());
                if(owner is null)throw new IOException("Move target monitoring disappeared.");
                if(!string.Equals(FolderExclusionRules.Normalize(owner.LocalPath),target,StringComparison.OrdinalIgnoreCase))
                    _folderRepository.RegisterCreatedDirectory(owner.Id,target);
                if(request.SourceWasMonitored&&!request.RegistrationStarted)
                {
                    _scheduler.ReportProgress(key,"Ordner verschieben",MoveTotal(),MoveTotal(),target);
                    return;
                }
                var generation=_folderRepository.GetSourceState(owner.CanonicalPath);
                bool acknowledge=request.AcknowledgeRegistrationImport&&request.RegisteredTargetId==owner.Id&&
                    generation is {DesiredPresent:true}&&generation.Value.Generation==request.RegisteredTargetGeneration;
                using var scan=new CompleteFolderScanStep(this,target,null,expectedMonitoredFolderId:owner.Id,
                    acknowledgeTargetedPending:acknowledge,durableScanKey:key);
                await scan.ExecuteAsync(token);
                if(scan.Result is {Failed:>0})throw new IOException("Move target reconciliation failed.");
            }
            _scheduler.ReportProgress(key,"Ordner verschieben",MoveTotal(),MoveTotal(),target);
        });
        AddFolderMutationPublication(package, key, source, target);
        // Keep the original move identity and existing durable retry timer.
        // This step runs only after catalog and gallery publication; a held
        // cache releases the scheduler instead of waiting for Explorer.
        package.AddStep(token=>
        {
            if(request.CacheCleanup is not {Length:>0} remainder)return Task.CompletedTask;
            var pending=FolderTreeCopyService.RetryThumbnailCacheCleanup(remainder,token);
            request=request with {CacheCleanup=pending};PersistWriteRecipe(key,request);
            if(pending.Length>0)
                throw new DurablePackageRetryException("Thumbs.db: Quellordnerbereinigung wird erneut versucht.");
            return Task.CompletedTask;
        });
        return package;
    }

    // Keep V1 for existing atomic-staging recipes. New copies use the same
    // scheduler and existing transfer receipts, with a fixed manifest.
    private sealed record ProgressiveFolderCopyRecipe(string Source,string Target,
        bool Started=false,bool Prepared=false,bool Published=false,long? OwnerId=null,
        FolderTreeCopyService.CopyEntry[]? Entries=null,
        bool? AutoMonitorTarget=null,bool RegistrationCompleted=false,
        bool? AcknowledgeRegistrationImport=null,long? RegisteredOwnerId=null,long? RegisteredGeneration=null,
        int[]? DecodeFailures=null);

    private SchedulerTaskPackage BuildProgressiveFolderCopyPackage(string key,string payload)
    {
        var request=JsonSerializer.Deserialize<ProgressiveFolderCopyRecipe>(payload)
            ??throw new InvalidDataException("Invalid progressive folder copy recipe.");
        var package=new SchedulerTaskPackage(key);
        var journal=_durableGalleryTransfers;
        // Zero is a durable receipt identity for a physical-only copy.
        // Existing started recipes retain their positive monitored-root ID.
        MonitoredFolder? Owner(bool allowLegacyRepair=false,CancellationToken token=default)
        {
            var parent=Path.GetDirectoryName(request.Target)??throw new IOException("Invalid folder destination.");
            if(!FolderTreeCopyService.CanCopyToParent(request.Source,parent)||
                !string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(request.Source)),
                    Path.GetFileName(request.Target),StringComparison.OrdinalIgnoreCase))
                throw new IOException("Invalid folder destination.");
            if(!Directory.Exists(parent))
                throw new DurablePackageRetryException("Destination directory is not reachable: "+parent);
            if(!request.Started)
                return ResolveFolderTargetOwner(request.Target,null,allowLegacyRepair,token,allowUnmonitored:true);
            // OwnerId belongs to the receipt identity, not mutable monitoring.
            // Re-read present registration independently; the owned marker
            // remains mandatory before writing anything.
            if(request.OwnerId is null)throw new InvalidDataException("Copy receipt owner missing.");
            var current=FolderExclusionRules.FindOwner(request.Target,_folderRepository.GetAll());
            return current is not null&&!FolderExclusionRules.IsExcluded(request.Target,
                _folderRepository.GetExcludedPaths(current.Id),_folderRepository.GetIncludedPaths(current.Id))
                ?current:null;
        }

        package.AddStep(token=>
        {
            token.ThrowIfCancellationRequested();
            _scheduler.ReportProgress(key,"Ordner kopieren",0,0,request.Target);
            var preparationClock=System.Diagnostics.Stopwatch.StartNew();
            long lastPreparationMs=0;
            void Measure(string phase)
            {
                var now=preparationClock.ElapsedMilliseconds;
                PCasaDiagnostics.WriteMessage("Folder.CopyPreparationTiming",
                    $"Key={key}; Phase={phase}; ElapsedMs={now-lastPreparationMs}; TotalMs={now}");
                lastPreparationMs=now;
            }
            var owner=Owner(allowLegacyRepair:!request.Started,token:token);
            using var ownRoot=OriginalFileMutationReceipts.Begin(request.Target);
            Measure("Owner");
            if(!request.Started)
            {
                var presence=SourceFilePresence.Probe(request.Target);
                Measure("TargetPresence");
                if(presence==FilePresence.Unknown)
                    throw new DurablePackageRetryException("Destination not reachable: "+request.Target);
                if(presence==FilePresence.Present)
                    throw new IOException("Destination already exists: "+request.Target);
                if(FolderCatalogTargetExists(request.Target,ignoreExclusionRules:owner is null))
                    throw new IOException(UiLanguage.T("Der Zielordner existiert bereits."));
                Measure("CatalogCollision");
                // Null retains the contract of an Alpha.172 or earlier recipe.
                var autoMonitor=request.AutoMonitorTarget;
                if(autoMonitor==true&&IsRemovableFolderTarget(request.Target))autoMonitor=false;
                request=request with {Started=true,OwnerId=owner?.Id??0,AutoMonitorTarget=autoMonitor};
                PersistWriteRecipe(key,request);
            }
            Measure("InitialJournal");
            FolderTreeCopyService.PrepareProgressiveTarget(request.Source,request.Target,key,request.Prepared,token);
            Measure("PhysicalTarget");
            if(!request.Prepared)
            {
                request=request with {Prepared=true};
                PersistWriteRecipe(key,request);
            }
            // The owned physical target must exist before registering it.
            // A persisted original receipt OwnerId never changes. A copied
            // target added to monitoring is independent of that receipt.
            if(request.AutoMonitorTarget==true&&!request.RegistrationCompleted)
            {
                if(request.AcknowledgeRegistrationImport is null)
                {
                    var covering=FolderExclusionRules.FindOwner(request.Target,_folderRepository.GetAll());
                    bool acknowledge=owner is null&&(covering is null||
                        !_folderRepository.GetPendingInitialScans().Any(root=>root.Id==covering.Id));
                    request=request with {AcknowledgeRegistrationImport=acknowledge};
                    PersistWriteRecipe(key,request);
                }
                if(owner is null)
                {
                    new FolderManagerSelectionService(_database).EnsureMonitoredFolder(request.Target,token);
                    owner=Owner()??throw new IOException("Copy target monitoring registration failed: "+request.Target);
                }
                var generation=_folderRepository.GetSourceState(owner.CanonicalPath);
                if(generation is not {DesiredPresent:true})
                    throw new IOException("Copy target monitoring source missing: "+request.Target);
                request=request with {RegistrationCompleted=true,RegisteredOwnerId=owner.Id,
                    RegisteredGeneration=generation.Value.Generation};
                PersistWriteRecipe(key,request);
                var snapshot=ReadFolderTreeConfigurationSnapshot();
                if(!Dispatcher.HasShutdownStarted)
                    _=Dispatcher.BeginInvoke(new Action(()=>
                    {
                        if(_shutdownStarted)return;
                        _dropTargetProjection=snapshot;
                        _dragTargetValidity.Clear();
                        RefreshFolderTree(preserveGalleryAnchor:true);
                    }),DispatcherPriority.Normal);
            }
            Measure("MonitoringRegistration");
            if(owner is not null&&!string.Equals(FolderExclusionRules.Normalize(owner.LocalPath),
                FolderExclusionRules.Normalize(request.Target),StringComparison.OrdinalIgnoreCase))
            {
                _folderRepository.RegisterCreatedDirectory(owner.Id,request.Target);
                PublishCopiedFolderRoot(request.Target);
            }
            else if(owner is null)PublishPhysicalCopyRoot(request.Target);
            if(request.Entries is null)
            {
                var entries=FolderTreeCopyService.PlanProgressiveCopy(request.Source,key,token,package.YieldAtCheckpoint);
                request=request with {Entries=entries};
                PersistWriteRecipe(key,request);
            }
            Measure("ManifestAndProjection");
            var createdRoot=new DirectoryInfo(request.Target);
            ownRoot.ConfirmDirectory(createdRoot.CreationTimeUtc.Ticks,createdRoot.LastWriteTimeUtc.Ticks);
            _scheduler.ReportProgress(key,"Ordner kopieren",0,request.Entries.Count(entry=>!entry.Directory&&!FolderTreeCopyService.IsThumbnailCache(entry)),request.Target);
            return Task.CompletedTask;
        });

        package.AddStep(token=>
        {
            token.ThrowIfCancellationRequested();
            if(request.Published)
            {
                FolderTreeCopyService.FinishProgressiveTarget(request.Target,key);
                return Task.CompletedTask;
            }
            _=Owner();
            FolderTreeCopyService.VerifyProgressiveTarget(request.Target,key,false);
            var receiptOwner=request.OwnerId??throw new InvalidDataException("Copy receipt owner missing.");
            var entries=request.Entries??throw new InvalidDataException("Folder copy manifest missing.");
            var total=entries.Count(entry=>!entry.Directory&&!FolderTreeCopyService.IsThumbnailCache(entry));
            // Catalog changes run at a scheduler boundary. Re-read the
            // projection on each execution/resume, not once per copied file.
            var currentRoots=_folderRepository.GetAll();
            var currentRules=new Dictionary<long,(IReadOnlyCollection<string> Excluded,IReadOnlyCollection<string> Included)>();
            bool Catalogues(MonitoredFolder owner,string path)
            {
                if(!currentRules.TryGetValue(owner.Id,out var rules))
                    currentRules[owner.Id]=rules=(_folderRepository.GetExcludedPaths(owner.Id),_folderRepository.GetIncludedPaths(owner.Id));
                return !FolderExclusionRules.IsExcluded(path,rules.Excluded,rules.Included);
            }
            var completed=ReadCompletedProgressiveEntries(key,request.Source,request.Target,entries,receiptOwner,token);
            int copied=completed.Count(ordinal=>!entries[ordinal].Directory&&!FolderTreeCopyService.IsThumbnailCache(entries[ordinal]));
            _scheduler.ReportProgress(key,"Ordner kopieren",copied,total,request.Target);
            var verificationFailures=new List<string>();
            for(int ordinal=0;ordinal<entries.Length;ordinal++)
            {
                package.YieldAtCheckpoint();
                token.ThrowIfCancellationRequested();
                var entry=entries[ordinal];
                if(FolderTreeCopyService.IsThumbnailCache(entry)||completed.Contains(ordinal))continue;
                if(!entry.Directory)
                    _scheduler.ReportProgress(key,"Ordner kopieren",copied,total,Path.Combine(request.Source,entry.RelativePath));
                var targetPath=Path.Combine(request.Target,entry.RelativePath);
                using var ownWrite=OriginalFileMutationReceipts.Begin(targetPath);
                GalleryTransferReceipt receipt;
                try
                {
                    receipt=MaterializeProgressiveEntry(key,ordinal,request.Source,request.Target,entry,receiptOwner,CancellationToken.None);
                }
                catch(FolderTreeCopyService.VerificationException ex) when(!entry.Directory)
                {
                    // Independent files may proceed; this receipt stays executing
                    // and will be tried again under the SAME durable job identity.
                    verificationFailures.Add(entry.RelativePath);
                    PCasaDiagnostics.WriteMessage("Folder.CopyVerificationFailed",$"Key={key}; {ex.Message}");
                    continue;
                }
                var destination=receipt.Destination;
                if(receipt.Phase=="indexed")
                {
                    if(!entry.Directory)copied++;
                    continue;
                }

                // The original receipt owner remains immutable; current
                // catalog ownership alone decides whether to index the file.
                var owner=!entry.Directory&&CatalogMediaFormats.IsSupported(destination)
                    ?FolderExclusionRules.FindOwner(destination,currentRoots):null;
                if(owner is not null&&Catalogues(owner,destination))
                {
                    var scanResult=ScanTransferredFile(owner,destination,CancellationToken.None);
                    if(scanResult.HasUncataloguedFailures||CatalogImageIdAtPath(destination) is not long imageId)
                        throw new IOException("Copy catalog reconciliation failed: "+destination);
                    if(scanResult.CataloguedDecodeFailures>0||
                        (scanResult.Unchanged>0&&HasTransferredImportError(destination)))
                    {
                        if(request.DecodeFailures?.Contains(ordinal)!=true)
                        {
                            request=request with {DecodeFailures=(request.DecodeFailures??Array.Empty<int>()).Append(ordinal).ToArray()};
                            PersistWriteRecipe(key,request);
                        }
                        PCasaDiagnostics.WriteMessage("Folder.CopyDecodeFailure",destination);
                    }
                    if(_imageCatalog.GetImagePhotoFolderId(imageId) is long photoFolderId)
                    {
                        // A folder copy inserts photos without removing anything
                        // from the user's current view. Use the same admission
                        // gate as scanner insertions BEFORE reading/publishing
                        // a full gallery projection. Tree counters remain live.
                        OnCatalogImageIndexed(
                            FolderScanner.ResolveCanonicalFullPath(owner,destination),photoFolderId);
                    }
                }
                journal.Advance(key,ordinal,"materialized","indexed");
                if(!entry.Directory)
                {
                    var confirmed=new FileInfo(destination);
                    ownWrite.Confirm(confirmed.Length,confirmed.LastWriteTimeUtc.Ticks);
                    _scheduler.ReportProgress(key,"Ordner kopieren",++copied,total,destination);
                }
                else
                {
                    var createdDirectory=new DirectoryInfo(destination);
                    ownWrite.ConfirmDirectory(createdDirectory.CreationTimeUtc.Ticks,createdDirectory.LastWriteTimeUtc.Ticks);
                }
            }
            package.YieldAtCheckpoint();
            token.ThrowIfCancellationRequested();
            if(verificationFailures.Count>0)
                throw new IOException(UiLanguage.Format(
                    "Kopiert: {0}/{1}. Nicht verifizierte Dateien: {2}. Erneut versuchen im Taskmanager.",
                    copied,total,verificationFailures.Count)+"\n"+string.Join("\n",verificationFailures));
            request=request with {Published=true};
            PersistWriteRecipe(key,request);
            FolderTreeCopyService.FinishProgressiveTarget(request.Target,key);
            return Task.CompletedTask;
        });

        // All verified images were already catalogued. Reconcile the local
        // directory inventory once, without resetting the file-copy counter.
        CompleteFolderScanStep? scan=null;
        long? scanOwner=null;
        package.AddStep(async token=>
        {
            var owner=Owner();
            if(owner is null){scan?.Dispose();scan=null;return;}
            if(scan is null||scanOwner!=owner.Id||scan.SourceChanged)
            {
                var generation=_folderRepository.GetSourceState(owner.CanonicalPath);
                bool acknowledge=request.AcknowledgeRegistrationImport==true&&request.RegisteredOwnerId==owner.Id&&
                    generation is {DesiredPresent:true}&&generation.Value.Generation==request.RegisteredGeneration;
                scan?.Dispose();scan=new CompleteFolderScanStep(this,request.Target,null,expectedMonitoredFolderId:owner.Id,
                    acknowledgeTargetedPending:acknowledge,durableScanKey:key);
                scanOwner=owner.Id;
            }
            var total=request.Entries?.Count(entry=>!entry.Directory)??0;
            _scheduler.ReportProgress(key,"Ordner aktualisieren",total,total,request.Target);
            try
            {
                await scan.ExecuteAsync(token);
                if(scan.Result is {HasUncataloguedFailures:true})throw new IOException("Copy catalog reconciliation failed: "+request.Target);
            }
            finally{if(!token.IsCancellationRequested){scan.Dispose();scan=null;}}
        });
        return package;
    }

    // Read the same durable receipts in bulk and validate their immutable
    // paths/owner before trusting them. No physical I/O or replay of indexed
    // children is needed for either ordinary copy or cross-volume move.
    private HashSet<int> ReadCompletedProgressiveEntries(string key,string source,string target,
        FolderTreeCopyService.CopyEntry[] entries,long owner,CancellationToken token)
    {
        var indexed=_durableGalleryTransfers.ReadIndexed(key);
        foreach(var (ordinal,receipt) in indexed)
        {
            token.ThrowIfCancellationRequested();
            if(ordinal<0||ordinal>=entries.Length)
                throw new InvalidDataException("Invalid folder copy checkpoint ordinal.");
            MaterializeProgressiveEntry(key,ordinal,source,target,entries[ordinal],owner,token,receipt);
        }
        return indexed.Keys.ToHashSet();
    }

    // A single manifest-entry executor owns both ordinary folder copies
    // and the copy phase of cross-volume folder moves.
    private GalleryTransferReceipt MaterializeProgressiveEntry(string key,int ordinal,string sourceRoot,string targetRoot,
        FolderTreeCopyService.CopyEntry entry,long receiptOwner,CancellationToken token,GalleryTransferReceipt? knownReceipt=null)
    {
        var journal=_durableGalleryTransfers;
        var (source,destination)=ProgressiveEntryPaths(sourceRoot,targetRoot,entry);
        var receipt=knownReceipt??journal.Get(key,ordinal)??journal.Prepare(key,ordinal,
            new GalleryTransferReceipt(source,destination,false,false,receiptOwner,null,null,null,"planned"));
        if(receipt.TargetRootId!=receiptOwner||
            !string.Equals(receipt.Source,source,StringComparison.OrdinalIgnoreCase)||
            !string.Equals(receipt.Destination,destination,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Folder copy checkpoint identity changed.");
        if(receipt.Phase=="indexed")return receipt;
        if(receipt.Phase is "planned" or "executing")
        {
            using var guard=SourceFileLocks.EnterPair(source,destination,token);
            var before=SourceFilePresence.Probe(destination);
            if(before==FilePresence.Unknown)
                throw new DurablePackageRetryException("Destination not reachable: "+destination);
            if(receipt.Phase=="planned")
            {
                if(before!=FilePresence.ConfirmedMissing)
                    throw new IOException("Destination already exists: "+destination);
                journal.Advance(key,ordinal,"planned","executing");
            }
            if(entry.Directory)
            {
                FolderTreeCopyService.RejectLinkedAncestors(source);
                FolderTreeCopyService.RejectLinkedAncestors(Path.GetDirectoryName(destination)!);
                if(before==FilePresence.ConfirmedMissing)Directory.CreateDirectory(destination);
                else FolderTreeCopyService.RejectLinkedAncestors(destination);
                if(!Directory.Exists(destination))throw new IOException("Destination is not a directory: "+destination);
            }
            else if(before==FilePresence.Present)
            {
                // Only acknowledge the exact published bytes on replay.
                if(!FilesHaveEqualContent(source,destination,token))
                    throw new IOException("Ambiguous copy destination: "+destination);
            }
            else
            {
                FolderTreeCopyService.RejectLinkedAncestors(Path.GetDirectoryName(source)!);
                FolderTreeCopyService.RejectLinkedAncestors(Path.GetDirectoryName(destination)!);
                FolderTreeCopyService.PublishVerifiedFile(source,destination,
                    TransferStagePath(key,ordinal,destination),key,token);
            }
            journal.Advance(key,ordinal,"executing","materialized");
            receipt=receipt with {Phase="materialized"};
        }
        else if(receipt.Phase!="materialized")
            throw new InvalidDataException("Unexpected folder copy checkpoint: "+receipt.Phase);
        return receipt;
    }

    private static (string Source,string Destination) ProgressiveEntryPaths(string sourceRoot,string targetRoot,
        FolderTreeCopyService.CopyEntry entry)
    {
        var source=Path.GetFullPath(Path.Combine(sourceRoot,entry.RelativePath));
        var destination=Path.GetFullPath(Path.Combine(targetRoot,entry.RelativePath));
        if(Path.IsPathRooted(entry.RelativePath)||
            !FolderExclusionRules.IsAtOrBelow(source,sourceRoot)||
            !FolderExclusionRules.IsAtOrBelow(destination,targetRoot)||
            string.Equals(source,sourceRoot,StringComparison.OrdinalIgnoreCase)||
            string.Equals(destination,targetRoot,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid folder copy manifest entry.");
        return (source,destination);
    }

    private GalleryTransferReceipt MaterializeProgressiveMoveEntry(string key,int ordinal,string sourceRoot,
        string targetRoot,FolderTreeCopyService.CopyEntry entry,MonitoredFolder? owner,bool detachSource,
        int? tier,bool scanUncatalogued)
    {
        var journal=_durableGalleryTransfers;
        var (source,destination)=ProgressiveEntryPaths(sourceRoot,targetRoot,entry);
        var ownerId=owner?.Id??0;
        var token=CancellationToken.None; // once started, finish the file and its catalog checkpoint
        if(entry.Directory)
        {
            var directory=MaterializeProgressiveEntry(key,ordinal,sourceRoot,targetRoot,entry,ownerId,token);
            if(directory.Phase!="indexed")journal.Advance(key,ordinal,"materialized","indexed");
            return directory;
        }
        using var ownTarget=OriginalFileMutationReceipts.Begin(destination);
        using var ownSource=OriginalFileMutationReceipts.Begin(source);
        using var guard=SourceFileLocks.EnterPair(source,destination,token);
        var item=journal.Get(key,ordinal);
        if(item is null)
        {
            var sourceImageId=owner is not null||detachSource?CatalogImageIdAtPath(source):null;
            item=journal.Prepare(key,ordinal,new GalleryTransferReceipt(source,destination,true,false,ownerId,
                sourceImageId,null,owner is not null&&sourceImageId.HasValue?key+":"+ordinal:null,"planned"));
        }
        if(!item.Move||item.TargetRootId!=ownerId||
            !string.Equals(item.Source,source,StringComparison.OrdinalIgnoreCase)||
            !string.Equals(item.Destination,destination,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Folder move checkpoint identity changed.");
        if(item.Phase=="indexed")return item;
        var src=SourceFilePresence.Probe(source);
        var dst=SourceFilePresence.Probe(destination);
        if(src==FilePresence.Unknown||dst==FilePresence.Unknown)
            throw new DurablePackageRetryException("Folder move endpoints are temporarily unavailable.");
        if(item.Phase=="planned")
        {
            if(src!=FilePresence.Present||dst!=FilePresence.ConfirmedMissing||CatalogImageIdAtPath(destination) is not null)
                throw new IOException("Folder move endpoints changed: "+source);
            journal.EnsureRelocationIntent(item);
            journal.Advance(key,ordinal,"planned","executing");
            item=item with {Phase="executing"};
        }
        if(item.Phase=="executing")
        {
            if(dst==FilePresence.ConfirmedMissing&&src==FilePresence.Present)
            {
                FolderTreeCopyService.RejectLinkedAncestors(Path.GetDirectoryName(source)!);
                FolderTreeCopyService.RejectLinkedAncestors(Path.GetDirectoryName(destination)!);
                _=ServerSideFileMover.Move(source,destination,stagingPath:TransferStagePath(key,ordinal,destination),
                    cancellationToken:token,onCopyPublished:()=>journal.Advance(key,ordinal,"executing","materialized"),
                    deferOnSharingViolation:true);
                if(journal.Get(key,ordinal)?.Phase=="executing")
                    journal.Advance(key,ordinal,"executing","materialized");
            }
            else if(dst==FilePresence.Present&&src==FilePresence.ConfirmedMissing)
                journal.Advance(key,ordinal,"executing","materialized");
            else if(dst==FilePresence.Present&&src==FilePresence.Present&&FilesHaveEqualContent(source,destination,token))
                journal.Advance(key,ordinal,"executing","materialized");
            else throw new IOException("Unverified folder move: "+source);
            item=item with {Phase="materialized"};
        }
        if(item.Phase!="materialized"||SourceFilePresence.Probe(destination)!=FilePresence.Present)
            throw new IOException("Move destination not confirmed: "+destination);
        var remaining=SourceFilePresence.Probe(source);
        if(remaining==FilePresence.Unknown)throw new DurablePackageRetryException("Move source is temporarily unavailable.");
        if(remaining==FilePresence.Present)
            FolderTreeCopyService.RemoveVerifiedFileSource(source,destination,token);
        long? previousFolderId=null;
        if(owner is not null&&item.SourceImageId is long imageId)
        {
            var targetId=CatalogImageIdAtPath(destination);
            if(targetId!=imageId)
            {
                if(targetId is not null)throw new IOException("Move catalog destination changed: "+destination);
                previousFolderId=_imageCatalog.GetImagePhotoFolderId(imageId);
                if(!_imageCatalog.RelocateImage(imageId,source,destination,owner,token,item.RelocationId))
                    throw new IOException("Move catalog reconciliation failed: "+destination);
            }
        }
        else if(detachSource&&item.SourceImageId is long oldId&&CatalogImageIdAtPath(source)==oldId)
            new CatalogRemovalService(_database).DetachImage(oldId,source);
        else if(owner is not null&&scanUncatalogued&&CatalogMediaFormats.IsSupported(destination)&&CatalogImageIdAtPath(destination) is null)
        {
            var scan=ScanTransferredFile(owner,destination,token,key);
            if(scan.HasUncataloguedFailures||CatalogImageIdAtPath(destination) is null)
                throw new IOException("Move catalog reconciliation failed: "+destination);
        }
        journal.Advance(key,ordinal,"materialized","indexed");
        var confirmed=new FileInfo(destination);
        ownTarget.Confirm(confirmed.Length,confirmed.LastWriteTimeUtc.Ticks);
        ownSource.ConfirmMissing();
        if(owner is not null&&CatalogImageIdAtPath(destination) is long committedId)
            PublishCommittedGalleryImage(tier,committedId,previousFolderId,null,onlyFocusedFolder:true);
        return item with {Phase="indexed"};
    }

    private bool CanonicalMoveCollision(string canonical,bool includeSourceState)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT EXISTS(
                SELECT 1 FROM images WHERE canonical_path=$path COLLATE NOCASE OR substr(canonical_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM photo_folders WHERE canonical_path=$path COLLATE NOCASE OR substr(canonical_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM monitored_folders WHERE canonical_path=$path COLLATE NOCASE OR substr(canonical_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM scheduler_sources WHERE $sources=1 AND (canonical_path=$path COLLATE NOCASE OR substr(canonical_path,1,length($prefix))=$prefix COLLATE NOCASE));
            """;
        cmd.Parameters.AddWithValue("$path",canonical);
        cmd.Parameters.AddWithValue("$prefix",canonical+Path.DirectorySeparatorChar);
        cmd.Parameters.AddWithValue("$sources",includeSourceState?1:0);
        return Convert.ToInt32(cmd.ExecuteScalar())!=0;
    }

    // Folder creation and legacy recipes retain their monitored-only contract.
    private MonitoredFolder ResolveFolderCreationOwner(string target,long? expectedOwner,
        bool allowLegacyRepair,CancellationToken token)
        =>ResolveFolderTargetOwner(target,expectedOwner,allowLegacyRepair,token,allowUnmonitored:false)
            ??throw new IOException("Target has no monitored owner: "+target);

    // Copy eligibility is independent of monitoring. This method determines
    // catalog registration only; it never creates or removes a monitored root.
    private MonitoredFolder? ResolveFolderTargetOwner(string target,long? expectedOwner,
        bool allowLegacyRepair,CancellationToken token,bool allowUnmonitored)
    {
        MonitoredFolder? Unmonitored()
        {
            if(!allowUnmonitored||(expectedOwner.HasValue&&expectedOwner.Value!=0))
                throw new IOException("Zielordner liegt außerhalb der Überwachung oder die Zuordnung wurde geändert: "+target);
            return null;
        }
        target=FolderExclusionRules.Normalize(target);
        var parent=Path.GetDirectoryName(target)??throw new IOException("Ungültiges Ordnerziel.");
        var roots=_folderRepository.GetAll();
        var owner=FolderExclusionRules.FindOwner(target,roots);
        var parentOwner=FolderExclusionRules.FindOwner(parent,roots);
        if(owner is null)return Unmonitored();
        // A pre-existing nested monitored root is a catalog collision, not
        // an empty destination that can be claimed by a new copy.
        if(parentOwner is null||owner.Id!=parentOwner.Id)
            throw new IOException("Zielordner ist ein bereits definierter Stammordner: "+target);
        if(expectedOwner.HasValue&&expectedOwner.Value!=0&&expectedOwner.Value!=owner.Id)
            throw new IOException("Folder copy ownership changed: "+target);
        var excluded=_folderRepository.GetExcludedPaths(owner.Id);
        var included=_folderRepository.GetIncludedPaths(owner.Id);
        if(FolderExclusionRules.IsExcluded(parent,excluded,included))
        {
            // A specifically included target beneath an excluded ancestor
            // must not be copied as physical-only.
            if(!FolderExclusionRules.IsExcluded(target,excluded,included))
                throw new IOException("Zielordner hat eine abweichende Überwachungsregel: "+target);
            return Unmonitored();
        }
        if(FolderExclusionRules.IsExcluded(target,excluded,included))
        {
            if(!allowLegacyRepair||
                !new CatalogRemovalService(_database).RepairLegacyDeletedDirectory(owner.Id,target,token))
            {
                if(allowUnmonitored)return Unmonitored();
                PCasaDiagnostics.WriteMessage("Folder.CreationRejected",
                    $"Target={target}; Owner={owner.Id}; Root={owner.LocalPath}; MatchingExclusions={string.Join("|",excluded.Where(rule=>FolderExclusionRules.IsAtOrBelow(target,rule)))}");
                throw new IOException("Zielordner ist von der Überwachung ausgeschlossen: "+target);
            }
            excluded=_folderRepository.GetExcludedPaths(owner.Id);
            included=_folderRepository.GetIncludedPaths(owner.Id);
            if(FolderExclusionRules.IsExcluded(target,excluded,included))
                throw new IOException("Zielordner bleibt ausgeschlossen: "+target);
            PCasaDiagnostics.WriteMessage("Folder.LegacyDeletionRepaired",$"Target={target}; Owner={owner.Id}");
            var projection=ReadFolderTreeConfigurationSnapshot();
            if(!Dispatcher.HasShutdownStarted)
                _=Dispatcher.BeginInvoke(new Action(()=>
                {
                    if(_shutdownStarted)return;
                    _dropTargetProjection=projection;
                    _dragTargetValidity.Clear();
                }),DispatcherPriority.Normal);
        }
        if(expectedOwner.HasValue&&expectedOwner.Value!=owner.Id)
            throw new IOException("Folder copy ownership changed: "+target);
        return owner;
    }

    private async Task RefreshProgressiveFolderCopyProjectionAsync(string target)
    {
        // Copying a child does not change the monitored-root configuration.
        // The independent count publisher has already discovered the new
        // folders. A completed copy must not disturb an unrelated viewport
        // either; explicit folder navigation loads its current SQLite rows.
        var clock=System.Diagnostics.Stopwatch.StartNew();
        await RefreshBrowseGalleryAsync(forceIndexReload:true,warmViewport:false,fromScanner:true);
        if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
        long galleryMs=clock.ElapsedMilliseconds;
        bool rebuilt=FindFolderTreeItemByPath(FoldersTree,target) is null;
        if(rebuilt)RefreshFolderTree(preserveGalleryAnchor:true);
        PCasaDiagnostics.WriteMessage("Folder.CopyProjectionTiming",
            $"Target={target}; GalleryMs={galleryMs}; TreeRebuilt={rebuilt}; TreeMs={clock.ElapsedMilliseconds-galleryMs}");
    }

    private void PublishPhysicalCopyRoot(string path)
    {
        if(Dispatcher.HasShutdownStarted)return;
        _=Dispatcher.BeginInvoke(new Action(()=>
        {
            if(_shutdownStarted||!_explorerModeActive||_folderManagerOpen||_folderRemovalPending)return;
            var parent=Path.GetDirectoryName(path);
            if(parent is null||FindFolderTreeItemByPath(FoldersTree,parent) is not { } item)return;
            _explorerLoadedPaths.Remove(parent);
            item.IsExpanded=true;
            _=LoadExplorerChildrenAsync(item);
        }),DispatcherPriority.Normal);
    }

    private void PublishCopiedFolderRoot(string path)
    {
        if(Dispatcher.HasShutdownStarted)return;
        _=Dispatcher.BeginInvoke(new Action(()=>
        {
            if(_shutdownStarted||_folderManagerOpen||_folderRemovalPending)return;
            _createdEmptyFolderPaths.Add(path);
            if(FindFolderTreeItemByPath(FoldersTree,path) is not null)return;
            var parent=Path.GetDirectoryName(path);
            if(parent is null||FindFolderTreeItemByPath(FoldersTree,parent) is not { } item)return;
            MaterializeFolderChildren(item);
            if(FindFolderTreeItemByPath(item,path) is null)
            {
                var child=new TreeViewItem{Header=Path.GetFileName(path),
                    Tag=CreateFolderTreeTag(path,null),AllowDrop=true};
                ToolTipService.SetIsEnabled(child,false);
                InsertPhysicalFolderRow(item,child);
            }
            item.IsExpanded=true;
        }),DispatcherPriority.Normal);
    }

    private sealed record FolderCopyRecipe(string Source,string Target,bool Published=false);
    private SchedulerTaskPackage BuildFolderCopyPackage(string key,string payload)
    {
        var request=JsonSerializer.Deserialize<FolderCopyRecipe>(payload)??throw new InvalidDataException("Invalid folder copy recipe.");
        var package=new SchedulerTaskPackage(key);
        package.AddStep(token=>
        {
            token.ThrowIfCancellationRequested();
            var owner=ResolveFolderCreationOwner(request.Target,null,!request.Published,token);
            if(!request.Published&&FolderCatalogTargetExists(request.Target))
                throw new IOException(UiLanguage.T("Der Zielordner existiert bereits."));
            _scheduler.ReportProgress(key,"Ordner kopieren",0,0,request.Source);
            var clock=System.Diagnostics.Stopwatch.StartNew();
            int copied=0;
            FolderTreeCopyService.Materialize(request.Source,request.Target,key,request.Published,()=>
            {
                request=request with {Published=true};PersistWriteRecipe(key,request);
            },token,(count,path)=>
            {
                copied=count;
                _scheduler.ReportProgress(key,"Ordner kopieren",count,0,path);
                package.YieldAtCheckpoint();
            });
            var materializedMs=clock.ElapsedMilliseconds;
            _folderRepository.RegisterCreatedDirectory(owner.Id,request.Target);
            PCasaDiagnostics.WriteMessage("Folder.CopyRegistered",
                $"Key={key}; Source={request.Source}; Target={request.Target}; MaterializeMs={materializedMs}; RegisterMs={clock.ElapsedMilliseconds-materializedMs}");
            if(copied>0)_scheduler.ReportProgress(key,"Ordner kopieren",copied,copied,request.Source);
            return Task.CompletedTask;
        });
        var scan=new CompleteFolderScanStep(this,request.Target,new ScanJobProgress(_scheduler,key,null,false),durableScanKey:key);
        package.AddStep(async token=>
        {
            try{await scan.ExecuteAsync(token);}
            finally{if(!token.IsCancellationRequested)scan.Dispose();}
        });
        return package;
    }
}
