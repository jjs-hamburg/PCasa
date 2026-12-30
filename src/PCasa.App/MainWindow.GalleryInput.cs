using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private bool TryFolderRenameShortcut(Key key,ModifierKeys modifiers,bool repeat,DependencyObject? focus)
    {
        if (key!=Key.F2 || modifiers!=ModifierKeys.None || focus is null ||
            FindInlineRenameAncestor<TextBoxBase>(focus) is not null ||
            FindInlineRenameAncestor<TreeView>(focus) is not TreeView tree ||
            (!ReferenceEquals(tree,FoldersTree)&&!ReferenceEquals(tree,FlatFoldersTree)))
            return false;
        if (!repeat && tree.SelectedItem is TreeViewItem item &&
            FindFolderRenameLabel(item) is { } label)
        {
            ResetFolderRenameGesture();
            BeginFolderInlineRename(item,label);
        }
        return true;
    }

    private void GalleryWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_viewerOpen || !_browseInitialized || e.Handled ||
            InfoBatchSidebarHost.IsKeyboardFocusWithin||_inlineImageRenamePopup?.IsOpen==true) return;
        // Do not steal Ctrl+A or Delete from tag search, text editors or menus.
        if (Keyboard.FocusedElement is DependencyObject focused &&
            (FindAncestor<System.Windows.Controls.Primitives.TextBoxBase>(focused) is not null ||
             FindAncestor<ComboBox>(focused) is not null ||
             FindAncestor<Menu>(focused) is not null ||
             FindAncestor<MenuItem>(focused) is not null))
            return;

        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var galleryHasFocus = ReferenceEquals(Keyboard.FocusedElement, BrowseSurface) ||
            (Keyboard.FocusedElement is DependencyObject selectionFocus &&
             FindAncestor<Controls.BrowseGallerySurface>(selectionFocus) is not null);
        var treeHasFocus = Keyboard.FocusedElement is DependencyObject treeFocus &&
            FindAncestor<TreeView>(treeFocus) is not null;
        if (TryFolderRenameShortcut(e.Key,Keyboard.Modifiers,e.IsRepeat,
            Keyboard.FocusedElement as DependencyObject))
        {
            e.Handled=true;
            return;
        }
        if(ctrl&&treeHasFocus&&(e.Key is Key.C or Key.X or Key.V)&&
           Keyboard.FocusedElement is DependencyObject folderFocus&&
           FindAncestor<TreeView>(folderFocus) is { } folderTree&&
           (folderTree==FoldersTree||folderTree==FlatFoldersTree))
        {
            if(folderTree.SelectedItem is TreeViewItem {Tag:FolderTreeTag physical})
            {
                if(e.Key==Key.V)_=PasteFolderAsync(physical);
                else CopyFolderToClipboard(e.Key==Key.X,physical);
            }
            else if(folderTree.SelectedItem is TreeViewItem {Tag:VirtualFolderTag virtualFolder})
            {
                if(e.Key==Key.V)_=PasteVirtualFolderAsync(virtualFolder.Id);
                else if(virtualFolder.Id.Length>0)CopyVirtualFolderToClipboard(virtualFolder.Id,e.Key==Key.X);
            }
            e.Handled=true;return;
        }
        // Folder-tree Ctrl+A deliberately selects that folder's gallery images.
        // Other shortcuts, especially Delete, must ONLY affect the gallery
        // while the thumbnail canvas actually owns the keyboard focus.
        if (!galleryHasFocus && !(ctrl && e.Key == Key.A && treeHasFocus))
            return;
        if(CaptureTransferActive){e.Handled=true;return;}
        if(_manualFaceReviewImages is not null)
        {
            if(!galleryHasFocus)return;
            if(_manualFaceMutating){e.Handled=true;return;}
            if(ctrl&&e.Key==Key.A)
            {
                _manualPhotoSelectionModel.SelectAll(_displayedBrowseIndex.Where(i=>
                    !BrowseSurface.HiddenFolderIds.Contains(i.PhotoFolderId)).ToArray(),_manualPhotoSelection,followScope:true);
                PublishManualFaceProjection();
            }
            else if(e.Key==Key.Escape)
            {
                _manualPhotoSelection.Clear();_manualPhotoSelectionModel.Reset();
                PublishManualFaceProjection();
            }
            else if(e.Key==Key.Enter&&_manualPhotoSelectionModel.FocusedId is long open)
                BrowseSurface_ImageOpened(BrowseSurface,new Controls.BrowseImageClickedEventArgs(open,ModifierKeys.None));
            else if(!ctrl&&e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            {
                var delta=e.Key switch{Key.Left=>-1,Key.Right=>1,Key.Up=>-BrowseSurface.VisibleColumnCount,_=>BrowseSurface.VisibleColumnCount};
                if(_manualPhotoSelectionModel.MoveFocus(delta,shift,_displayedBrowseIndex,_manualPhotoSelection,
                    BrowseSurface.HiddenFolderIds) is long id)
                {
                    PublishManualFaceProjection();ScrollGalleryImageIntoView(id);
                }
            }
            else if(!(ctrl&&e.Key is Key.C or Key.X or Key.V or Key.I)&&e.Key!=Key.Delete&&e.Key!=Key.F5)return;
            e.Handled=true;return;
        }
        if (e.Key==Key.F2 && Keyboard.Modifiers==ModifierKeys.None)
        {
            e.Handled=true;
            if (!e.IsRepeat && galleryHasFocus && _selectedImageIds.Count==1 && !FaceFileOperationsBlocked)
                _=RenameImageAsync(_selectedImageIds.Single());
            return;
        }
        if (ctrl && e.Key == Key.I)
        {
            GalleryInvertSelectionToggle.IsChecked =
                GalleryInvertSelectionToggle.IsChecked != true;
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.A)
        {
            if(galleryHasFocus&&(VirtualCollectionActive||AttributeFilterActive||_lastAppliedTagQuery.Length!=0||_gpsAreaFilterIds is not null))
            {
                _gallerySelection.SelectAll(GalleryActionScope(),_selectedImageIds);
                ApplyGallerySelection();
                e.Handled=true;return;
            }
            // The selected TREE item is authoritative, not the current scroll
            // position or last image under the mouse.
            if ((FoldersTree.SelectedItem as TreeViewItem)?.Tag is
                FolderTreeTag { PhotoFolderId: long folderId })
            {
                _gallerySelection.SelectFolder(folderId,
                    GalleryActionScope(), _selectedImageIds);
                ApplyGallerySelection();
                var offset = BrowseSurface.GetFolderOffset(folderId);
                if (offset.HasValue)
                    BrowseScrollViewer.ScrollToVerticalOffset(offset.Value);
                BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,
                    Math.Max(1, BrowseScrollViewer.ViewportHeight));
            }
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            _selectedImageIds.Clear();
            _gallerySelection.Reset();
            ApplyGallerySelection();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Delete && _selectedImageIds.Count != 0)
        {
            e.Handled = true;
            if(!e.IsRepeat&&!_infoSidebarBusy&&
                e.OriginalSource is DependencyObject origin&&
                FindInlineRenameAncestor<Controls.BrowseGallerySurface>(origin) is not null)
                _ = DeleteSelectedImagesAsync("GalleryDeleteKey");
            return;
        }
        if (ctrl && e.Key == Key.C)
        {
            _ = CopyGalleryFilesToClipboardAsync(cut: false);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.X)
        {
            _ = CopyGalleryFilesToClipboardAsync(cut: true);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.V)
        {
            _ = PasteGalleryFilesAsync();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F5)
        {
            _ = RefreshBrowseGalleryAsync(forceIndexReload: true);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter && _gallerySelection.FocusedId is long openId)
        {
            BrowseSurface_ImageOpened(BrowseSurface,
                new Controls.BrowseImageClickedEventArgs(openId, ModifierKeys.None));
            e.Handled = true;
            return;
        }
        if (!ctrl && e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            // The gallery owns a coherent keyboard selection just as Explorer.
            // Left/right move one image. Up/down follow gallery row geometry;
            // column count is measured by the gallery control.
            var delta = e.Key switch
            {
                Key.Left => -1,
                Key.Right => 1,
                Key.Up => -BrowseSurface.VisibleColumnCount,
                _ => BrowseSurface.VisibleColumnCount
            };
            var id = _gallerySelection.MoveFocus(delta, shift,
                GalleryActionScope(), _selectedImageIds, BrowseSurface.HiddenFolderIds);
            if (id is long selected)
            {
                ApplyGallerySelection();
                ScrollGalleryImageIntoView(selected);
            }
            e.Handled = true;
        }
    }

    private bool _suppressGalleryInvertToggle;
    private long? _invertedGallerySelectionFolderId;

    private void FileExit_Click(object sender, RoutedEventArgs e) => Close();

    private void ResetGalleryInvertSelectionToggle()
    {
        if (GalleryInvertSelectionToggle is null) return;
        _suppressGalleryInvertToggle = true;
        try { GalleryInvertSelectionToggle.IsChecked = false; }
        finally { _suppressGalleryInvertToggle = false; }
        _invertedGallerySelectionFolderId = null;
    }

    private void GalleryInvertSelectionToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressGalleryInvertToggle || !_browseInitialized) return;
        if (!InvertCurrentFolderSelection())
        {
            ResetGalleryInvertSelectionToggle();
            return;
        }
        _invertedGallerySelectionFolderId =
            (FoldersTree.SelectedItem as TreeViewItem)?.Tag is FolderTreeTag tag
                ? tag.PhotoFolderId : null;
    }

    // Reuse the original Ctrl+I selection operation; the toggle only
    // reflects whether the user last inverted this folder's selection.
    private bool InvertCurrentFolderSelection()
    {
        if ((FoldersTree.SelectedItem as TreeViewItem)?.Tag is not
            FolderTreeTag { PhotoFolderId: long folderId })
        {
            StatusText.Text = UiLanguage.T("Zum Invertieren einen Bildordner auswählen.");
            return false;
        }

        // Invert the WHOLE folder, not the currently filtered results.
        // This makes hidden originals selectable while topaz results are
        // still displayed; clearing the filter then reveals the selection.
        foreach (var image in _browseIndex.Where(item => item.PhotoFolderId == folderId))
        {
            if (!_selectedImageIds.Add(image.ImageId))
                _selectedImageIds.Remove(image.ImageId);
        }
        _gallerySelection.Reset();
        ApplyGallerySelection();
        StatusText.Text = UiLanguage.Format("{0:N0} Dateien ausgewählt (Ordner invertiert)", _selectedImageIds.Count);
        return true;
    }

    private static T? FindAncestor<T>(DependencyObject? element)
        where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T found) return found;
            element = System.Windows.Media.VisualTreeHelper.GetParent(element);
        }
        return null;
    }

    private void ScrollGalleryImageIntoView(long id)
    {
        if (BrowseSurface.GetImageAnchorOffset(id, 0) is not double y) return;
        var top = BrowseScrollViewer.VerticalOffset;
        var height = Math.Max(1, BrowseScrollViewer.ViewportHeight);
        if (y < top)
            BrowseScrollViewer.ScrollToVerticalOffset(y);
        else if (y + BrowseSurface.ThumbnailRowHeight > top + height)
            BrowseScrollViewer.ScrollToVerticalOffset(
                y + BrowseSurface.ThumbnailRowHeight - height);
    }
}
