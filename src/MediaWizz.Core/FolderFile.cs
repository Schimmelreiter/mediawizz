using System.Globalization;
using System.Text;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace MediaWizz;

/// <summary>
/// The hidden file (.movie.yaml by default) that holds the results for all
/// media files of a folder. It is a readable copy of the database, so results
/// travel with the folder and survive a lost database.
/// </summary>
public static class FolderFile
{
    public const int Version = 1;
    private const string Header = "# Written by MediaWizz: measurements and check results of the media files in this folder.\n";

    private sealed class Document
    {
        public int Version { get; set; }
        public List<FileReport>? Files { get; set; }
    }

    private static readonly IDeserializer Reader = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    /// <summary>Reports by file name; empty when the text is not a folder file this version understands.</summary>
    public static Dictionary<string, FileReport> Parse(string yaml)
    {
        var result = new Dictionary<string, FileReport>(StringComparer.OrdinalIgnoreCase);
        Document? document;
        try
        {
            document = Reader.Deserialize<Document>(yaml);
        }
        catch (YamlDotNet.Core.YamlException)
        {
            return result;
        }
        if (document?.Version != Version)
            return result;
        foreach (var file in document.Files ?? [])
        {
            file.Audio ??= [];
            file.Tags ??= [];
            result[file.Name] = file;
        }
        return result;
    }

    public static Dictionary<string, FileReport> Load(string path)
    {
        try
        {
            return Parse(File.ReadAllText(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new Dictionary<string, FileReport>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Fixed order of fields, all texts quoted, files by name: small and readable differences.</summary>
    public static string Write(IEnumerable<FileReport> files)
    {
        var o = new StringBuilder(Header).Append("version: ").Append(Version).Append("\nfiles:\n");
        foreach (var f in files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            o.Append("- name: ").Append(Quote(f.Name)).Append('\n');
            Line(o, 2, "size", f.Size);
            Line(o, 2, "modified", f.Modified);
            if (f.Tags.Count > 0)
                o.Append("  tags: [").AppendJoin(", ", f.Tags.Select(Quote)).Append("]\n");
            Line(o, 2, "crc32", f.Crc32);
            Line(o, 2, "verified", f.Verified);
            Line(o, 2, "crc_problem", f.CrcProblem);
            Line(o, 2, "measured", f.Measured);
            Line(o, 2, "error", f.Error);
            if (f.Truncated)
                Line(o, 2, "truncated", true);
            Line(o, 2, "container", f.Container);
            Line(o, 2, "duration", f.Duration);
            Line(o, 2, "bitrate_kbit", f.BitrateKbit);
            if (f.Video is { } v)
            {
                o.Append("  video:\n");
                Line(o, 4, "codec", v.Codec);
                Line(o, 4, "profile", v.Profile);
                Line(o, 4, "width", v.Width);
                Line(o, 4, "height", v.Height);
                Line(o, 4, "aspect", v.Aspect);
                Line(o, 4, "fps", v.Fps);
                Line(o, 4, "scan", v.Scan);
                Line(o, 4, "bitrate_kbit", v.BitrateKbit);
                if (v.BitrateEstimated)
                    Line(o, 4, "bitrate_estimated", true);
                Line(o, 4, "bitrate_mode", v.BitrateMode);
                Line(o, 4, "bits_per_pixel", v.BitsPerPixel);
                Line(o, 4, "encoder", v.Encoder);
            }
            if (f.Audio.Count > 0)
            {
                o.Append("  audio:\n");
                foreach (var a in f.Audio)
                {
                    o.Append("  - codec: ").Append(Quote(a.Codec ?? "")).Append('\n');
                    Line(o, 4, "channels", a.Channels);
                    Line(o, 4, "bitrate_kbit", a.BitrateKbit);
                    Line(o, 4, "language", a.Language);
                }
            }
            if (f.Check is { } c)
            {
                o.Append("  check:\n");
                Line(o, 4, "time", c.Time);
                Line(o, 4, "result", c.Result);
                Line(o, 4, "errors", c.Errors);
                Line(o, 4, "spots", c.Spots);
                Line(o, 4, "decoded", c.Decoded);
                if (c.EndsEarly)
                    Line(o, 4, "ends_early", true);
                if (c.Messages.Count > 0)
                {
                    o.Append("    messages:\n");
                    foreach (var m in c.Messages)
                        o.Append("    - ").Append(Quote(m)).Append('\n');
                }
            }
        }
        return o.ToString();
    }

    /// <summary>
    /// Writes the file atomically and hidden, only when its content changes, and
    /// keeps the folder's own dates. Without reports the file is removed, but
    /// only if MediaWizz wrote it. Returns whether something was done.
    /// </summary>
    public static bool Save(string path, IReadOnlyCollection<FileReport> files)
    {
        var old = File.Exists(path) ? File.ReadAllText(path) : null;
        if (files.Count == 0 && (old is null || !old.StartsWith(Header, StringComparison.Ordinal)))
            return false;
        var text = files.Count == 0 ? null : Write(files);
        if (text == old)
            return false;

        if (text is null)
            KeepingDates(Path.GetDirectoryName(path)!, () => File.Delete(path));
        else
            Replace(path, new UTF8Encoding(false).GetBytes(text), hidden: true);
        return true;
    }

    /// <summary>Writes a file as a whole or not at all, without touching the dates of its folder.</summary>
    internal static void Replace(string path, byte[] content, bool hidden) =>
        KeepingDates(Path.GetDirectoryName(path)!, () =>
        {
            var temp = path + ".tmp";
            try
            {
                File.WriteAllBytes(temp, content);
                if (hidden)
                    File.SetAttributes(temp, File.GetAttributes(temp) | FileAttributes.Hidden);
                File.Move(temp, path, overwrite: true);
            }
            catch
            {
                try { File.Delete(temp); } catch (IOException) { }
                throw;
            }
        });

    internal static void KeepingDates(string folder, Action action)
    {
        var (written, accessed) = (Directory.GetLastWriteTimeUtc(folder), Directory.GetLastAccessTimeUtc(folder));
        action();
        Directory.SetLastWriteTimeUtc(folder, written);
        Directory.SetLastAccessTimeUtc(folder, accessed);
    }

    private static void Line(StringBuilder o, int indent, string key, object? value)
    {
        if (value is null)
            return;
        o.Append(' ', indent).Append(key).Append(": ").Append(value switch
        {
            string s => Quote(s),
            bool b => b ? "true" : "false",
            IFormattable n => n.ToString(null, CultureInfo.InvariantCulture),
            _ => Quote(value.ToString() ?? ""),
        }).Append('\n');
    }

    internal static string Quote(string s)
    {
        var o = new StringBuilder("\"");
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            var pair = char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]);
            if (pair)
                o.Append(c).Append(s[++i]);
            else if (c is '"' or '\\')
                o.Append('\\').Append(c);
            else if (c < ' ' || c is >= '\x7f' and <= '\x9f' or '\u2028' or '\u2029' or '\ufeff' || char.IsSurrogate(c) || c >= '\ufffe')
                o.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            else
                o.Append(c);
        }
        return o.Append('"').ToString();
    }
}
