using System.IO;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private bool _explorerTreeRightDrag;

    private static bool IsExplorerTreeData(IDataObject data)
        => !data.GetDataPresent(InternalGalleryDragFormat,false)&&
           !data.GetDataPresent(VirtualImageDragFormat,false)&&
           !data.GetDataPresent(VirtualFolderDragFormat,false)&&
           !data.GetDataPresent(FolderTransferFormat,false)&&
           data.GetDataPresent(DataFormats.FileDrop,false);

    private static string[] ExplorerTreePaths(IDataObject data)
        => data.GetData(DataFormats.FileDrop,false) is string[] paths
            ?paths.Where(Path.IsPathFullyQualified).Select(Path.GetFullPath)
                .Select(Path.TrimEndingDirectorySeparator).Distinct(StringComparer.OrdinalIgnoreCase).ToArray():[];

    private DragDropEffects ExplorerTreeDropChoices(string[] paths,string target,DragDropEffects allowed)
    {
        if(paths.Length==0||!paths.All(path=>FolderTransferTargetAllowed(path,target,false)))return DragDropEffects.None;
        var choices=allowed&DragDropEffects.Copy;
        if((allowed&DragDropEffects.Move)!=0&&paths.All(path=>FolderTransferTargetAllowed(path,target,true)))
            choices|=DragDropEffects.Move;
        return choices;
    }

    private static DragDropEffects ExplorerTreePreferredEffect(string[] paths,string target,DragDropKeyStates keys,DragDropEffects choices,bool right)
    {
        if(right)return FolderRightDragFeedback(choices);
        if(paths.Length==0)return DragDropEffects.None;
        var wanted=FolderDropEffect(paths[0],target,keys);
        // A mixed-volume payload defaults to copying, just like Explorer.
        if(keys.HasFlag(DragDropKeyStates.ControlKey)&&keys.HasFlag(DragDropKeyStates.ShiftKey))return DragDropEffects.None;
        if(!keys.HasFlag(DragDropKeyStates.ControlKey)&&!keys.HasFlag(DragDropKeyStates.ShiftKey)&&
            paths.Any(path=>FolderDropEffect(path,target,keys)==DragDropEffects.Copy))
            wanted=DragDropEffects.Copy;
        return choices.HasFlag(wanted)?wanted:DragDropEffects.None;
    }

    private bool TryExplorerTreeDragOver(object sender,DragEventArgs e)
    {
        if(!IsExplorerTreeData(e.Data))return false;
        e.Handled=true;e.Effects=DragDropEffects.None;
        if(sender is not TreeView tree||FaceFileOperationsBlocked)return true;
        _explorerTreeRightDrag|=e.KeyStates.HasFlag(DragDropKeyStates.RightMouseButton);
        if(FindTreeScrollViewer(tree) is { } scroller)AutoScrollOnDrag(scroller,e.GetPosition(scroller));
        var item=TreeDropItem(tree,e,requireMonitored:false);
        if(item?.Tag is FolderTreeTag tag)
        {
            if(ReferenceEquals(tree,FoldersTree))UpdateFolderDragExpansion(item);
            var paths=ExplorerTreePaths(e.Data);
            var choices=ExplorerTreeDropChoices(paths,tag.FullPath,e.AllowedEffects);
            e.Effects=ExplorerTreePreferredEffect(paths,tag.FullPath,e.KeyStates,choices,_explorerTreeRightDrag);
            HighlightDropFolder(e.Effects==DragDropEffects.None?null:item);
        }
        else {StopFolderDragExpansion();HighlightDropFolder(null);}
        return true;
    }

    private bool TryExplorerTreeDrop(object sender,DragEventArgs e)
    {
        if(!IsExplorerTreeData(e.Data))return false;
        // Never tell Explorer that a deferred MOVE is already complete:
        // PCasa's durable transfer alone may remove the original.
        e.Handled=true;e.Effects=DragDropEffects.None;
        StopFolderDragExpansion();
        var right=_explorerTreeRightDrag||e.KeyStates.HasFlag(DragDropKeyStates.RightMouseButton);
        _explorerTreeRightDrag=false;
        var item=sender is TreeView tree?TreeDropItem(tree,e,requireMonitored:false):null;
        HighlightDropFolder(null);
        _dragTargetValidity.Clear();
        if(item?.Tag is not FolderTreeTag tag||RejectFaceFileOperation("ExplorerTreeDrop",tag.FullPath))return true;
        var paths=ExplorerTreePaths(e.Data);
        var choices=ExplorerTreeDropChoices(paths,tag.FullPath,e.AllowedEffects);
        var effect=ExplorerTreePreferredEffect(paths,tag.FullPath,e.KeyStates,choices,right);
        if(effect==DragDropEffects.None)return true;
        var target=tag.FullPath;
        // Native Copy can be acknowledged without permitting source deletion;
        // move/right choice must leave source ownership with the scheduler.
        if(!right&&effect==DragDropEffects.Copy)e.Effects=DragDropEffects.Copy;
        _=Dispatcher.BeginInvoke(new Action(()=>_=AdmitExplorerTreeDropAsync(paths,target,choices,effect,right,item)));
        return true;
    }

    private async Task AdmitExplorerTreeDropAsync(string[] paths,string target,DragDropEffects choices,
        DragDropEffects effect,bool right,FrameworkElement item)
    {
        try
        {
            // No filesystem probes at pointer frequency or on the dispatcher.
            var entries=await Task.Run(()=>paths.Select(path=>(Path:path,Attributes:File.GetAttributes(path))).ToArray());
            if(_shutdownStarted||Dispatcher.HasShutdownStarted||RejectFaceFileOperation("ExplorerTreeDrop",target))return;
            var folders=entries.Where(entry=>entry.Attributes.HasFlag(FileAttributes.Directory)).Select(entry=>entry.Path).ToArray();
            // The folder operation owns all descendants; never transfer a second
            // copy if a shell payload includes a folder and one of its members.
            folders=folders.Where(path=>!folders.Any(parent=>!string.Equals(parent,path,StringComparison.OrdinalIgnoreCase)&&
                FolderExclusionRules.IsAtOrBelow(path,parent))).ToArray();
            var files=entries.Where(entry=>!entry.Attributes.HasFlag(FileAttributes.Directory)&&
                !folders.Any(parent=>FolderExclusionRules.IsAtOrBelow(entry.Path,parent))).Select(entry=>entry.Path).ToArray();
            if(files.Length>0&&!ValidDragTarget(target))
                throw new IOException(UiLanguage.T("Ablage abgewiesen: kein gültiger überwachter Zielordner"));
            async Task Execute(bool move)
            {
                if(_shutdownStarted||Dispatcher.HasShutdownStarted||RejectFaceFileOperation("ExplorerTreeDrop",target))return;
                _dragTargetValidity.Clear();
                if(!paths.All(path=>FolderTransferTargetAllowed(path,target,move))||files.Length>0&&!ValidDragTarget(target))return;
                // Dropping a folder from Windows Explorer is an explicit
                // import gesture. The transfer's existing registration and
                // targeted scan own this obligation, even when the parent is
                // only visible in Explorer mode. Removable-drive policy is
                // still enforced by the durable worker.
                foreach(var folder in folders)
                    if(!await TransferFolderCoreAsync(folder,target,move,monitorTarget:true))return;
                if(files.Length>0)
                    await TransferGalleryFilesFromAsync(files,target,move,"ExplorerTreeDrop");
            }
            if(right)
            {
                var menu=CreateTransferDropChoiceMenu(choices,move=>_=Execute(move));
                menu.PlacementTarget=item;
                menu.Placement=System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                menu.IsOpen=true;
            }
            else await Execute(effect==DragDropEffects.Move);
        }
        catch(Exception ex)
        {
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted)ShowFileActionError(ex);
        }
    }
}
