using System.IO;
using System.Windows.Controls;
using PCasa.App.Services;
using PCasa.App.Models;

namespace PCasa.App;

public partial class MainWindow
{
    // One insertion policy for live scanner, Explorer and manual creation.
    // Keep existing WPF rows (and virtual anchors) in place.
    private void InsertPhysicalFolderRow(ItemsControl parent,TreeViewItem row)
    {
        if(row.Tag is not FolderTreeTag added)throw new ArgumentException("Expected physical folder.");
        var name=Path.GetFileName(Path.TrimEndingDirectorySeparator(added.FullPath));
        var index=parent.Items.Count;
        for(int i=0;i<parent.Items.Count;i++)
        {
            if(parent.Items[i] is not TreeViewItem {Tag:FolderTreeTag sibling})continue;
            var siblingName=Path.GetFileName(Path.TrimEndingDirectorySeparator(sibling.FullPath));
            if(StringComparer.CurrentCultureIgnoreCase.Compare(name,siblingName)>=0)continue;
            index=i;
            // Do not separate a virtual album placed immediately before this
            // physical sibling from its saved anchor.
            while(index>0&&parent.Items[index-1] is TreeViewItem preceding&&
                VirtualPlacementKey(preceding) is string key&&
                _appearance.VirtualAlbumPlacements.TryGetValue(key,out var placement)&&
                placement.Kind=="Before"&&
                (placement.AnchorId is long id&&id==sibling.PhotoFolderId||
                 string.Equals(placement.AnchorPath,sibling.FullPath,StringComparison.OrdinalIgnoreCase)))
                index--;
            break;
        }
        parent.Items.Insert(index,row);
    }

    /// <summary>
    /// Add a newly catalogued photo directory to the visible TreeView without
    /// rebuilding the gallery, changing its scroll anchor or selecting nodes.
    /// Called on the WPF dispatcher by the scanner's Progress callback AFTER
    /// the first photo in the directory is durably committed to SQLite.
    /// </summary>
    private void ShowScannedPhotoFolder(ScanProgress progress)
    {
        if (progress.DiscoveredPhotoFolderId is not long photoId ||
            progress.DiscoveredPhotoFolderPath is not string folderPath ||
            !_browseInitialized || HasCatalogTreeFolder(photoId) ||
            IsPendingFolderRemovalHidden(folderPath))
            return;

        var monitored = _dropTargetProjection
            .Select(entry => entry.Folder)
            .Where(root => FolderExclusionRules.IsAtOrBelow(
                folderPath, root.LocalPath))
            .OrderByDescending(root => root.LocalPath.Length)
            .FirstOrDefault();
        if (monitored is null) return;
        var item = FindFolderTreeItemByPath(FoldersTree, monitored.LocalPath);
        if (item is null) return;

        // The monitored root may itself directly contain images.
        if (string.Equals(FolderExclusionRules.Normalize(folderPath),
            FolderExclusionRules.Normalize(monitored.LocalPath),
            StringComparison.OrdinalIgnoreCase))
        {
            item.Tag = CreateFolderTreeTag(monitored.LocalPath, photoId);
            _folderTreeItems[photoId] = item;
            return;
        }

        foreach (var part in GetFolderPathHierarchy(folderPath))
        {
            if (!FolderExclusionRules.IsAtOrBelow(part.FullPath, monitored.LocalPath) ||
                string.Equals(FolderExclusionRules.Normalize(part.FullPath),
                    FolderExclusionRules.Normalize(monitored.LocalPath),
                    StringComparison.OrdinalIgnoreCase))
                continue;

            MaterializeFolderChildren(item);
            var next = item.Items.OfType<TreeViewItem>().FirstOrDefault(child =>
                child.Tag is FolderTreeTag tag &&
                string.Equals(tag.FullPath, part.FullPath,
                    StringComparison.OrdinalIgnoreCase));
            var atImageFolder = string.Equals(
                FolderExclusionRules.Normalize(part.FullPath),
                FolderExclusionRules.Normalize(folderPath),
                StringComparison.OrdinalIgnoreCase);
            if (next is null)
            {
                next = new TreeViewItem
                {
                    Header = part.DisplayName,
                    Tag = CreateFolderTreeTag(part.FullPath,
                        atImageFolder ? photoId : null)
                };
                System.Windows.Controls.ToolTipService.SetIsEnabled(next, false);
                // Sorting remains consistent with the full rebuild and the
                // gallery's single authoritative folder order.
                InsertPhysicalFolderRow(item,next);
                // Folder discovery never owns expansion state. Newly
                // discovered children remain under the user's existing node.
            }
            else if (atImageFolder)
            {
                next.Tag = CreateFolderTreeTag(part.FullPath, photoId);
            }
            item = next;
        }
        _folderTreeItems[photoId] = item;
    }
}
