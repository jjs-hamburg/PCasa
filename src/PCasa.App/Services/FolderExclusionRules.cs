using System.IO;
using PCasa.App.Data;
using PCasa.App.Models;

namespace PCasa.App.Services;

/// <summary>
/// Exact directory boundaries matter: excluding C:\Photos\A must never
/// exclude C:\Photos\Albums. Rules apply equally to mapped drives and UNC.
/// The scanner loads the rules at the start of each run.
/// </summary>
public static class FolderExclusionRules
{
    public static string Normalize(string path)
        => Path.TrimEndingDirectorySeparator(
            CatalogPathPolicy.NormalizeSeparators(Path.GetFullPath(path)));

    public static bool IsAtOrBelow(string path, string root)
    {
        var p = Normalize(path);
        var r = Normalize(root);
        return string.Equals(p, r, StringComparison.OrdinalIgnoreCase) ||
            p.StartsWith(r.EndsWith(Path.DirectorySeparatorChar) ? r : r + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    // A nested monitored root owns its own subtree. Never allow an outer
    // root to override an inner root's exclusion rule or generation guard.
    public static MonitoredFolder? FindOwner(
        string path, IEnumerable<MonitoredFolder> monitoredRoots)
        => monitoredRoots
            .Where(root => IsAtOrBelow(path, root.LocalPath))
            .OrderByDescending(root => Normalize(root.LocalPath).Length)
            .FirstOrDefault();

    // Resolve a displayed hierarchy node to the actual registered scan scopes.
    // No registration, disk access, or traversal of unmonitored ancestors.
    public static string[] ManualScanTargets(string path,
        IReadOnlyList<(MonitoredFolder Folder, IReadOnlyList<string> ExcludedPaths,
            IReadOnlyList<string> IncludedPaths)> configuration)
    {
        var scope = Normalize(path);
        var roots = configuration.Select(x => x.Folder).ToArray();
        var owner = FindOwner(scope, roots);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in configuration)
        {
            var root = entry.Folder;
            string candidate;
            if (IsAtOrBelow(root.LocalPath, scope)) candidate = Normalize(root.LocalPath);
            else if (owner?.Id == root.Id) candidate = scope;
            else continue;
            if (!IsExcluded(candidate, entry.ExcludedPaths, entry.IncludedPaths))
                targets.Add(candidate);
            else
            {
                // A re-included subtree below an excluded structural node
                // is a valid target, but the excluded ancestor is not.
                foreach (var included in entry.IncludedPaths
                    .Where(x => IsAtOrBelow(x, candidate))
                    .OrderBy(x => Normalize(x).Length))
                {
                    if (FindOwner(included, roots)?.Id != root.Id ||
                        IsExcluded(included, entry.ExcludedPaths, entry.IncludedPaths) ||
                        targets.Any(x => IsAtOrBelow(included, x) && FindOwner(x, roots)?.Id == root.Id))
                        continue;
                    targets.Add(Normalize(included));
                }
            }
        }
        return targets.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // The most specific stored rule wins. This allows a child to be
    // deliberately included inside an excluded ancestor (and vice versa).
    public static bool IsExcluded(
        string path, IReadOnlyCollection<string> exclusions,
        IReadOnlyCollection<string>? inclusions = null)
    {
        var normalized = Normalize(path);
        var deepest = -1;
        var excluded = false;
        foreach (var rule in exclusions)
        {
            var root = Normalize(rule);
            if (root.Length > deepest && IsAtOrBelow(normalized, root))
            {
                deepest = root.Length;
                excluded = true;
            }
        }
        if (inclusions is not null)
        {
            foreach (var rule in inclusions)
            {
                var root = Normalize(rule);
                if (root.Length > deepest && IsAtOrBelow(normalized, root))
                {
                    deepest = root.Length;
                    excluded = false;
                }
            }
        }
        return excluded;
    }

    // An excluded ancestor still needs minimal DIRECTORY traversal when
    // a specifically re-included descendant is reachable below it.
    public static bool MayContainIncludedDescendant(
        string directory, IReadOnlyCollection<string> inclusions)
        => inclusions.Any(path => IsAtOrBelow(path, directory));
}
