using System.Text.RegularExpressions;

namespace MediaWizz;

public sealed record TaggedFile(string Path, IReadOnlyList<string> Tags, IReadOnlyList<string> Automatic);

public sealed record TagCount(string Tag, TagKind? Kind, long Files);

/// <summary>
/// Tags: kept in the database, and copied to the places other programs read.
/// Only the service writes them, one change after the other.
/// </summary>
public sealed partial class Engine
{
    private const string TagStream = "xdg.tags";
    private const int MostFiles = 2000;
    private readonly Lock _tagGate = new();
    private Task _tagWork = Task.CompletedTask;

    /// <summary>Files whose new tags are in the database but not yet at the file. Their stream is out of date and must not win.</summary>
    private readonly Dictionary<string, int> _unwritten = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What has to be written for a file, or for a movie as a whole.</summary>
    /// <param name="FromStream">The tags were read from the stream just now, so it is not written again.</param>
    private sealed record TagChange(FileRecord File, List<string> Tags, bool FromStream = false);

    /// <summary>True while new tags of this file are on their way to it. Its stream and its dates are in between then.</summary>
    private bool IsBeingTagged(string path)
    {
        lock (_unwritten)
            return _unwritten.ContainsKey(path);
    }


    private (Settings Settings, Vocabulary Words) TagRules()
    {
        lock (_gate)
            return (_settings, new Vocabulary(_settings.Tags.Vocabulary));
    }

    private static LayoutMatch? MatchOf(string path, Settings settings, FolderLayout layout, out string root)
    {
        var folder = FolderOf(path);
        root = settings.Roots.FirstOrDefault(r => LibraryPaths.IsUnder(folder, r)) ?? "";
        return root.Length == 0 ? null : layout.Match(folder[root.Length..]);
    }

    private static List<string> AutomaticTags(LayoutMatch? match, Vocabulary words) =>
        Tag.Distinct(match?.AutomaticTags().Select(words.Proper) ?? []);

    private PipeResponse ShowTags(string? path)
    {
        if (_db is not { } db || LogicalOf(path) is not { } logical)
            return new PipeResponse(false, Text.Get("check.outside", path ?? ""));
        var (settings, words) = TagRules();
        var layout = settings.CreateFolderLayout();
        var single = db.Find(logical) is not null;
        var files = db.TaggedUnder(logical, untagged: single);
        return new PipeResponse(true, Count: files.Count, Files: files.Take(MostFiles)
            .Select(f => new TaggedFile(f.File.Path, f.Tags, AutomaticTags(MatchOf(f.File.Path, settings, layout, out _), words))).ToList());
    }

    /// <summary>For the window: how many of the selected files have which tag, and the automatic tags of the first.</summary>
    private PipeResponse EditTags(IReadOnlyList<string> paths)
    {
        if (_db is not { } db)
            return new PipeResponse(false);
        var (settings, words) = TagRules();
        var files = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var outside = new List<string>();
        foreach (var path in paths)
        {
            var known = LogicalOf(path) is { } logical ? db.TaggedUnder(logical, untagged: true) : [];
            if (known.Count == 0)
                outside.Add(path);
            foreach (var (file, tags) in known)
                files[file.Path] = tags;
        }
        if (files.Count == 0)
            return new PipeResponse(true, TagCounts: [], Outside: outside);
        var counts = files.Values.SelectMany(t => t).GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
            .Select(g => new TagCount(g.Key, words.Find(g.Key)?.Kind, g.Count())).ToList();
        var first = files.Keys.First();
        return new PipeResponse(true, Count: files.Count, TagCounts: counts,
            Files: [new TaggedFile(first, files[first], AutomaticTags(MatchOf(first, settings, settings.CreateFolderLayout(), out _), words))], Outside: outside);
    }

    /// <summary>Genres that the folder layout finds and the vocabulary does not have yet.</summary>
    private PipeResponse SuggestGenres()
    {
        var (settings, words) = TagRules();
        var layout = settings.CreateFolderLayout();
        var genres = (_db?.Folders() ?? []).Select(f => MatchOf(f + @"\x", settings, layout, out _))
            .Where(m => m is { Layout.GenreAsTag: true, Genre.Length: > 0 }).Select(m => Tag.Clean(m!.Genre))
            .Where(g => words.Find(g) is null).GroupBy(g => g, StringComparer.OrdinalIgnoreCase)
            .Select(g => new TagCount(g.First(), TagKind.Genre, g.Count())).OrderBy(g => g.Tag, StringComparer.CurrentCultureIgnoreCase).ToList();
        return new PipeResponse(true, Count: genres.Count, TagCounts: genres);
    }

    /// <summary>Writes the tags of tagged files to all places again, e.g. after a change of the settings.</summary>
    private PipeResponse WriteAgain(string? path)
    {
        if (_db is not { } db || LogicalOf(path) is not { } logical)
            return new PipeResponse(false, Text.Get("check.outside", path ?? ""));
        lock (_tagGate)
        {
            var changes = db.TaggedUnder(logical).Select(f => new TagChange(f.File, Tag.Sort(f.Tags))).ToList();
            Store(db, changes);
            return new PipeResponse(true, Count: changes.Count);
        }
    }

    private PipeResponse FindTag(string? word)
    {
        if (_db is not { } db)
            return new PipeResponse(false);
        var files = db.FilesWithTag(TagRules().Words.Proper(word ?? ""));
        return new PipeResponse(true, Count: files.Count, Files: files.Take(MostFiles).Select(f => new TaggedFile(f.File.Path, f.Tags, [])).ToList());
    }

    private PipeResponse ListTags()
    {
        var (settings, words) = TagRules();
        var counts = (_db?.CountTags() ?? []).ToDictionary(c => c.Tag, c => c.Files, StringComparer.OrdinalIgnoreCase);
        var list = settings.Tags.Vocabulary.Select(e => new TagCount(e.Name, e.Kind, counts.GetValueOrDefault(e.Name)))
            .Concat(counts.Where(c => words.Find(c.Key) is null).Select(c => new TagCount(c.Key, null, c.Value)))
            .OrderBy(c => c.Tag, StringComparer.CurrentCultureIgnoreCase).ToList();
        return new PipeResponse(true, Count: list.Count, TagCounts: list);
    }

    private void Save(Settings settings)
    {
        settings.SaveTo(SettingsFile);
        ApplySettings(settings);
    }

    /// <summary>Adds words to the vocabulary that are not in it yet.</summary>
    private void Learn(IEnumerable<string> tags)
    {
        Settings settings;
        lock (_gate)
            settings = _settings.Copy();
        var words = new Vocabulary(settings.Tags.Vocabulary);
        var fresh = Tag.Distinct(tags.Select(Tag.Clean)).Where(t => words.Find(t) is null).ToList();
        if (fresh.Count == 0)
            return;
        settings.Tags.Vocabulary.AddRange(fresh.Select(t => new TagEntry { Name = t }));
        Save(settings);
        _log.Info($"new tags: {string.Join(", ", fresh)}");
    }

    internal PipeResponse ChangeTags(PipeRequest request)
    {
        if (_db is not { } db)
            return new PipeResponse(false);
        lock (_tagGate)
        {
            var add = Tag.Distinct((request.Add ?? []).Select(Tag.Clean));
            if (request.New)
                Learn(add);
            var (_, words) = TagRules();
            foreach (var tag in add)
            {
                if (words.Find(tag) is not null)
                    continue;
                var similar = words.Similar(tag);
                return new PipeResponse(false, similar.Count > 0
                    ? Text.Get("tags.unknown.similar", tag, string.Join(", ", similar)) : Text.Get("tags.unknown", tag));
            }
            add = Tag.Distinct(add.Select(words.Proper));
            var remove = Tag.Distinct((request.Remove ?? []).SelectMany(t => new[] { Tag.Clean(t), words.Proper(t) }));
            var changes = new List<TagChange>();
            foreach (var path in request.Paths ?? [])
            {
                if (LogicalOf(path) is not { } logical)
                    return new PipeResponse(false, Text.Get("check.outside", path));
                foreach (var (file, tags) in db.TaggedUnder(logical, untagged: true))
                {
                    var now = Tag.Sort(tags.Where(t => !remove.Contains(t, StringComparer.OrdinalIgnoreCase)).Concat(add));
                    if (!now.SequenceEqual(tags))
                        changes.Add(new TagChange(file, now));
                }
            }
            Store(db, changes);
            if (changes.Count <= 500)
                _tagWork.Wait(TimeSpan.FromSeconds(10)); // the window tells Explorer to read the files again
            return new PipeResponse(true, Count: changes.Count, Words: add);
        }
    }

    /// <summary>Gives a tag another name, or joins it with an existing one. The old name stays as a synonym.</summary>
    internal PipeResponse RenameTag(string? from, string? to)
    {
        var (old, name) = (Tag.Clean(from), Tag.Clean(to));
        if (_db is not { } db || old.Length == 0 || name.Length == 0)
            return new PipeResponse(false, Text.Get("tags.unknown", from ?? ""));
        lock (_tagGate)
        {
            Settings settings;
            lock (_gate)
                settings = _settings.Copy();
            var list = settings.Tags.Vocabulary;
            var words = new Vocabulary(list);
            var entry = words.Find(old);
            if (entry is null && db.FilesWithTag(old).Count == 0)
                return new PipeResponse(false, Text.Get("tags.unknown", old));
            old = entry?.Name ?? old;
            var target = words.Find(name);
            if (target is null || target == entry)
            {
                // A new name for the same thing.
                if (entry is null)
                    list.Add(entry = new TagEntry());
                foreach (var child in list.Where(e => Tag.Same(e.Parent, old)))
                    child.Parent = name;
                entry.Name = name;
                entry.Synonyms = [.. entry.Synonyms.Where(s => !Tag.Same(s, name)), old];
            }
            else
            {
                name = target.Name;
                target.Synonyms = [.. target.Synonyms, .. entry?.Synonyms ?? [], old];
                if (entry is not null)
                    list.Remove(entry);
                foreach (var child in list.Where(e => Tag.Same(e.Parent, old)))
                    child.Parent = child == target ? "" : name;
            }
            var problems = settings.Normalise();
            if (problems.Count > 0)
                return new PipeResponse(false, string.Join("; ", problems));
            var changes = db.FilesWithTag(old)
                .Select(f => new TagChange(f.File, Tag.Sort(f.Tags.Select(t => Tag.Same(t, old) ? name : t)))).ToList();
            Save(settings);
            Store(db, changes);
            return new PipeResponse(true, Count: changes.Count);
        }
    }

    /// <summary>
    /// Takes over tags that others left with the files: the stream, else the
    /// Tags.txt of VideoTags, else descript.ion. New words enter the vocabulary.
    /// </summary>
    internal PipeResponse ImportTags(string? path)
    {
        if (_db is not { } db || LogicalOf(path) is not { } logical)
            return new PipeResponse(false, Text.Get("check.outside", path ?? ""));
        LibraryPaths paths;
        lock (_gate)
            paths = _paths;
        lock (_tagGate)
        {
            var found = new List<(FileRecord File, List<string> Old, List<string> Tags)>();
            foreach (var folder in db.TaggedUnder(logical, untagged: true).GroupBy(f => FolderOf(f.File.Path), StringComparer.OrdinalIgnoreCase))
            {
                if (paths.ToPhysical(folder.Key) is not { } physical || !Directory.Exists(physical))
                    continue;
                var list = LoadTagsTxt(Path.Combine(physical, "Tags.txt"));
                var descript = DescriptFile.Load(physical);
                foreach (var (file, old) in folder)
                {
                    var name = file.Path[(file.Path.LastIndexOf('\\') + 1)..];
                    var tags = StreamTags(Path.Combine(physical, name));
                    if (tags is not { Count: > 0 })
                        tags = list.GetValueOrDefault(name) ?? descript.GetValueOrDefault(name) ?? [];
                    if (tags.Count > 0)
                        found.Add((file, old, tags));
                }
            }
            Learn(found.SelectMany(f => f.Tags));
            var words = TagRules().Words;
            var changes = found.Select(f => (f.File, f.Old, Now: Tag.Sort(f.Old.Concat(f.Tags.Select(words.Proper)))))
                .Where(f => !f.Now.SequenceEqual(f.Old)).Select(f => new TagChange(f.File, f.Now)).ToList();
            Store(db, changes);
            _log.Info($"tags taken over below {logical}: {changes.Count} files");
            return new PipeResponse(true, Count: changes.Count);
        }
    }

    internal static Dictionary<string, List<string>> LoadTagsTxt(string path)
    {
        var all = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(path))
                return all;
            foreach (var line in File.ReadLines(path))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0 || line[0] is ';' or '#')
                    continue;
                if (Tag.Split(line[(colon + 1)..]) is { Count: > 0 } tags)
                    all[line[..colon].Trim().Trim('"')] = tags;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return all;
    }

    /// <summary>Null when the stream cannot be read, which is something else than a file without tags.</summary>
    private List<string>? StreamTags(string physical)
    {
        try
        {
            return Tag.Split(_platform.ReadStream(physical, TagStream));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The stream of the file always wins: when others have changed the tags
    /// there, or a new file brings some along, everything else follows. A stream
    /// that is missing only counts when it was removed on purpose: the journal
    /// reports a change of the streams alone (<paramref name="emptyCounts"/>), the
    /// stream is known to have been at this very file, and the file has not been
    /// written since (<paramref name="writtenSince"/>). Otherwise it was lost, for
    /// example because the file was written anew, and is written again.
    /// </summary>
    internal void SyncTags(Database db, FileRecord file, string physical, bool emptyCounts, IReadOnlyList<string>? known = null, bool writeAgain = false,
        Func<bool>? writtenSince = null)
    {
        lock (_tagGate)
        {
            if (IsBeingTagged(file.Path))
                return;
            var (settings, words) = TagRules();
            if (StreamTags(physical) is not { } raw)
                return;
            var old = db.TagsOf(file.Id);
            var now = Tag.Sort(raw.Select(words.Proper));
            // Most files have no tags and no stream: for those the file is not opened once more.
            var stored = settings.Tags.Stream ? db.TagStreamOf(file.Id) : null;
            var reference = settings.Tags.Stream && (raw.Count > 0 || stored is not null) ? _platform.FileReference(physical) : null;
            var wasThere = reference is not null && stored == reference;
            if (raw.Count > 0 && reference is not null && !wasThere)
                db.SetTagStream(file.Id, reference);
            // Asked last and only when it decides: it reads the journal up to this moment.
            var onPurpose = now.Count == 0 && emptyCounts && wasThere && old.Count > 0 && !(writtenSince?.Invoke() ?? false);
            if (now.Count == 0 && !onPurpose)
                now = Tag.Sort(old.Count > 0 ? old : (known ?? []).Select(words.Proper));
            if (now.Count == 0 && stored is not null)
                db.SetTagStream(file.Id, null);
            var inStream = settings.Tags.Stream ? raw : now;
            if (!writeAgain && Tag.SameSet(now, old) && Tag.SameSet(now, inStream))
                return;
            if (now.Count == 0 && old.Count == 0)
                return;
            if (!Tag.SameSet(now, old))
                _log.Info($"tags from the file: {file.Path} [{string.Join("; ", old)}] -> [{string.Join("; ", now)}]");
            Store(db, [new TagChange(file, now, FromStream: settings.Tags.Stream && raw.SequenceEqual(now))]);
        }
    }

    private readonly HashSet<string> _streamsLooked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True once per run and volume while tagged files are left whose stream nobody has looked at.</summary>
    private bool HasStreamsToLook(Database db, long volumeId, string guid)
    {
        lock (_streamsLooked)
        {
            if (_streamsLooked.Contains(guid))
                return false;
        }
        bool wanted;
        lock (_gate)
            wanted = _settings.Tags.Stream;
        if (wanted && db.TaggedWithoutStream(volumeId, 1).Count > 0)
            return true;
        lock (_streamsLooked)
            _streamsLooked.Add(guid);
        return false;
    }

    /// <summary>
    /// Looks once per run at the tagged files of a volume whose stream is not known
    /// to exist: tags from before this was kept, and streams that could not be
    /// written. What is missing is written again.
    /// </summary>
    private void LookAtStreams(Database db, long volumeId, string guid)
    {
        lock (_streamsLooked)
        {
            if (!_streamsLooked.Add(guid))
                return;
        }
        LibraryPaths paths;
        bool wanted;
        lock (_gate)
        {
            paths = _paths;
            wanted = _settings.Tags.Stream;
        }
        if (!wanted)
            return;
        foreach (var file in db.TaggedWithoutStream(volumeId, 5000))
        {
            if (!WaitForTurn(guid))
            {
                lock (_streamsLooked)
                    _streamsLooked.Remove(guid); // not through: once more when the volume is back
                return;
            }
            if (paths.ToPhysical(file.Path) is { } physical && File.Exists(physical))
                SyncTags(db, file, physical, emptyCounts: false);
        }
    }

    // ---- writing ----------------------------------------------------------

    private void Store(Database db, List<TagChange> changes)
    {
        if (changes.Count == 0)
            return;
        var (settings, words) = TagRules();
        var layout = settings.CreateFolderLayout();
        LibraryPaths paths;
        lock (_gate)
            paths = _paths;

        // The .nfo speaks for the movie, which may consist of several files.
        var movies = new Dictionary<string, (string? Genre, string Title, List<string> Before, List<string> First)>(StringComparer.OrdinalIgnoreCase);
        List<string> MovieTags(string folder) => Tag.Distinct(db.TaggedUnder(folder).SelectMany(f => f.Tags));
        if (settings.Tags.Nfo != NfoMode.Off)
        {
            foreach (var change in changes)
            {
                if (MatchOf(change.File.Path, settings, layout, out var root) is not { Layout.Kind: ContentKind.Movie, MovieFolder: { } relative } match)
                    continue;
                var folder = $@"{root}\{relative}";
                if (!movies.TryGetValue(folder, out var movie))
                {
                    var automatic = AutomaticTags(match, words);
                    var genre = match.Layout.GenreAsTag && match.Genre is { } g ? words.Proper(g) : null;
                    movies[folder] = movie = (genre, match.Movie ?? relative, words.WithParents(MovieTags(folder)), []);
                    movie.First.AddRange(automatic);
                }
            }
        }

        lock (_unwritten)
        {
            foreach (var change in changes)
                _unwritten[change.File.Path] = _unwritten.GetValueOrDefault(change.File.Path) + 1;
        }
        foreach (var change in changes)
            db.SetTags(change.File, change.Tags);

        var after = movies.ToDictionary(m => m.Key, m => words.WithParents(MovieTags(m.Key)), StringComparer.OrdinalIgnoreCase);
        _tagWork = _tagWork.ContinueWith(_ =>
        {
            foreach (var change in changes)
            {
                Attempt(change.File.Path, () => WriteTags(db, paths, settings.Tags, change));
                lock (_unwritten)
                {
                    if (_unwritten.GetValueOrDefault(change.File.Path) <= 1)
                        _unwritten.Remove(change.File.Path);
                    else
                        _unwritten[change.File.Path]--;
                }
            }
            foreach (var (folder, movie) in movies)
            {
                (string, bool) Kind(string t) => (t, t == movie.Genre || words.Find(t)?.Kind == TagKind.Genre);
                var before = Tag.Distinct(movie.Before).Select(Kind).ToList();
                var now = Tag.Sort(movie.First.Concat(after[folder])).Select(Kind).ToList();
                Attempt(folder, () => WriteNfo(paths, settings, folder, movie.Title, before, now));
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>For the tests, which have no pipe.</summary>
    internal PipeResponse Handle(PipeRequest request) => HandleAsync(request).GetAwaiter().GetResult();

    /// <summary>For the tests: until everything has been written.</summary>
    internal void FinishTags() => _tagWork.Wait();

    private void Attempt(string path, Action write)
    {
        try
        {
            write();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _log.Warn($"{path}: {e.Message}");
        }
    }

    private void WriteTags(Database db, LibraryPaths paths, TagSettings settings, TagChange change)
    {
        if (paths.ToPhysical(change.File.Path) is not { } physical || !File.Exists(physical))
            return;
        if (settings.Stream && !change.FromStream)
        {
            if (change.Tags.Count > 0)
                _platform.WriteStream(physical, TagStream, string.Join(',', change.Tags));
            else
                _platform.DeleteStream(physical, TagStream);
            try
            {
                db.SetTagStream(change.File.Id, change.Tags.Count > 0 ? _platform.FileReference(physical) : null);
            }
            catch (ObjectDisposedException)
            {
                // The service is stopping; the stream is looked at again after the next start.
            }
        }
        if (settings.Descript)
            DescriptFile.Save(Path.GetDirectoryName(physical)!, Path.GetFileName(physical), change.Tags);
    }

    private static void WriteNfo(LibraryPaths paths, Settings settings, string logical, string title,
        List<(string, bool)> before, List<(string, bool)> now)
    {
        if (paths.ToPhysical(logical) is not { } folder || !Directory.Exists(folder))
            return;
        var movie = Path.Combine(folder, "movie.nfo");
        var candidates = Directory.EnumerateFiles(folder).Where(f => settings.IsMediaFile(f))
            .Select(f => Path.ChangeExtension(f, ".nfo")).Append(movie).Where(File.Exists);
        foreach (var file in candidates)
        {
            if (new FileInfo(file).Length > 4 * 1024 * 1024)
                continue;
            var raw = File.ReadAllBytes(file);
            if (NfoFile.IsReadable(raw))
            {
                if ((NfoFile.Renew(raw, before, now) ?? NfoFile.Update(raw, before, now)) is { } changed && !changed.AsSpan().SequenceEqual(raw))
                    FolderFile.Replace(file, changed, hidden: (File.GetAttributes(file) & FileAttributes.Hidden) != 0);
                return;
            }
        }
        if (settings.Tags.Nfo != NfoMode.Create || File.Exists(movie) || now.Count == 0)
            return;
        var year = Regex.Match(title, @"^(?<t>.+?)\s*\((?<y>(19|20)\d\d)\)");
        FolderFile.Replace(movie, NfoFile.Create(year.Success ? year.Groups["t"].Value : title,
            year.Success ? int.Parse(year.Groups["y"].Value, System.Globalization.CultureInfo.InvariantCulture) : null, now), hidden: false);
    }
}
