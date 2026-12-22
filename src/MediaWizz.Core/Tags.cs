using System.Text;

namespace MediaWizz;

public enum TagKind
{
    Genre,

    /// <summary>A finer distinction within a genre; names it in <see cref="TagEntry.Parent"/>.</summary>
    Term,
    Performer,
    Studio,
    Series,
    Free,
}

/// <summary>One word of the vocabulary. Files only ever carry <see cref="Name"/>; synonyms lead to it.</summary>
public sealed class TagEntry
{
    public string Name { get; set; } = "";
    public TagKind Kind { get; set; } = TagKind.Free;
    public string Parent { get; set; } = "";
    public List<string> Synonyms { get; set; } = [];
}

public enum NfoMode
{
    Off,

    /// <summary>Only add to an .nfo that is there. A file with little in it keeps Kodi and Plex from looking a movie up online.</summary>
    Update,
    Create,
}

public sealed class TagSettings
{
    public List<TagEntry> Vocabulary { get; set; } = [];

    /// <summary>Keep the tags in the NTFS stream "xdg.tags" of the file as well.</summary>
    public bool Stream { get; set; } = true;

    /// <summary>Keep the tags in descript.ion as well, where Take Command and file managers show them.</summary>
    public bool Descript { get; set; } = true;

    /// <summary>movie.nfo for Kodi and Plex; movies only.</summary>
    public NfoMode Nfo { get; set; } = NfoMode.Create;

    internal IEnumerable<string> Normalise()
    {
        Vocabulary = (Vocabulary ?? []).Where(e => e is not null).ToList();
        var problems = new List<string>();
        var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in Vocabulary)
        {
            e.Name = Tag.Clean(e.Name);
            e.Parent = Tag.Clean(e.Parent);
            e.Synonyms = Tag.Distinct((e.Synonyms ?? []).Select(Tag.Clean).Where(s => !Tag.Same(s, e.Name)));
        }
        Vocabulary.RemoveAll(e => e.Name.Length == 0);
        Vocabulary = Vocabulary.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var e in Vocabulary)
        {
            foreach (var word in e.Synonyms.Prepend(e.Name))
            {
                if (!taken.TryAdd(word, e.Name))
                    problems.Add($"tag '{word}' belongs to both '{taken[word]}' and '{e.Name}'");
            }
        }
        foreach (var e in Vocabulary.Where(e => e.Parent.Length > 0))
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { e.Name };
            var above = e.Parent;
            while (above.Length > 0)
            {
                var parent = Vocabulary.FirstOrDefault(x => Tag.Same(x.Name, above));
                if (parent is null)
                {
                    problems.Add($"tag '{e.Name}': '{above}' is not in the vocabulary");
                    break;
                }
                if (!seen.Add(parent.Name))
                {
                    problems.Add($"tag '{e.Name}' lies below itself");
                    break;
                }
                above = parent.Parent;
            }
        }
        return problems;
    }
}

/// <summary>Rules for a single tag, the same as those of VideoTags.</summary>
public static class Tag
{
    public const string Forbidden = ";,[]\"";

    public static string Clean(string? text)
    {
        var o = new StringBuilder();
        foreach (var c in text ?? "")
        {
            if (char.IsWhiteSpace(c))
            {
                if (o.Length > 0 && o[^1] != ' ')
                    o.Append(' ');
            }
            else if (!char.IsControl(c) && !Forbidden.Contains(c))
            {
                o.Append(c);
            }
        }
        return o.ToString().Trim();
    }

    public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static List<string> Distinct(IEnumerable<string> tags) =>
        tags.Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Alphabetical and without duplicates, the order they have everywhere.</summary>
    public static List<string> Sort(IEnumerable<string> tags) => Distinct(tags).Order(StringComparer.CurrentCultureIgnoreCase).ToList();

    public static bool SameSet(IReadOnlyCollection<string> a, IReadOnlyCollection<string> b) =>
        a.Count == b.Count && a.All(t => b.Contains(t, StringComparer.OrdinalIgnoreCase));

    /// <summary>Tags from a text that separates them with commas, semicolons or lines.</summary>
    public static List<string> Split(string? text) =>
        Distinct((text ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Select(Clean));
}

/// <summary>Looks words up in the vocabulary.</summary>
public sealed class Vocabulary
{
    private readonly Dictionary<string, TagEntry> _words = new(StringComparer.OrdinalIgnoreCase);

    public Vocabulary(IEnumerable<TagEntry> entries)
    {
        foreach (var e in entries)
        {
            foreach (var word in e.Synonyms.Prepend(e.Name))
                _words.TryAdd(word, e);
        }
    }

    public TagEntry? Find(string word) => _words.GetValueOrDefault(Tag.Clean(word));

    /// <summary>The proper name of a tag; words that are not in the vocabulary stay as they are.</summary>
    public string Proper(string word) => Find(word)?.Name ?? Tag.Clean(word);

    /// <summary>The tags and everything above them: "Black Forest" also means "Forest".</summary>
    public List<string> WithParents(IEnumerable<string> tags)
    {
        var all = new List<string>();
        foreach (var tag in tags)
        {
            all.Add(tag);
            for (var e = Find(tag); e is { Parent.Length: > 0 }; e = Find(e.Parent))
            {
                if (all.Contains(e.Parent, StringComparer.OrdinalIgnoreCase))
                    break;
                all.Add(Proper(e.Parent));
            }
        }
        return Tag.Distinct(all);
    }

    /// <summary>Tags that look like the word, the closest first. For "did you mean".</summary>
    public IReadOnlyList<string> Similar(string word, int count = 3)
    {
        word = Tag.Clean(word).ToLowerInvariant();
        return _words
            .Select(w => (w.Value.Name, Distance: Distance(word, w.Key.ToLowerInvariant()), Part: word.Length > 2 && w.Key.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .Where(x => x.Part || x.Distance <= Math.Max(1, word.Length / 3))
            .OrderBy(x => x.Distance).Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(count).ToList();
    }

    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var corner = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), corner + (a[i - 1] == b[j - 1] ? 0 : 1));
                corner = above;
            }
        }
        return row[^1];
    }
}
