using System.ComponentModel;
using System.Runtime.Versioning;

namespace MediaWizz.Windows;

/// <summary>What the tag window shows for a selection.</summary>
public sealed record TagSelection(int Files, IReadOnlyDictionary<string, int> Tags, IReadOnlyList<string> Automatic, int Outside);

/// <summary>
/// Tags from the side of the user. Files of the collection are the business of
/// the service. All others get their tags right here, in the NTFS stream only
/// and with the rights of the user.
/// </summary>
[SupportedOSPlatform("windows")]
public static class TagClient
{
    private const string Stream = "xdg.tags";
    private static readonly WindowsPlatform Platform = new();

    /// <summary>More files than this in one go are a mistake rather than a wish.</summary>
    private const int MostOutside = 20000;

    /// <summary>Video files besides those in the settings that may be tagged.</summary>
    public static readonly IReadOnlyList<string> VideoExtensions =
        new Settings().Extensions.Concat([".mpe", ".m1v", ".m2v", ".tp", ".trp", ".f4v", ".3g2", ".ogv", ".xvid", ".dv", ".mxf", ".qt"])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static IEnumerable<string> FilesOf(IEnumerable<string> paths) =>
        paths.SelectMany(p => Directory.Exists(p)
                ? Directory.EnumerateFiles(p, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                    .Where(f => VideoExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                : File.Exists(p) ? [p] : [])
            .Distinct(StringComparer.OrdinalIgnoreCase);

    public static List<string> Read(string file) => Tag.Split(Platform.ReadStream(file, Stream));

    /// <summary>Files outside the collection with their tags.</summary>
    public static Task<List<(string File, List<string> Tags)>> OutsideAsync(IReadOnlyList<string> paths) =>
        Task.Run(() => FilesOf(paths).Take(MostOutside).Select(f => (f, Read(f))).ToList());

    /// <summary>Null and a message when the service does not answer or there is nothing to tag.</summary>
    public static async Task<(TagSelection? Selection, string? Error)> SelectAsync(IReadOnlyList<string> paths)
    {
        var response = await Pipe.AskAsync(new PipeRequest("tags.edit", Paths: paths), TimeSpan.FromSeconds(60));
        if (response is not { Ok: true })
            return (null, response?.Error ?? Text.Get("cli.noservice"));
        try
        {
            var outside = await OutsideAsync(response.Outside ?? []);
            if (response.Count + outside.Count == 0)
                return (null, Text.Get("check.nothing", paths.FirstOrDefault() ?? ""));
            var counts = (response.TagCounts ?? []).ToDictionary(t => t.Tag, t => (int)t.Files, StringComparer.OrdinalIgnoreCase);
            foreach (var tag in outside.SelectMany(f => f.Tags))
                counts[tag] = counts.GetValueOrDefault(tag) + 1;
            return (new TagSelection(response.Count + outside.Count, counts, response.Files?.FirstOrDefault()?.Automatic ?? [], outside.Count), null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return (null, e.Message);
        }
    }

    public static async Task<(int Files, string? Error)> ChangeAsync(IReadOnlyList<string> paths, IReadOnlyList<string> add, IReadOnlyList<string> remove, bool fresh)
    {
        var split = await Pipe.AskAsync(new PipeRequest("tags.edit", Paths: paths), TimeSpan.FromSeconds(60));
        if (split is not { Ok: true })
            return (0, split?.Error ?? Text.Get("cli.noservice"));
        var outside = split.Outside ?? [];
        var inside = paths.Except(outside).ToList();
        // Also without a file for the service: it knows the vocabulary.
        var response = await Pipe.AskAsync(new PipeRequest("tags.change", Paths: inside, Add: add, Remove: remove, New: fresh), TimeSpan.FromMinutes(5));
        if (response is not { Ok: true })
            return (0, response?.Error ?? Text.Get("cli.noservice"));
        var count = response.Count;
        string? error = null;
        await Task.Run(() =>
        {
            foreach (var file in FilesOf(outside).Take(MostOutside))
            {
                try
                {
                    var old = Read(file);
                    var now = Tag.Sort(old.Where(t => !remove.Contains(t, StringComparer.OrdinalIgnoreCase)).Concat(response.Words ?? add));
                    if (now.SequenceEqual(old))
                        continue;
                    if (now.Count > 0)
                        Platform.WriteStream(file, Stream, string.Join(',', now));
                    else
                        Platform.DeleteStream(file, Stream);
                    count++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
                {
                    error ??= Text.Get("tags.nostream", Path.GetFileName(file), e.Message);
                }
            }
        });
        if (ShellColumn.IsEnabled)
            await Task.Run(() => ShellColumn.Refresh(FilesOf(paths).Take(1000)));
        return (count, error);
    }
}
