using System.Reflection;
using System.Text;

namespace MediaWizz.Tests;

public class TagRuleTests
{
    private static readonly List<TagEntry> Words =
    [
        new() { Name = "Forest", Kind = TagKind.Genre, Synonyms = ["Wood", "Woods"] },
        new() { Name = "Black Forest", Kind = TagKind.Term, Parent = "Forest" },
        new() { Name = "Mountains" },
    ];

    [Theory]
    [InlineData("  a \t b ", "a b")]
    [InlineData("a;b,[c]\"", "abc")]
    [InlineData("\u0001", "")]
    public void Tags_are_cleaned(string text, string tag) => Assert.Equal(tag, Tag.Clean(text));

    [Fact]
    public void Synonyms_and_parents()
    {
        var v = new Vocabulary(Words);
        Assert.Equal("Forest", v.Proper("woods"));
        Assert.Equal("Sea", v.Proper(" Sea "));
        Assert.Equal(["Black Forest", "Forest", "Mountains"], v.WithParents(["Black Forest", "Mountains", "Forest"]));
        Assert.Equal("Mountains", v.Similar("Montains")[0]);
        Assert.Empty(v.Similar("Xylophone"));
    }

    [Fact]
    public void Vocabulary_is_validated()
    {
        static int Problems(params TagEntry[] entries) => new Settings { Tags = new() { Vocabulary = [.. entries] } }.Normalise().Count;
        Assert.Equal(0, Problems([.. Words]));
        Assert.Equal(1, Problems(new() { Name = "A" }, new() { Name = "B", Synonyms = ["a"] }));
        Assert.Equal(1, Problems(new TagEntry { Name = "A", Parent = "Nowhere" }));
        Assert.Equal(2, Problems(new() { Name = "A", Parent = "B" }, new() { Name = "B", Parent = "A" }));
        var copy = Settings.Parse(new Settings { Tags = new() { Vocabulary = [.. Words], Nfo = NfoMode.Create } }.ToYaml());
        Assert.Equal((TagKind.Term, "Forest"), (copy.Tags.Vocabulary[0].Kind, copy.Tags.Vocabulary[0].Parent));
        Assert.Equal(NfoMode.Create, copy.Tags.Nfo);
    }

    private static string Descript(string? old, string file, params string[] tags) =>
        DescriptFile.Update(old is null ? null : DescriptFile.Ansi.GetBytes(old), file, tags) is { } b ? DescriptFile.Ansi.GetString(b) : "<none>";

    [Fact]
    public void Descript_keeps_everything_else()
    {
        Assert.Equal("\"A b.avi\" [Tags: X; Y]\r\n", Descript(null, "A b.avi", "X", "Y"));
        Assert.Equal("\"A b.avi\" Schön [Tags: Z]\r\nc.avi text\r\n", Descript("\"A b.avi\" Schön [Tags: X; Y]\r\nc.avi text\r\n", "a B.avi", "Z").Replace("a B", "A b"));
        Assert.Equal("a.avi text\r\n", Descript("a.avi text [Tags: X]\r\n", "a.avi"));
        Assert.Equal("<none>", Descript("a.avi [Tags: X]\r\n", "a.avi"));
        Assert.Equal("a.avi text [Tags: X]\x04\u00c2\r\n", Descript("a.avi text\x04\u00c2\r\n", "a.avi", "X"));
        Assert.Equal("a.avi [see] more [Tags: X]\r\n", Descript("a.avi [see] more\r\n", "a.avi", "X"));
        var tags = DescriptFile.Tags(DescriptFile.Ansi.GetBytes("\"A b.avi\" Text [Tags: X; Y]\r\nc.avi no tags\r\n"));
        Assert.Equal(["X", "Y"], Assert.Single(tags).Value);
        // Letters the code page lacks, and a UTF-8 file that stays one.
        Assert.StartsWith("\ufeffa.avi [Tags: 森]", Encoding.UTF8.GetString(DescriptFile.Update(null, "a.avi", ["森"])!));
        Assert.Equal("ä.avi x [Tags: Y]\r\n", Encoding.UTF8.GetString(DescriptFile.Update(Encoding.UTF8.GetBytes("ä.avi x\n"), "ä.avi", ["Y"])!));
    }

    [Fact]
    public void Nfo_changes_only_our_entries()
    {
        const string old = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<movie>\n    <title>A &amp; B</title>\n    <genre>Drama</genre>\n    <tag>scraped</tag>\n    <tag>Old</tag>\n    <actor><name>N</name></actor>\n</movie>\n";
        var raw = NfoFile.Update(Encoding.UTF8.GetBytes(old), [("Old", false)], [("New", false), ("drama", true), ("Forest", true)]);
        Assert.Equal(old.Replace("    <tag>Old</tag>\n", "    <tag>New</tag>\n").Replace("Drama</genre>\n", "Drama</genre>\n    <genre>Forest</genre>\n"), Encoding.UTF8.GetString(raw!));
        Assert.Null(NfoFile.Update(raw!, [], [("New", false)]));
        var windows = Encoding.UTF8.GetString(NfoFile.Update(Encoding.UTF8.GetBytes(old.Replace("\n", "\r\n")), [], [("New", false)])!);
        Assert.DoesNotContain("\n", windows.Replace("\r\n", ""));
        Assert.Null(NfoFile.Update("https://example.org/1"u8.ToArray(), [], [("New", false)]));
        Assert.Null(NfoFile.Update("<!DOCTYPE movie [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><movie>&x;</movie>"u8.ToArray(), [], [("New", false)]));
        var fresh = Encoding.UTF8.GetString(NfoFile.Create("A & B", 1999, [("Tag", false), ("Drama", true)]));
        Assert.Contains("<title>A &amp; B</title>\r\n  <year>1999</year>\r\n  <genre>Drama</genre>\r\n  <tag>Tag</tag>", fresh);
    }
}

/// <summary>A platform that keeps streams in memory; the collection lies in a Linux folder.</summary>
public class StreamsOnly : DispatchProxy
{
    public Dictionary<string, string> Streams { get; } = [];

    /// <summary>File IDs by path; a file written anew by another program gets a new one.</summary>
    public Dictionary<string, long> References { get; } = [];

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case nameof(IPlatform.ReadStream): return Streams.GetValueOrDefault($"{args![0]}:{args[1]}");
            case nameof(IPlatform.WriteStream): Streams[$"{args![0]}:{args[1]}"] = (string)args[2]!; return null;
            case nameof(IPlatform.DeleteStream): Streams.Remove($"{args![0]}:{args[1]}"); return null;
            case nameof(IPlatform.RealPathOf): return args![0];
            case nameof(IPlatform.FileReference): return (long?)References.GetValueOrDefault((string)args![0]!, 1);
            default: throw new NotSupportedException(method.Name);
        }
    }
}

public sealed class TagEngineTests : IDisposable
{
    private const string Root = @"E:\Media\Videos";
    private readonly string _folder = Directory.CreateTempSubdirectory("mwtags").FullName;
    private readonly Database _db;
    private readonly Engine _engine;
    private readonly StreamsOnly _streams;
    private readonly long _volume;

    public TagEngineTests()
    {
        _db = new Database(Path.Combine(_folder, "t.db"));
        _volume = _db.UpsertVolume("v", "V", @"G:\", true);
        var platform = DispatchProxy.Create<IPlatform, StreamsOnly>();
        _streams = (StreamsOnly)(object)platform;
        _engine = new Engine(platform, _folder, new Log(Path.Combine(_folder, "logs")));
        _engine.Attach(_db, new Settings
        {
            Roots = [Root],
            Tags = new() { Nfo = NfoMode.Create, Vocabulary = [new() { Name = "Drama", Kind = TagKind.Genre, Synonyms = ["Tear-jerkers"] }, new() { Name = "Sea" }] },
        });
        Text.Use("en");
    }

    public void Dispose()
    {
        Text.Use(null);
        _db.Dispose();
        Directory.Delete(_folder, true);
    }

    private TaggedFile Shown(string path) => Assert.Single(_engine.Handle(new PipeRequest("tags.show", Path: path)).Files!);

    private PipeResponse Change(string path, string[]? add = null, string[]? remove = null, bool fresh = false) =>
        _engine.Handle(new PipeRequest("tags.change", Paths: [path], Add: add, Remove: remove, New: fresh));

    [Fact]
    public void Tags_reach_database_and_vocabulary()
    {
        var paths = new LibraryPaths([]);
        paths.Add(Root, Root); // nothing is written: the folder does not exist here
        _engine.AttachPaths(paths);
        const string one = Root + @"\Tear-jerkers\One (1999)\one.avi", two = Root + @"\Tear-jerkers\Two\two.avi";
        _db.RecordSeen(one, _volume, 1, 5, 5);
        _db.RecordSeen(two, _volume, 2, 5, 5);

        Assert.Contains("Did you mean: Sea", Change(one, ["Seaa"]).Error);
        Assert.False(Change(@"C:\elsewhere", ["Sea"]).Ok);
        Assert.Equal(2, Change(Root, ["sea"]).Count);
        Assert.Equal(0, Change(Root, ["Sea"]).Count);
        Assert.Equal(1, Change(one, ["Night, Train"], fresh: true).Count);
        Assert.Equal(["Night Train", "Sea"], Shown(one).Tags);
        Assert.Equal(["Drama"], Shown(one).Automatic);

        Assert.Equal(1, _engine.RenameTag("night train", "Trains").Count);
        Assert.Equal(1, _engine.RenameTag("Trains", "sea").Count);
        Assert.Equal(["Sea"], Shown(one).Tags);
        Assert.Equal(0, Change(two, ["Night Train"]).Count); // now a synonym of Sea
        Assert.False(_engine.RenameTag("Nowhere", "Sea").Ok);
        Assert.Equal(1, Change(two, remove: ["night train"]).Count);
        Assert.Single(_engine.Handle(new PipeRequest("tags.find", Path: "trains")).Files!);
        Assert.Equal([("Drama", 0L), ("Sea", 1L)], _engine.Handle(new PipeRequest("tags.list")).TagCounts!.Select(t => (t.Tag, t.Files)));

        // A rename keeps the tags, and they are in the folder file.
        _db.Rename(one, one.Replace("one.avi", "uno.avi"), folder: false);
        Assert.Equal(["Sea"], Shown(one.Replace("one.avi", "uno.avi")).Tags);
        _db.SetReport(_db.Find(two)!, new FileReport { Name = "two.avi", Measured = "m" });
        Change(two, ["Sea"]);
        var yaml = FolderFile.Write(_db.ReportsIn(Root + @"\Tear-jerkers\Two"));
        Assert.Contains("  tags: [\"Sea\"]\n", yaml);
        Assert.Equal(["Sea"], FolderFile.Parse(yaml)["two.avi"].Tags);
        _engine.FinishTags();
    }

    [Fact]
    public void Tags_stay_with_the_name_when_a_file_is_replaced()
    {
        const string film = Root + @"\Drama\One", path = film + @"\one.avi", copy = film + @"\one.new.avi";
        _db.RecordSeen(path, _volume, 1, 5, 5);
        _db.SetTags(_db.Find(path)!, ["Sea"]);

        // A better copy under another name, moved over the old file.
        _db.RecordSeen(copy, _volume, 2, 6, 6);
        _db.MarkDeleted(path, _volume, 1);
        Assert.Equal(1, _db.Rename(copy, path, folder: false));
        Assert.Equal((2L, 6L), (_db.Find(path)!.FileReference, _db.Find(path)!.Size));
        Assert.Equal(["Sea"], _db.TagsOf(_db.Find(path)!.Id));

        // A copy with tags of its own keeps those.
        _db.RecordSeen(copy, _volume, 3, 7, 7);
        _db.SetTags(_db.Find(copy)!, ["Drama"]);
        _db.Rename(copy, path, folder: false);
        Assert.Equal(["Drama"], _db.TagsOf(_db.Find(path)!.Id));

        // The same for a whole folder that takes the place of another.
        const string other = Root + @"\Drama\One (new)";
        _db.RecordSeen(other + @"\one.avi", _volume, 4, 8, 8);
        _db.RecordSeen(other + @"\two.avi", _volume, 5, 8, 8);
        _db.MarkDeleted(path, _volume, 3);
        Assert.Equal(2, _db.Rename(other, film, folder: true));
        Assert.Equal(4, _db.Find(path)!.FileReference);
        Assert.Equal(["Drama"], _db.TagsOf(_db.Find(path)!.Id));
        Assert.Empty(_db.TagsOf(_db.Find(film + @"\two.avi")!.Id));
    }

    [Fact]
    public void A_lost_stream_is_not_a_removal()
    {
        var paths = new LibraryPaths([]);
        paths.Add(Root, Root);
        _engine.AttachPaths(paths);
        _engine.Exists = _ => true;
        var writtenSince = false;
        _engine.WrittenSince = (_, _, _) => writtenSince;
        const string path = Root + @"\Drama\One\one.avi", stream = path + ":xdg.tags";
        _db.RecordSeen(path, _volume, 1, 5, 5);
        var file = _db.Find(path)!;
        void Journal(bool data)
        {
            _engine.Apply(_db, _volume, new Change(ChangeKind.Modified, path, null, 1, false, Streams: true, Data: data), "v");
            _engine.FinishTags();
        }

        // Tags that never were at the file: another program writing a stream of its own removes nothing.
        _engine.SyncTags(_db, file, path, emptyCounts: false, ["Sea"]);
        _engine.FinishTags();
        Assert.Null(_db.TagStreamOf(file.Id));
        Journal(data: false);
        Assert.Equal(["Sea"], _db.TagsOf(file.Id));

        // The stream is there; then the file is written anew, which takes every stream away.
        _streams.Streams[stream] = "Sea";
        Journal(data: false);
        Assert.Equal(1, _db.TagStreamOf(file.Id));
        _streams.Streams.Remove(stream);
        Journal(data: true);
        Assert.Equal(["Sea"], _db.TagsOf(file.Id));

        // Another file under this name, and a stream of somebody else in the same breath.
        _streams.References[path] = 2;
        Journal(data: false);
        Assert.Equal(["Sea"], _db.TagsOf(file.Id));

        // The journal is read late: an entry about the streams, and the file has been written anew since.
        _streams.Streams[stream] = "Sea";
        Journal(data: false);
        Assert.Equal(2, _db.TagStreamOf(file.Id));
        _streams.Streams.Remove(stream);
        writtenSince = true;
        Journal(data: false);
        Assert.Equal(["Sea"], _db.TagsOf(file.Id));
        // That write itself arrives: nothing known about the stream holds any longer.
        Journal(data: true);
        Assert.Null(_db.TagStreamOf(file.Id));
        writtenSince = false;
        Journal(data: false);
        Assert.Equal(["Sea"], _db.TagsOf(file.Id));

        // The stream back at the file and then removed from it alone: that is on purpose.
        _streams.Streams[stream] = "Sea";
        Journal(data: false);
        Assert.Equal(2, _db.TagStreamOf(file.Id));
        _streams.Streams.Remove(stream);
        Journal(data: false);
        Assert.Empty(_db.TagsOf(file.Id));
        Assert.Null(_db.TagStreamOf(file.Id));
        Assert.Empty(_db.TaggedWithoutStream(_volume, 10));
    }

    [Fact]
    public void The_stream_wins()
    {
        var paths = new LibraryPaths([]);
        paths.Add(Root, Root);
        _engine.AttachPaths(paths);
        const string path = Root + @"\Drama\One\one.avi", stream = path + ":xdg.tags";
        _db.RecordSeen(path, _volume, 1, 5, 5);
        var file = _db.Find(path)!;
        void Sync(bool emptyCounts, params string[] known)
        {
            _engine.SyncTags(_db, file, path, emptyCounts, known);
            _engine.FinishTags(); // until then the stream is known to be out of date and is not asked
        }

        Sync(false, "Zebra", "Tear-jerkers"); // nothing at the file: what the folder file remembers
        Assert.Equal(["Drama", "Zebra"], _db.TagsOf(file.Id));
        _streams.Streams[stream] = "Sea,Elsewhere";
        Sync(false, "Zebra");
        Assert.Equal(["Elsewhere", "Sea"], _db.TagsOf(file.Id));
        _streams.Streams.Remove(stream);
        Sync(false); // lost on the way
        Assert.Equal(["Elsewhere", "Sea"], _db.TagsOf(file.Id));
        Sync(true); // removed on purpose
        Assert.Empty(_db.TagsOf(file.Id));

        var edit = _engine.Handle(new PipeRequest("tags.edit", Paths: [path, @"C:\Other\x.avi"]));
        Assert.Equal((1, @"C:\Other\x.avi"), (edit.Count, Assert.Single(edit.Outside!)));
        Assert.Equal(["Drama"], _engine.Handle(new PipeRequest("tags.change", Paths: [], Add: ["tear-jerkers"])).Words);
    }

    [Fact]
    public void Our_own_nfo_is_kept_in_order()
    {
        var raw = NfoFile.Create("One", 1999, [("Sea", false), ("Drama", true)]);
        var text = Encoding.UTF8.GetString(NfoFile.Renew(raw, [("Sea", false)], [("Drama", true), ("Comedy", true), ("Air", false)])!);
        Assert.Contains("<year>1999</year>\r\n  <genre>Comedy</genre>\r\n  <genre>Drama</genre>\r\n  <tag>Air</tag>\r\n</movie>", text);
        Assert.Null(NfoFile.Renew("<movie><title>A</title><plot>B</plot></movie>"u8.ToArray(), [], [("Sea", false)]));
    }
}
