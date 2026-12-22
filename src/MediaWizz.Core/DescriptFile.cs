using System.Text;

namespace MediaWizz;

/// <summary>
/// descript.ion as 4DOS, Take Command and Total Commander keep it: one line per
/// file, "name description". Tags stand at the end as [Tags: A; B]. All other
/// text, the encoding and Total Commander's endings (^D and a letter) are kept.
/// </summary>
public static class DescriptFile
{
    public const string Name = "descript.ion";
    private const string Open = "[Tags:";
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    internal static readonly Encoding Ansi =
        CodePagesEncodingProvider.Instance.GetEncoding(0) ?? CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    private static (string Text, Encoding Encoding, byte[] Mark) Decode(byte[] raw)
    {
        if (raw.AsSpan().StartsWith((byte[])[0xFF, 0xFE]))
            return (Encoding.Unicode.GetString(raw, 2, raw.Length - 2), new UnicodeEncoding(false, false), [0xFF, 0xFE]);
        if (raw.AsSpan().StartsWith((byte[])[0xEF, 0xBB, 0xBF]))
            return (Encoding.UTF8.GetString(raw, 3, raw.Length - 3), Utf8, [0xEF, 0xBB, 0xBF]);
        try
        {
            // Plain ASCII says nothing; Windows programs then mean the ANSI code page.
            if (raw.Any(b => b >= 0x80))
                return (Utf8.GetString(raw), Utf8, []);
        }
        catch (DecoderFallbackException)
        {
        }
        return (Ansi.GetString(raw), Ansi, []);
    }

    private static (string File, string Remainder) SplitLine(string line)
    {
        if (line.StartsWith('"'))
        {
            var end = line.IndexOf('"', 1);
            return end < 0 ? ("", line) : (line[1..end], line[(end + 1)..].TrimStart(' ', '\t'));
        }
        var space = line.IndexOfAny([' ', '\t']);
        return space < 0 ? (line, "") : (line[..space], line[(space + 1)..]);
    }

    /// <summary>Description, tags and ending of the part after the name.</summary>
    private static (string Text, List<string> Tags, string End) SplitRest(string rest)
    {
        var mark = rest.IndexOf('\x04');
        var end = mark < 0 ? "" : rest[mark..];
        var text = (mark < 0 ? rest : rest[..mark]).TrimEnd();
        var open = text.LastIndexOf(Open, StringComparison.OrdinalIgnoreCase);
        if (open < 0 || !text.EndsWith(']') || text.IndexOf(']', open) != text.Length - 1)
            return (text, [], end);
        return (text[..open].TrimEnd(), Tag.Split(text[(open + Open.Length)..^1]), end);
    }

    public static Dictionary<string, List<string>> Tags(byte[] raw)
    {
        var all = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in Decode(raw).Text.Split('\n'))
        {
            var (file, rest) = SplitLine(line.TrimEnd('\r'));
            var tags = SplitRest(rest).Tags;
            if (file.Length > 0 && tags.Count > 0)
                all[file] = tags;
        }
        return all;
    }

    /// <summary>The file with new tags for one entry, or null when nothing is left of it.</summary>
    public static byte[]? Update(byte[]? raw, string file, IReadOnlyCollection<string> tags)
    {
        var (text, encoding, mark) = raw is null ? ("", Ansi, []) : Decode(raw);
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);
        var index = lines.FindIndex(l => string.Equals(SplitLine(l).File, file, StringComparison.OrdinalIgnoreCase));
        var (description, _, end) = index < 0 ? ("", [], "") : SplitRest(SplitLine(lines[index]).Remainder);
        if (tags.Count > 0)
            description = (description.Length > 0 ? description + " " : "") + $"{Open} {string.Join("; ", tags)}]";
        if (description.Length == 0 && end.Length == 0)
        {
            if (index >= 0)
                lines.RemoveAt(index);
        }
        else
        {
            var name = file.IndexOfAny([' ', '\t', ',', '"']) >= 0 ? $"\"{file}\"" : file;
            if (index >= 0)
                lines[index] = $"{name} {description}{end}";
            else
                lines.Add($"{name} {description}{end}");
        }
        if (lines.Count == 0)
            return null;
        text = string.Join("\r\n", lines) + "\r\n";
        if (encoding == Ansi && Ansi.GetString(Ansi.GetBytes(text)) != text)
            (encoding, mark) = (Utf8, [0xEF, 0xBB, 0xBF]);
        return [.. mark, .. encoding.GetBytes(text)];
    }

    public static Dictionary<string, List<string>> Load(string folder)
    {
        var path = Path.Combine(folder, Name);
        try
        {
            return File.Exists(path) ? Tags(File.ReadAllBytes(path)) : new(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static void Save(string folder, string file, IReadOnlyCollection<string> tags)
    {
        var path = Path.Combine(folder, Name);
        var old = File.Exists(path) ? File.ReadAllBytes(path) : null;
        if (old is null && tags.Count == 0)
            return;
        var content = Update(old, file, tags);
        if (old is not null && content is not null && old.AsSpan().SequenceEqual(content))
            return;
        var hidden = old is null || (File.GetAttributes(path) & FileAttributes.Hidden) != 0;
        if (content is null)
            FolderFile.KeepingDates(folder, () => File.Delete(path));
        else
            FolderFile.Replace(path, content, hidden);
    }
}
