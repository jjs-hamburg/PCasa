using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;
using System.IO;
using System.Windows.Controls;

namespace PCasa.App;

public partial class MainWindow
{
    // Section identities are presentation-only. Never substitute them for
    // an image's actual catalog ID, PhotoFolderId or filesystem path.
    private readonly Dictionary<string,long> _virtualGalleryKeys=new(StringComparer.Ordinal);
    private readonly Dictionary<long,string> _virtualGalleryIds=new();
    private long _nextVirtualGalleryId;
    private long VirtualGalleryId(string key)
    {
        lock(_virtualGalleryKeys)
        {
            if(_virtualGalleryKeys.TryGetValue(key,out var id))return id;
            id=--_nextVirtualGalleryId;
            _virtualGalleryKeys[key]=id;_virtualGalleryIds[id]=key;return id;
        }
    }

    private string? VirtualGalleryKey(long id)
    {lock(_virtualGalleryKeys)return _virtualGalleryIds.GetValueOrDefault(id);}

    private long? CurrentVirtualGallerySection => _virtualFolderId is {Length:>0} folder
        ?VirtualGalleryId("folder:"+folder):_virtualFavoriteFolder is long favorite
            ?VirtualGalleryId("favorite:"+favorite):null;

    private bool IntegratedVirtualGallery => _appearance.VirtualFoldersEnabled&&
        !_peopleWorkspace&&_manualFaceReviewImages is null&&!CaptureTransferActive&&CurrentAttributeFilter!="People"&&!IsDuplicateAttribute(CurrentAttributeFilter);

    private void ActivateGallerySection(long section)
    {
        if(_peopleWorkspace||_manualFaceReviewImages is not null||!IntegratedVirtualGallery)return;
        var previous=CurrentVirtualGallerySection;
        bool wasVirtual=VirtualCollectionActive;
        if(section<0&&VirtualGalleryKey(section) is string key)
        {
            if(key.StartsWith("folder:",StringComparison.Ordinal))
            {_virtualFolderId=key[7..];_virtualFavoriteFolder=null;_activePhotoFolderId=null;}
            else if(key.StartsWith("favorite:",StringComparison.Ordinal)&&long.TryParse(key[9..],out var source))
            {_virtualFolderId=null;_virtualFavoriteFolder=source;_activePhotoFolderId=null;}
        }
        else if(section>0){ClearVirtualFavoriteScope();_activePhotoFolderId=section;}
        // Never combine a selection of virtual references with physical
        // deletion/move intent. Changing the active section ends that selection.
        if((previous!=CurrentVirtualGallerySection||wasVirtual!=VirtualCollectionActive)&&_selectedImageIds.Count>0)
        {_selectedImageIds.Clear();_gallerySelection.Reset();ApplyGallerySelection();}
    }

    private IReadOnlyList<BrowseThumbnailIndexEntry>? _galleryScopeBaseline;
    private IReadOnlyList<BrowseThumbnailIndexEntry> _physicalGalleryScope=[];
    private IReadOnlyList<BrowseThumbnailIndexEntry> _generalGalleryScope=[];
    private Dictionary<long,BrowseThumbnailIndexEntry[]> _virtualGalleryScopes=new();

    private IReadOnlyList<BrowseThumbnailIndexEntry> GalleryActionScope()
    {
        if(!IntegratedVirtualGallery)return _displayedBrowseIndex;
        if(!ReferenceEquals(_galleryScopeBaseline,_displayedBrowseIndex))
        {
            _galleryScopeBaseline=_displayedBrowseIndex;
            _virtualGalleryScopes=_displayedBrowseIndex.Where(e=>e.VirtualSectionId.HasValue)
                .GroupBy(e=>e.VirtualSectionId!.Value).ToDictionary(g=>g.Key,g=>g.ToArray());
            _physicalGalleryScope=_virtualGalleryScopes.Count==0?_displayedBrowseIndex:
                _displayedBrowseIndex.Where(e=>e.VirtualSectionId is null).ToArray();
            _generalGalleryScope=_virtualGalleryScopes.Values.SelectMany(x=>x)
                .Where(e=>!e.VirtualFavorite).DistinctBy(e=>e.ImageId).ToArray();
        }
        if(CurrentVirtualGallerySection is long section)
            return _virtualGalleryScopes.TryGetValue(section,out var rows)?rows:[];
        return _virtualFolderId is not null?_generalGalleryScope:_physicalGalleryScope;
    }

    private bool ScrollToVirtualGallerySection(string key)
    {
        long id=VirtualGalleryId(key);
        if(BrowseSurface.GetFolderOffset(id) is not double offset)return false;
        MarkExplicitGalleryNavigation(id);
        ScrollToExplicitGalleryFolder(id,offset);
        _activePhotoFolderId=null;
        return true;
    }

    private bool ScrollToVirtualFolderTree(TreeViewItem? row)
    {
        if(row is null)return false;
        if(row.Tag is VirtualFolderTag tag&&tag.Id.Length>0&&ScrollToVirtualGallerySection("folder:"+tag.Id))return true;
        if(row.Tag is VirtualFavoriteTag favorite&&ScrollToVirtualGallerySection("favorite:"+favorite.SourceId))return true;
        foreach(var child in row.Items.OfType<TreeViewItem>())
            if(ScrollToVirtualFolderTree(child))return true;
        return false;
    }

    // One projection, one scrollbar and one page cache. Virtual albums
    // reference the same immutable thumbnail data and real image IDs.
    private IReadOnlyList<BrowseThumbnailIndexEntry> ProjectVirtualGallery(
        IReadOnlyList<BrowseThumbnailIndexEntry> physical,IReadOnlyList<PhotoFolderSummary> folders,
        bool hasGeneral,FavoriteRepository.Folder[] favoriteFolders,IReadOnlySet<long> favorites,
        string displayMode,string position,string? anchor,string placement,IReadOnlyDictionary<string,VirtualAlbumPlacement> albumPlacements,CancellationToken token)
    {
        if(!hasGeneral&&favoriteFolders.Length==0)return physical;
        var general=new List<(string Id,List<BrowseThumbnailIndexEntry> Rows)>();
        if(hasGeneral)
        {
            var byId=new Dictionary<long,(BrowseThumbnailIndexEntry Entry,int Ordinal)>(physical.Count);
            for(int i=0;i<physical.Count;i++)byId.TryAdd(physical[i].ImageId,(physical[i],i));
            var repo=new VirtualFolderRepository(_database);
            var memberships=repo.ReadGalleryMemberships(token);
            var children=repo.ReadFolders().ToLookup(f=>f.ParentId??"");
            IEnumerable<VirtualFolderRepository.Folder> Ordered(string parent)=>children[parent]
                .OrderBy(f=>albumPlacements.GetValueOrDefault(f.Id)?.Order??0)
                .ThenBy(f=>f.Name,StringComparer.CurrentCultureIgnoreCase);
            void Visit(VirtualFolderRepository.Folder folder,List<BrowseThumbnailIndexEntry> rows)
            {
                token.ThrowIfCancellationRequested();
                if(memberships.TryGetValue(folder.Id,out var ids))
                {
                    var section=VirtualGalleryId("folder:"+folder.Id);
                    rows.AddRange(ids.Where(byId.ContainsKey).Select(id=>byId[id])
                        .OrderBy(x=>x.Ordinal).Select(x=>x.Entry with
                        {VirtualSectionId=section,VirtualSectionTitle=folder.Name}));
                }
                foreach(var child in Ordered(folder.Id))Visit(child,rows);
            }
            foreach(var root in Ordered("")){var rows=new List<BrowseThumbnailIndexEntry>();Visit(root,rows);general.Add((root.Id,rows));}
        }

        var groups=physical.GroupBy(e=>e.PhotoFolderId).Select(g=>(Id:g.Key,Rows:g.ToArray())).ToArray();
        var paths=folders.ToDictionary(f=>f.Id,f=>f.LocalPath);
        var inserts=new Dictionary<int,List<BrowseThumbnailIndexEntry>>();
        void Insert(int at,IEnumerable<BrowseThumbnailIndexEntry> rows)
        {
            if(!inserts.TryGetValue(at,out var list))inserts[at]=list=[];
            list.AddRange(rows);
        }
        int Gap(string? path,bool before)
        {
            if(string.IsNullOrEmpty(path))return before?0:groups.Length;
            var exact=Array.FindIndex(groups,g=>string.Equals(paths.GetValueOrDefault(g.Id),path,StringComparison.OrdinalIgnoreCase));
            if(exact>=0&&before)return exact;
            var indices=Enumerable.Range(0,groups.Length).Where(i=>paths.TryGetValue(groups[i].Id,out var p)&&
                FolderExclusionRules.IsAtOrBelow(p,path)).ToArray();
            return indices.Length==0?groups.Length:before?indices[0]:indices[^1]+1;
        }
        var virtualRuns=new List<(int Gap,long Order,List<BrowseThumbnailIndexEntry> Rows)>();
        foreach(var (id,rows) in general)
        {
            var album=albumPlacements.GetValueOrDefault(id);
            int at=displayMode=="Top"?0:displayMode=="Bottom"?groups.Length:album is not null&&album.Kind!="Legacy"?Gap(album.ResolvePath(paths),album.Kind=="Before"):
                position=="Top"?0:position=="Free"?Gap(anchor,placement=="Before"):groups.Length;
            virtualRuns.Add((at,album?.Order??0,rows));
        }
        var groupById=groups.ToDictionary(g=>g.Id,g=>g.Rows);
        foreach(var favorite in favoriteFolders.OrderBy(f=>f.TargetPath,StringComparer.CurrentCultureIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            if(!groupById.TryGetValue(favorite.SourceId,out var rows))continue;
            var source=favorite.SourcePath??paths.GetValueOrDefault(favorite.SourceId);
            if(source is null)continue;
            var name=favorite.CustomRoot is not null&&favorite.TargetPath is not null?Path.GetFileName(favorite.TargetPath):
                Path.GetFileName(Path.TrimEndingDirectorySeparator(source))+favorite.Suffix;
            var section=VirtualGalleryId("favorite:"+favorite.SourceId);
            var pos=albumPlacements.GetValueOrDefault("favorite:"+favorite.SourceId);
            virtualRuns.Add((displayMode=="Top"?0:displayMode=="Bottom"?groups.Length:Gap(pos?.ResolvePath(paths)??favorite.CustomRoot??source,pos?.Kind=="Before"),
                displayMode is "Top" or "Bottom"?long.MaxValue:pos?.Order??long.MaxValue,
                rows.Where(e=>favorites.Contains(e.ImageId)).Select(e=>e with
                {VirtualSectionId=section,VirtualSectionTitle=name,VirtualFavorite=true}).ToList()));
        }
        foreach(var run in virtualRuns.OrderBy(r=>r.Order))Insert(run.Gap,run.Rows);
        if(inserts.Values.All(x=>x.Count==0))return physical;
        var result=new List<BrowseThumbnailIndexEntry>(physical.Count+inserts.Values.Sum(x=>x.Count));
        for(int i=0;i<=groups.Length;i++)
        {
            if(inserts.TryGetValue(i,out var entries))result.AddRange(entries);
            if(i<groups.Length)result.AddRange(groups[i].Rows);
        }
        return result;
    }
}
