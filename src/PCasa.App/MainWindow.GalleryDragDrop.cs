using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PCasa.App.Controls;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // Optional origin metadata; FileDrop remains the native shell format.
    private const string InternalGalleryDragFormat = "PCasa.InternalGalleryDrag";
    // Set only for a right-button gesture. Left drops preserve the established
    // Move / Ctrl+Copy behavior; right drops show Copy/Move/Cancel.
    private const string InternalGalleryRightDragFormat =
        "PCasa.InternalGalleryRightDrag";
    // OLE reports Move for both an accepted in-app drop and a move to
    // Explorer. Only the latter needs physical-source reconciliation.
    // These two flags describe ONE synchronous native drag lifetime; they
    // are not an alternative scheduler/task state.
    private bool _nativeGalleryDragInProgress;
    private MainWindow? NativeGalleryDragSource => WorkspaceWindows.FirstOrDefault(w => w._nativeGalleryDragInProgress);
    private bool _internalGalleryDropAccepted;
    // Pending ONLY during the synchronous native DoDragDrop call. When OLE
    // returns, the choice is shown exactly once and this temporary event
    // payload is discarded; it is not an alternative scheduler operation.
    private (MainWindow Window, FrameworkElement Target, string[] Files, string Destination)?
        _pendingRightDropChoice;

    private static bool NeedsExternalMoveReconciliation(
        DragDropEffects result, bool acceptedInternalDrop)
        => result.HasFlag(DragDropEffects.Move) && !acceptedInternalDrop;

    private void RecordAcceptedInternalGalleryDrop(DragEventArgs e)
    {
        if (NativeGalleryDragSource is { } source &&
            e.Data.GetDataPresent(InternalGalleryDragFormat, autoConvert: false))
            source._internalGalleryDropAccepted = true;
    }

    private readonly Dictionary<string, bool> _dragTargetValidity =
        new(StringComparer.OrdinalIgnoreCase);
    private TreeViewItem? _highlightedDropFolder;

    private void HighlightDropFolder(TreeViewItem? target)
    {
        if (ReferenceEquals(_highlightedDropFolder, target)) return;
        // Apply the outline on the TreeViewItem template, not its Header.
        // The Header must remain a string for the existing icon/name template.
        if (_highlightedDropFolder is { } previous)
        {
            previous.ClearValue(TreeViewItem.BackgroundProperty);
            previous.ClearValue(TreeViewItem.BorderBrushProperty);
            previous.ClearValue(TreeViewItem.BorderThicknessProperty);
        }
        _highlightedDropFolder = target;
        if (target is not null)
        {
            target.SetResourceReference(TreeViewItem.BackgroundProperty, "PcasaHoverBrush");
            target.BorderBrush = new SolidColorBrush(Color.FromRgb(57, 164, 218));
            target.BorderThickness = new Thickness(1);
        }
    }

    private bool ValidDragTarget(string path)
    {
        if (_dragTargetValidity.TryGetValue(path, out var valid)) return valid;
        // Drag-over is purely a UI hint. Do not query SQLite once per
        // pointer event: the authoritative check remains in the scheduler
        // when the actual transfer begins.
        var owner = FolderExclusionRules.FindOwner(
            path, _dropTargetProjection.Select(entry => entry.Folder));
        valid = owner is not null &&
            !FolderExclusionRules.IsExcluded(path,
                DisplayedExcludedPaths(owner.Id),DisplayedIncludedPaths(owner.Id));
        _dragTargetValidity[path] = valid;
        return valid;
    }

    private void DragTarget_Leave(object sender, DragEventArgs e)
    {
        _dragTargetValidity.Clear();
        if (sender is TreeView tree && (ReferenceEquals(tree,FoldersTree)||ReferenceEquals(tree,FlatFoldersTree)))
        {
            if(ReferenceEquals(_folderDragTargetTree,tree))
            {
                _folderDragResolvedEffect=DragDropEffects.None;
                if(FolderDragCursorRelativeTo(tree) is not Point p||p.X<0||p.Y<0||p.X>tree.ActualWidth||p.Y>tree.ActualHeight)
                    _folderDragTargetTree=null;
            }
            // Routed DragLeave can come from a child row changing under
            // the pointer. Keep the timer until the actual pointer leaves
            // the edge (validated again at each tick).
            if (_folderDragScroller is not { } scroller ||
                FolderDragCursorRelativeTo(scroller) is not Point pointer ||
                pointer.X < 0 || pointer.X > scroller.ActualWidth ||
                FolderDragScrollDelta(pointer.Y,scroller.ViewportHeight)==0)
                StopFolderDragAutoScroll();
            // A routed DragLeave also fires when moving between the image,
            // caption and border of ONE row. Only a genuine tree exit may
            // erase the drop mark; DragOver/timer owns the next valid row.
            if(FolderDragCursorRelativeTo(tree) is not Point treePoint||
               treePoint.X<0||treePoint.Y<0||treePoint.X>tree.ActualWidth||treePoint.Y>tree.ActualHeight)
            {
                _explorerTreeRightDrag=false;
                StopFolderDragExpansion();
                if (_folderDropHighlightTimer?.IsEnabled != true)HighlightDropFolder(null);
            }
            if((e.Data.GetDataPresent(VirtualRootDragFormat,false)||e.Data.GetDataPresent(VirtualFolderDragFormat,false))&&
               (FolderDragCursorRelativeTo(tree) is not Point position||position.X<0||position.Y<0||
                position.X>tree.ActualWidth||position.Y>tree.ActualHeight))
                ClearVirtualRootInsertion();
        }
    }

    private bool CanCopyManualReviewPhotos=>_manualFaceReviewImages is not null&&!_manualFaceMutating&&!_viewerOpen&&!_shutdownStarted;
    private long[] ManualReviewDragSelection(long imageId)
    {
        if(!CanCopyManualReviewPhotos||!_manualFaceReviewImages!.Contains(imageId)||!_manualRowsByPhoto.ContainsKey(imageId))return [];
        // Never derive file selection from lower face highlights. An explicit
        // upper multi-selection is used only if it includes the dragged photo.
        return _manualPhotoSelection.Contains(imageId)?_manualPhotoSelection.Where(id=>_manualFaceReviewImages.Contains(id)&&_manualRowsByPhoto.ContainsKey(id)).ToArray():new[]{imageId};
    }

    private void CopyManualReviewPhotosToShell(long imageId)
    {
        var scope=_manualFaceReviewImages;
        var ids=ManualReviewDragSelection(imageId);
        if(ids.Length==0)return;
        using var foregroundDrag=_scheduler.BeginNativeDragInteraction();
        try
        {
            var files=PreparedDragFilesOrQueueLookup(ids,()=>ReferenceEquals(scope,_manualFaceReviewImages)&&ManualReviewDragSelection(imageId).ToHashSet().SetEquals(ids));
            if(files is null||files.Length==0||Dispatcher.HasShutdownStarted||!ReferenceEquals(scope,_manualFaceReviewImages)||
                !ManualReviewDragSelection(imageId).ToHashSet().SetEquals(ids))return;
            // Deliberately advertise only Copy: no move, no internal transfer
            // marker, no catalog reconciliation and no global selection change.
            DragDrop.DoDragDrop(BrowseSurface,new DataObject(DataFormats.FileDrop,files),DragDropEffects.Copy);
        }
        catch(Exception ex){PCasaDiagnostics.Write("Face.ReviewCopyDrag",ex);}
    }

    private void BrowseSurface_ImagesDragRequested(object? sender,
        BrowseImageClickedEventArgs e)
    {
        if(_manualFaceReviewImages is not null)
        {
            CopyManualReviewPhotosToShell(e.ImageId);
            return;
        }
        if (_viewerOpen || RejectFaceFileOperation("NativeDrag",e.ImageId.ToString()) ||
            !_selectedImageIds.Contains(e.ImageId)) return;
        var selected = _selectedImageIds.ToArray();
        if(VirtualCollectionActive)
        {
            var paths=PreparedDragFilesOrQueueLookup(selected);
            if(paths is {Length:>0})
            {
                using var interaction=_scheduler.BeginNativeDragInteraction();
                var virtualData=new DataObject(DataFormats.FileDrop,paths);
                virtualData.SetData(VirtualImageDragFormat,string.Join(",",selected));
                DragDrop.DoDragDrop(BrowseSurface,virtualData,DragDropEffects.Copy);
            }
            return;
        }
        // P0 file writes retain their own priority; scans and low-priority
        // source probes yield until this native Explorer gesture finishes.
        _folderDropHighlightTimer?.Stop();
        using var foregroundDrag = _scheduler.BeginNativeDragInteraction();
        try
        {
            // No async/await before native DoDragDrop. A missed path lookup
            // is preloaded for the NEXT gesture instead of pretending the
            // current mouse button is still held after an awaited DB read.
            var files = PreparedDragFilesOrQueueLookup(selected);
            if (files is null || files.Length == 0 || _viewerOpen ||
                Dispatcher.HasShutdownStarted || FaceFileOperationsBlocked ||
                !_selectedImageIds.SetEquals(selected))
                return;
            PCasaDiagnostics.WriteMessage("FileOperation.DragStart",
                $"Button={e.DragButton}; Image={e.ImageId}; Files={files.Length}; {FaceFileOperationContext()}");
            var data = new DataObject(DataFormats.FileDrop, files);
            data.SetData(InternalGalleryDragFormat, true);
            data.SetData(VirtualImageDragFormat,string.Join(",",selected));
            if (e.DragButton == MouseButton.Right)
                data.SetData(InternalGalleryRightDragFormat, true);
            DragDropEffects effect;
            _nativeGalleryDragInProgress = true;
            _internalGalleryDropAccepted = false;
            _pendingRightDropChoice = null;
            bool acceptedInternalDrop;
            (MainWindow Window, FrameworkElement Target, string[] Files, string Destination)? choice;
            try
            {
                effect = DragDrop.DoDragDrop(BrowseSurface, data,
                    DragDropEffects.Copy | DragDropEffects.Move);
            }
            finally
            {
                acceptedInternalDrop = _internalGalleryDropAccepted;
                choice = _pendingRightDropChoice;
                _pendingRightDropChoice = null;
                _nativeGalleryDragInProgress = false;
                StopFolderDragAutoScroll();
                _internalGalleryDropAccepted = false;
                HighlightDropFolder(null);
            }
            PCasaDiagnostics.WriteMessage("FileOperation.DragEnd",
                $"Effect={effect}; AcceptedInternal={acceptedInternalDrop}; PendingChoice={choice.HasValue}; {FaceFileOperationContext()}");
            // OLE must have released mouse capture before the menu opens.
            if (choice is { } requested && !Dispatcher.HasShutdownStarted)
                _ = Dispatcher.BeginInvoke(new Action(() =>
                    requested.Window.ShowGalleryTreeDropChoice(requested.Target,
                        requested.Files, requested.Destination)),
                    System.Windows.Threading.DispatcherPriority.Input);

            // An in-app drop already owns ONE scheduler transfer package.
            // Starting an external-move reconciliation here used to enqueue
            // another manual job and preempt that package mid-transfer.
            if (NeedsExternalMoveReconciliation(effect, acceptedInternalDrop))
                _ = ReconcileMovedExternalFilesAsync(files);
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Gallery.StartDrag", ex);
            if (!Dispatcher.HasShutdownStarted)
                StatusText.Text = UiLanguage.T("Bilder konnten nicht zum Ziehen vorbereitet werden");
        }
    }

    // File.Exists also returns false when Windows cannot reach a NAS or lacks
    // access. Only a confirmed absent FILE inside a reachable parent folder
    // may be detached after a shell move.
    private static bool ConfirmedMissingExternalMove(string path)
        => SourceFilePresence.Probe(path) == FilePresence.ConfirmedMissing;

    private async Task ReconcileMovedExternalFilesAsync(string[] originalPaths)
    {
        if (originalPaths.Length == 0) return;
        // The checks can touch disconnected SMB paths; execute them off the
        // UI thread, under the same per-source lock used by other file actions.
        try
        {
            var changed = false;
            await _scheduler.EnqueueAsync(
                $"gallery:external-move:{Guid.NewGuid():N}",
                SchedulerPriority.ManualAction, token =>
                {
                    foreach (var source in originalPaths)
                    {
                        token.ThrowIfCancellationRequested();
                        lock (SourceFileLocks.ForPath(source))
                        {
                            if (!ConfirmedMissingExternalMove(source)) continue;
                            if (CatalogImageIdAtPath(source) is long id)
                                changed |= new CatalogRemovalService(_database)
                                    .DetachImage(id, source);
                        }
                    }
                    return Task.CompletedTask;
                });
            if (changed)
                await RefreshBrowseGalleryAsync(forceIndexReload: true);
        }
        catch (Exception ex) { PCasaDiagnostics.Write("Gallery.ExternalMove", ex); }
    }

    private static string[] DropFiles(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, true)) return [];
        return e.Data.GetData(DataFormats.FileDrop, true) is string[] paths
            ? paths.Where(FolderScanner.IsSupportedImagePath).ToArray()
            : [];
    }

    private static bool RightDragNeedsChoice(
        IDataObject data, bool acceptedInternalDrop)
        => acceptedInternalDrop && data.GetDataPresent(
            InternalGalleryRightDragFormat, autoConvert: false);

    // Both gallery and tree use the same purely lexical drop policy.
    // The source parent itself is not a transfer destination. For a mixed
    // selection transfer only files actually belonging to another folder.
    // Explicit Duplicate/Paste are independent commands, not drag gestures.
    private static string[] FilesOutsideDropDestination(string[] paths,string target)
    {
        string normalized;
        try{normalized=Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));}
        catch(ArgumentException){return [];}
        catch(NotSupportedException){return [];}
        return paths.Where(path=>
        {
            try
            {
                var parent=Path.GetDirectoryName(Path.GetFullPath(path));
                return parent is not null&&!string.Equals(
                    Path.TrimEndingDirectorySeparator(parent),normalized,StringComparison.OrdinalIgnoreCase);
            }
            catch(ArgumentException){return false;}
            catch(NotSupportedException){return false;}
        }).ToArray();
    }

    private static bool TryResolveDropEffect(
        DragEventArgs e, string[] paths, string target,
        out DragDropEffects effect)
    {
        return ResolveFileDropEffect(paths,target,e.KeyStates,e.AllowedEffects,
            e.Data.GetDataPresent(InternalGalleryDragFormat, autoConvert:false),out effect);
    }

    private static bool ResolveFileDropEffect(string[] paths,string target,DragDropKeyStates states,
        DragDropEffects allowed,bool internalDrag,out DragDropEffects effect)
    {
        effect = DragDropEffects.None;
        paths=FilesOutsideDropDestination(paths,target);
        if (paths.Length == 0) return false;
        var control = (states & DragDropKeyStates.ControlKey) != 0;
        var shift = (states & DragDropKeyStates.ShiftKey) != 0;
        // Repeated drag-over events must not probe the same NAS for each
        // of thousands of selected files. One identity lookup per root.
        // DragOver runs on WPF's dispatcher at pointer frequency. Never
        // classify mapped drives or query a disconnected NAS here.
        // Physical same-volume validation still runs inside the scheduler.
        var targetVolume = Path.GetPathRoot(target);
        var sourceVolumes = paths.Select(Path.GetPathRoot)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var sameRoot = sourceVolumes.All(volume =>
            !string.IsNullOrEmpty(volume) &&
            string.Equals(volume, targetVolume,
                StringComparison.OrdinalIgnoreCase));
        effect = PreferredDropEffect(
            internalDrag, control, shift, sameRoot, allowed);
        return effect != DragDropEffects.None;
    }

    // The app's own thumbnails MOVE by default (Ctrl = Copy).
    // External Explorer FileDrop keeps same-/cross-volume semantics.
    private static DragDropEffects PreferredDropEffect(
        bool internalPcasaDrag, bool control, bool shift,
        bool sameRoot, DragDropEffects allowed)
    {
        var move = shift || (!control && (internalPcasaDrag || sameRoot));
        var wanted = move ? DragDropEffects.Move : DragDropEffects.Copy;
        if ((allowed & wanted) != 0) return wanted;
        return (allowed & DragDropEffects.Copy) != 0
            ? DragDropEffects.Copy
            : (allowed & DragDropEffects.Move) != 0
                ? DragDropEffects.Move
                : DragDropEffects.None;
    }

    private string? GalleryDropTarget(DragEventArgs e)
    {
        if(FaceFileOperationsBlocked)return null;
        var folderId = BrowseSurface.GetDropFolderId(
            e.GetPosition(BrowseSurface));
        var folder = folderId is long id
            ? _photoFolders.FirstOrDefault(f => f.Id == id) : null;
        return folder is null || !ValidDragTarget(folder.LocalPath)
            ? null : folder.LocalPath;
    }

    private static void AutoScrollOnDrag(ScrollViewer scroller, Point pointer)
    {
        // Native Explorer behavior: hovering at the view edges scrolls the
        // destination while the user continues holding the mouse button.
        const double edge = 36;
        const double step = 32;
        var height = scroller.ViewportHeight;
        if (height < 2 * edge) return;
        if (pointer.Y < edge && pointer.Y >= 0)
            scroller.ScrollToVerticalOffset(
                Math.Max(0, scroller.VerticalOffset - step));
        else if (pointer.Y > height - edge && pointer.Y <= height)
            scroller.ScrollToVerticalOffset(
                Math.Min(scroller.ScrollableHeight, scroller.VerticalOffset + step));
    }

    private void GalleryFiles_DragOver(object sender, DragEventArgs e)
    {
        // A virtual directory drag is not an ordinary gallery file transfer.
        if(e.Data.GetDataPresent(VirtualFolderDragFormat,false))
        {e.Effects=DragDropEffects.None;e.Handled=true;return;}
        AutoScrollOnDrag(BrowseScrollViewer, e.GetPosition(BrowseScrollViewer));
        e.Effects = DragDropEffects.None;
        var files = DropFiles(e);
        if (GalleryDropTarget(e) is string target &&
            TryResolveDropEffect(e, files, target, out var effect))
            e.Effects = effect;
        e.Handled = true;
    }

    private void GalleryFiles_Drop(object sender, DragEventArgs e)
    {
        // A virtual directory drag is not an ordinary gallery file transfer.
        if(e.Data.GetDataPresent(VirtualFolderDragFormat,false))
        {e.Effects=DragDropEffects.None;e.Handled=true;return;}
        if(RejectFaceFileOperation("GalleryDrop"))
        {e.Effects=DragDropEffects.None;e.Handled=true;return;}
        var files = DropFiles(e);
        if (GalleryDropTarget(e) is not string target ||
            !TryResolveDropEffect(e, files, target, out var effect))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            StatusText.Text = UiLanguage.T("Ablage abgewiesen: kein gültiger überwachter Zielordner");
            return;
        }
        files=FilesOutsideDropDestination(files,target);
        if(files.Length==0){e.Effects=DragDropEffects.None;e.Handled=true;return;}
        e.Effects = effect;
        e.Handled = true;
        RecordAcceptedInternalGalleryDrop(e);
        _dragTargetValidity.Clear();
        if (RightDragNeedsChoice(e.Data, NativeGalleryDragSource is not null))
        {
            // Only stage the choice; DoDragDrop must return before it opens.
            NativeGalleryDragSource!._pendingRightDropChoice = (this, BrowseSurface, files, target);
        }
        else
            _ = TransferGalleryFilesFromAsync(files, target,
                effect.HasFlag(DragDropEffects.Move),
                $"GalleryDrop; Internal={e.Data.GetDataPresent(InternalGalleryDragFormat,false)}; KeyStates={e.KeyStates}");
    }

    private string? TreeDropTargetFromElement(DependencyObject? element)
    {
        var item = FindAncestor<TreeViewItem>(element);
        if (item?.Tag is not FolderTreeTag tag ||
            FindAncestor<TreeView>(item) is not TreeView tree ||
            (!ReferenceEquals(tree,FoldersTree)&&!ReferenceEquals(tree,FlatFoldersTree)))
            return null;
        return ValidDragTarget(tag.FullPath) ? tag.FullPath : null;
    }

    private TreeViewItem? TreeDropItem(TreeView tree,DragEventArgs e,bool requireMonitored=true)
        => TreeDropItemAt(tree,e.GetPosition(tree),requireMonitored);

    private TreeViewItem? TreeDropItemAt(TreeView tree,Point pointer,bool requireMonitored=true)
    {
        if(FaceFileOperationsBlocked)return null;
        // Use the innermost tree item directly under the pointer.
        var hit = tree.InputHitTest(pointer) as DependencyObject;
        var item = FindAncestor<TreeViewItem>(hit);
        if (item?.Tag is not FolderTreeTag tag ||
            !ReferenceEquals(FindAncestor<TreeView>(item), tree) ||
            (requireMonitored&&!ValidDragTarget(tag.FullPath)))
            return null;
        return item;
    }

    private string? TreeDropTarget(TreeView tree,DragEventArgs e)
        => (TreeDropItem(tree,e)?.Tag as FolderTreeTag)?.FullPath;

    private void FolderTreeFiles_DragOver(object sender, DragEventArgs e)
    {
        if(TryVirtualDragOver(sender,e)||TryFolderTransferDragOver(sender,e)||TryExplorerTreeDragOver(sender,e))return;
        if(sender is not TreeView tree){e.Effects=DragDropEffects.None;e.Handled=true;return;}
        var files = DropFiles(e);
        var keys=e.KeyStates;
        var allowed=e.AllowedEffects;
        var internalDrag=e.Data.GetDataPresent(InternalGalleryDragFormat,false);
        if (FindTreeScrollViewer(tree) is { } scroller)
        {
            if(_nativeGalleryDragInProgress&&internalDrag&&files.Length>0)
                UpdateFolderDragAutoScroll(scroller,e.GetPosition(scroller),()=>
                {
                    if(FolderDragCursorRelativeTo(tree) is Point pointer)
                        ResolveGalleryTreeDragTarget(tree,pointer,files,keys,allowed,internalDrag);
                });
            else
            {
                StopFolderDragAutoScroll();
                AutoScrollOnDrag(scroller,e.GetPosition(scroller));
            }
        }
        else StopFolderDragAutoScroll();
        e.Effects=ResolveGalleryTreeDragTarget(tree,e.GetPosition(tree),files,keys,allowed,internalDrag);
        e.Handled = true;
    }

    private DragDropEffects ResolveGalleryTreeDragTarget(TreeView tree,Point pointer,string[] files,
        DragDropKeyStates keys,DragDropEffects allowed,bool internalDrag)
    {
        var item=TreeDropItemAt(tree,pointer);
        if(item?.Tag is FolderTreeTag tag&&ResolveFileDropEffect(files,tag.FullPath,keys,allowed,internalDrag,out var effect))
        {
            HighlightDropFolder(item);
            return effect;
        }
        HighlightDropFolder(null);
        return DragDropEffects.None;
    }

    private void FolderTreeFiles_Drop(object sender, DragEventArgs e)
    {
        StopFolderDragAutoScroll();
        if(TryVirtualDrop(sender,e)||TryFolderTransferDrop(sender,e)||TryExplorerTreeDrop(sender,e))return;
        if(RejectFaceFileOperation("FolderDrop"))
        {e.Effects=DragDropEffects.None;e.Handled=true;HighlightDropFolder(null);return;}
        // Capture the drop hit-test while the highlighted TreeViewItem is
        // still laid out. Clearing its border may change the hit-test target.
        if(sender is not TreeView tree){e.Effects=DragDropEffects.None;e.Handled=true;return;}
        var target = TreeDropTarget(tree,e);
        HighlightDropFolder(null);
        var files = DropFiles(e);
        if (target is null ||
            !TryResolveDropEffect(e, files, target, out var effect))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            StatusText.Text = UiLanguage.T("Ablage abgewiesen: kein gültiger überwachter Zielordner");
            return;
        }
        files=FilesOutsideDropDestination(files,target);
        if(files.Length==0){e.Effects=DragDropEffects.None;e.Handled=true;return;}
        e.Effects = effect;
        e.Handled = true;
        RecordAcceptedInternalGalleryDrop(e);
        _dragTargetValidity.Clear();
        if (RightDragNeedsChoice(e.Data, NativeGalleryDragSource is not null))
        {
            // Right-drag shows the choice ONLY after DoDragDrop returns.
            // Left-drag and Explorer drops still commit their own effect.
            var dropItem = FindFolderTreeItemByPath(tree,target);
            NativeGalleryDragSource!._pendingRightDropChoice =
                (this, (FrameworkElement?)dropItem ?? tree, files, target);
        }
        else
            _ = TransferGalleryFilesFromAsync(files, target,
                effect.HasFlag(DragDropEffects.Move),
                $"FolderDrop; Internal={e.Data.GetDataPresent(InternalGalleryDragFormat,false)}; KeyStates={e.KeyStates}");
    }

    private void ShowGalleryTreeDropChoice(
        FrameworkElement targetElement, string[] files, string destination)
    {
        if(RejectFaceFileOperation("RightDropChoice",destination))return;
        files=FilesOutsideDropDestination(files,destination);
        if(files.Length==0)return;
        var menu=CreateTransferDropChoiceMenu(DragDropEffects.Copy|DragDropEffects.Move,
            move=>_=TransferGalleryFilesFromAsync(files,destination,move,
                move?"RightDropMenuMove":"RightDropMenuCopy"));
        menu.PlacementTarget=targetElement;
        // The target may be a large gallery surface; show at the drop pointer.
        menu.Placement=System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen=true;
    }
}
