namespace MediaWizz;

/// <summary>
/// Translates between the logical paths under the watched roots (e.g.
/// E:\Media\Videos\Drama\Film.avi) and the physical places the junctions
/// point to (e.g. G:\Videos\Drama\Film.avi). The database keys files by the
/// logical path, so moving a genre to another volume and pointing the junction
/// there keeps every record.
/// </summary>
public sealed class LibraryPaths
{
    private readonly List<(string Logical, string Physical)> _links = [];
    private readonly HashSet<string> _excluded;

    public LibraryPaths(IEnumerable<string> excludedNames)
    {
        _excluded = new HashSet<string>(excludedNames, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<(string Logical, string Physical)> Links => _links;

    /// <summary>Adds a mapping. A root that is not a junction maps to itself.</summary>
    public void Add(string logical, string physical)
    {
        logical = Trim(logical);
        physical = Trim(physical);
        _links.RemoveAll(l => Same(l.Logical, logical));
        _links.Add((logical, physical));
        // Longest physical prefix first, so nested junctions win over their parent.
        _links.Sort((a, b) => b.Physical.Length.CompareTo(a.Physical.Length));
    }

    /// <summary>
    /// Drops links that lead to a place another link already covers (a second
    /// view such as Movies\Genre -> Genres\Genre\Movies), and links whose target
    /// lies in an excluded folder, so that every file is known once.
    /// </summary>
    public static IReadOnlyList<RootLink> Distinct(IReadOnlyList<RootLink> links, IEnumerable<string> excludedNames)
    {
        var names = new LibraryPaths(excludedNames);
        var kept = new List<RootLink>();
        // Shortest target first: the widest link is kept. For the same target the
        // one closest to it, i.e. the longest logical path, stays.
        foreach (var link in links
                     .Where(l => !names.IsExcludedFolder(l.Physical) && !names.IsExcludedFolder(l.Logical))
                     .OrderBy(l => Trim(l.Physical).Length)
                     .ThenByDescending(l => l.Logical.Length)
                     .ThenBy(l => l.Logical, StringComparer.OrdinalIgnoreCase))
        {
            if (!kept.Any(k => IsUnder(Trim(link.Physical), Trim(k.Physical))))
                kept.Add(link);
        }
        return kept;
    }

    /// <summary>Logical path for a physical one, or null when it lies outside every root.</summary>
    public string? ToLogical(string physicalPath)
    {
        physicalPath = Trim(physicalPath);
        foreach (var (logical, physical) in _links)
        {
            if (IsUnder(physicalPath, physical))
                return Join(logical, physicalPath[physical.Length..]);
        }
        return null;
    }

    /// <summary>Physical path for a logical one, or null when it lies outside every root.</summary>
    public string? ToPhysical(string logicalPath)
    {
        logicalPath = Trim(logicalPath);
        foreach (var (logical, physical) in _links.OrderByDescending(l => l.Logical.Length))
        {
            if (IsUnder(logicalPath, logical))
                return Join(physical, logicalPath[logical.Length..]);
        }
        return null;
    }

    /// <summary>True when any folder in the path has an excluded name (e.g. a genre to skip).</summary>
    public bool IsExcluded(string path) =>
        Trim(path).Split('\\', '/').SkipLast(1).Any(_excluded.Contains);

    /// <summary>True when the folder itself or one above it has an excluded name.</summary>
    public bool IsExcludedFolder(string folder) =>
        Trim(folder).Split('\\', '/').Any(_excluded.Contains);

    public static bool IsUnder(string path, string folder) =>
        path.Length >= folder.Length
        && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
        && (path.Length == folder.Length || folder[^1] is '\\' or '/' || path[folder.Length] is '\\' or '/');

    private static string Join(string folder, string rest)
    {
        rest = rest.TrimStart('\\', '/');
        if (rest.Length == 0)
            return folder;
        return folder[^1] is '\\' or '/' ? folder + rest : folder + "\\" + rest;
    }

    public static bool Same(string a, string b) => string.Equals(Trim(a), Trim(b), StringComparison.OrdinalIgnoreCase);

    private static string Trim(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)
            && !path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            path = path[4..];
        return path.Length > 3 ? path.TrimEnd('\\', '/') : path;
    }
}
