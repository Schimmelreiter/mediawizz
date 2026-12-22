using System.Text;
using System.Text.RegularExpressions;

namespace MediaWizz;

/// <summary>What a folder layout describes: movies (one per folder) or loose clips.</summary>
public enum ContentKind
{
    Movie,
    Clips,
}

/// <summary>
/// One folder pattern from the settings, relative to a watched root, e.g.
/// "&lt;Genre&gt;\&lt;Series&gt;\&lt;Movie&gt;". A segment may mix text and placeholders,
/// e.g. "&lt;Genre&gt; (&lt;Label&gt;)". Placeholder names are free; Genre, Series and
/// Movie have a meaning, all others are kept as values for later rules.
/// </summary>
public sealed class Layout
{
    public string Pattern { get; set; } = "";
    public ContentKind Kind { get; set; } = ContentKind.Movie;
    public bool GenreAsTag { get; set; } = true;
    public bool SeriesAsTag { get; set; } = true;
}

public sealed record LayoutMatch(
    Layout Layout,
    IReadOnlyDictionary<string, string> Values,
    string? MovieFolder,
    string? PartFolder)
{
    public string? Genre => Values.GetValueOrDefault("Genre");
    public string? Series => Values.GetValueOrDefault("Series");
    public string? Movie => Values.GetValueOrDefault("Movie");

    /// <summary>Tags the layout gives a file automatically.</summary>
    public IEnumerable<string> AutomaticTags()
    {
        if (Layout.GenreAsTag && Genre is { Length: > 0 } g)
            yield return g;
        if (Layout.SeriesAsTag && Series is { Length: > 0 } s)
            yield return s;
    }
}

/// <summary>Finds the layout a file belongs to. The first matching pattern wins.</summary>
public sealed class FolderLayout
{
    private readonly List<(Layout Layout, Regex[] Segments, string[] Names)> _compiled = [];
    private readonly Regex[] _parts;

    public FolderLayout(IEnumerable<Layout> layouts, IEnumerable<string> partFolders)
    {
        foreach (var layout in layouts)
        {
            var (segments, names) = Compile(layout.Pattern);
            _compiled.Add((layout, segments, names));
        }
        _parts = partFolders.Select(Wildcard).ToArray();
    }

    /// <summary>Checks a pattern and returns what is wrong with it, or null.</summary>
    public static string? Validate(Layout layout)
    {
        try
        {
            var (segments, names) = Compile(layout.Pattern);
            if (segments.Length == 0)
                return $"'{layout.Pattern}': empty pattern";
            if (names.Length != names.Distinct(StringComparer.OrdinalIgnoreCase).Count())
                return $"'{layout.Pattern}': a placeholder appears twice";
            if (layout.Kind == ContentKind.Movie && !names.Contains("Movie", StringComparer.OrdinalIgnoreCase))
                return $"'{layout.Pattern}': a movie pattern needs <Movie>";
            return null;
        }
        catch (ArgumentException e)
        {
            return $"'{layout.Pattern}': {e.Message}";
        }
    }

    /// <summary>
    /// Matches the folder of a file, given relative to its root
    /// (e.g. "Drama\Serie 3\CD1"). Part folders (CD1, VIDEO_TS …) at the end
    /// belong to the movie above them. A movie pattern only matches the exact
    /// depth; a clips pattern matches the folder that holds the files.
    /// </summary>
    public LayoutMatch? Match(string relativeFolder)
    {
        var segments = relativeFolder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var partStart = segments.Length;
        while (partStart > 0 && _parts.Any(p => p.IsMatch(segments[partStart - 1])))
            partStart--;

        foreach (var (layout, patterns, names) in _compiled)
        {
            var depth = layout.Kind == ContentKind.Movie ? partStart : segments.Length;
            if (depth != patterns.Length)
                continue;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var ok = true;
            for (var i = 0; i < patterns.Length && ok; i++)
            {
                var m = patterns[i].Match(segments[i]);
                if (!m.Success)
                {
                    ok = false;
                    break;
                }
                foreach (var name in names)
                {
                    if (m.Groups[name].Success)
                        values[name] = m.Groups[name].Value.Trim();
                }
            }
            if (!ok)
                continue;
            string? movieFolder = null, partFolder = null;
            if (layout.Kind == ContentKind.Movie)
            {
                movieFolder = string.Join('\\', segments.Take(partStart));
                partFolder = partStart < segments.Length ? string.Join('\\', segments.Skip(partStart)) : null;
            }
            return new LayoutMatch(layout, values, movieFolder, partFolder);
        }
        return null;
    }

    private static (Regex[] Segments, string[] Names) Compile(string pattern)
    {
        var names = new List<string>();
        var segments = new List<Regex>();
        foreach (var segment in pattern.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            var regex = new StringBuilder("^");
            var rest = segment;
            while (rest.Length > 0)
            {
                var open = rest.IndexOf('<');
                if (open < 0)
                {
                    regex.Append(WildcardText(rest));
                    break;
                }
                var close = rest.IndexOf('>', open);
                if (close < 0)
                    throw new ArgumentException("'<' without '>'");
                regex.Append(WildcardText(rest[..open]));
                var name = rest[(open + 1)..close].Trim();
                if (!Regex.IsMatch(name, "^[A-Za-z][A-Za-z0-9]*$"))
                    throw new ArgumentException($"placeholder <{name}> must be a plain word");
                names.Add(name);
                // Lazy, so that "<Genre> (<Label>)" leaves the brackets to the label.
                regex.Append("(?<").Append(name).Append(">.+?)");
                rest = rest[(close + 1)..];
            }
            regex.Append('$');
            segments.Add(new Regex(regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        }
        return (segments.ToArray(), names.ToArray());
    }

    private static string WildcardText(string text) =>
        Regex.Escape(text).Replace(@"\*", ".*").Replace(@"\?", ".");

    private static Regex Wildcard(string text) =>
        new("^" + WildcardText(text) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
