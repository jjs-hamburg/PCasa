using System.IO;
using PCasa.App.Models;

namespace PCasa.App.Services;

// A keep mark is not the normal gallery selection (which is also used by
// Delete, Drag & Drop and metadata operations).
public sealed class DuplicateKeepSelection
{
    private Dictionary<long, BrowseThumbnailIndexEntry[]> _groups = new();
    private Dictionary<long, BrowseThumbnailIndexEntry> _entries = new();
    private readonly HashSet<long> _kept = new();
    private readonly HashSet<long> _touchedGroups = new();
    private readonly HashSet<long> _deleteAll = new();

    public IReadOnlySet<long> Kept => _kept;
    public void Clear()
    {
        _kept.Clear();
        _touchedGroups.Clear();
        _deleteAll.Clear();
    }

    private static bool SameRevision(BrowseThumbnailIndexEntry a, BrowseThumbnailIndexEntry b) =>
        a.ImageId == b.ImageId && a.FileSize == b.FileSize &&
        a.ModifiedUtcTicks == b.ModifiedUtcTicks &&
        string.Equals(a.DuplicateDetail, b.DuplicateDetail, StringComparison.OrdinalIgnoreCase);

    public void Publish(IReadOnlyList<BrowseThumbnailIndexEntry> entries)
    {
        var groups = entries.Where(x => x.DuplicateGroupId != 0)
            .GroupBy(x => x.DuplicateGroupId).Where(g => g.Count() > 1)
            .ToDictionary(g => g.Key, g => g.ToArray());
        var next = groups.Values.SelectMany(g => g).ToDictionary(e => e.ImageId);
        var retained = new HashSet<long>();
        var touched = new HashSet<long>();
        var all = new HashSet<long>();
        foreach (var group in groups.Values)
        {
            // Deletion can change the minimum-ID group key. A remaining
            // subset may retain its marks, but new or modified members
            // must never become implicit deletion candidates.
            var first = group[0];
            if (!_entries.TryGetValue(first.ImageId, out var previous) ||
                !_touchedGroups.Contains(previous.DuplicateGroupId) ||
                !group.All(e => _entries.TryGetValue(e.ImageId, out var old) &&
                    old.DuplicateGroupId == previous.DuplicateGroupId && SameRevision(old, e)))
                continue;
            touched.Add(first.DuplicateGroupId);
            if(_deleteAll.Contains(previous.DuplicateGroupId))all.Add(first.DuplicateGroupId);
            foreach (var entry in group)
                if (_kept.Contains(entry.ImageId)) retained.Add(entry.ImageId);
        }
        _kept.Clear();
        _kept.UnionWith(retained);
        _touchedGroups.Clear();
        _touchedGroups.UnionWith(touched);
        _deleteAll.Clear();
        _deleteAll.UnionWith(all);
        _entries = next;
        _groups = groups;
    }

    public void Toggle(long id)
    {
        if (!_entries.TryGetValue(id, out var entry)) return;
        _touchedGroups.Add(entry.DuplicateGroupId);
        _deleteAll.Remove(entry.DuplicateGroupId);
        if (!_kept.Remove(id)) _kept.Add(id);
    }

    public void ToggleDeleteAll(long groupId)
    {
        if(!_groups.TryGetValue(groupId,out var group))return;
        if(_deleteAll.Remove(groupId)){_touchedGroups.Remove(groupId);return;}
        _kept.ExceptWith(group.Select(e=>e.ImageId));
        _touchedGroups.Add(groupId);_deleteAll.Add(groupId);
    }

    private static string? DirectoryOf(BrowseThumbnailIndexEntry entry)
        => string.IsNullOrWhiteSpace(entry.DuplicateDetail) ? null : Path.GetDirectoryName(entry.DuplicateDetail);

    public string[] Directories() => _entries.Values.Select(DirectoryOf)
        .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(x => x,StringComparer.OrdinalIgnoreCase).ToArray();

    public void SelectDirectories(IEnumerable<string> directories)
    {
        var selected = directories.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (groupId,group) in _groups)
        {
            if (_touchedGroups.Contains(groupId)) continue;
            var candidates = group.Where(entry => DirectoryOf(entry) is string directory &&
                selected.Contains(directory)).ToArray();
            if (candidates.Length == 0) continue;
            _kept.UnionWith(candidates.Select(entry => entry.ImageId));
            _touchedGroups.Add(groupId);
        }
    }

    public void SelectShortestNames()
    {
        foreach (var (groupId, group) in _groups)
        {
            if (_touchedGroups.Contains(groupId)) continue;
            var shortest = group.Min(e => e.FileName.Length);
            var candidates = group.Where(e => e.FileName.Length == shortest).Take(2).ToArray();
            if (candidates.Length != 1) continue;
            _kept.Add(candidates[0].ImageId);
            _touchedGroups.Add(groupId);
        }
    }

    public sealed record Deletion(BrowseThumbnailIndexEntry Target, BrowseThumbnailIndexEntry? Survivor);
    public Deletion[] Plan()
    {
        var result = new List<Deletion>();
        foreach (var id in _touchedGroups)
        {
            if (!_groups.TryGetValue(id, out var group)) continue;
            if(_deleteAll.Contains(id))
            {
                if(group.All(e=>!string.IsNullOrWhiteSpace(e.DuplicateDetail)))
                    result.AddRange(group.Select(e=>new Deletion(e,null)));
                continue;
            }
            var survivor = group.FirstOrDefault(e => _kept.Contains(e.ImageId));
            if (survivor is null || string.IsNullOrWhiteSpace(survivor.DuplicateDetail)) continue;
            foreach (var entry in group)
                if (!_kept.Contains(entry.ImageId) && !string.IsNullOrWhiteSpace(entry.DuplicateDetail) &&
                    !string.Equals(entry.DuplicateDetail, survivor.DuplicateDetail, StringComparison.OrdinalIgnoreCase))
                    result.Add(new(entry, survivor));
        }
        return result.ToArray();
    }
}

