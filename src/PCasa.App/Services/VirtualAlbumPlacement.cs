namespace PCasa.App.Services;

// Physical anchors describe presentation only. The stable catalog folder
// ID survives renames; path is a fallback for synthetic/offline ancestors.
// Legacy positions retain the previous grouped-root presentation.
public sealed record VirtualAlbumPlacement(string Kind="Legacy",string? AnchorPath=null,long? AnchorId=null,long Order=0)
{
    public string? ResolvePath(IReadOnlyDictionary<long,string> paths)
        =>AnchorId is long id&&paths.TryGetValue(id,out var path)?path:AnchorPath;
}
