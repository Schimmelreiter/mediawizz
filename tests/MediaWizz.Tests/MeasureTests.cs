namespace MediaWizz.Tests;

public class MediaInfoReportTests
{
    private const string Mpeg1 = """
        {"creatingLibrary":{"name":"MediaInfoLib"},"media":{"@ref":"x","track":[
        {"@type":"General","Format":"MPEG-PS","Duration":"100.040","OverallBitRate":"1300000"},
        {"@type":"Video","Format":"MPEG Video","Format_Version":"1","Width":"352","Height":"288","DisplayAspectRatio":"1.333",
         "BitRate":"1150000","BitRate_Mode":"CBR","FrameRate":"25.000","ScanType":"Progressive"},
        {"@type":"Audio","Format":"MPEG Audio","Format_Version":"1","Format_Profile":"Layer 2","Channels":"2","BitRate":"224000"}]}}
        """;

    [Fact]
    public void Reads_the_main_values()
    {
        var r = MediaInfoReport.Parse(Mpeg1);
        Assert.Null(r.Error);
        Assert.Equal("mpeg1video", r.Video!.Codec);
        Assert.Equal((352, 288), (r.Video.Width, r.Video.Height));
        Assert.Equal(1150, r.Video.BitrateKbit);
        Assert.Equal(0.454, r.Video.BitsPerPixel);
        Assert.Equal("cbr", r.Video.BitrateMode);
        Assert.Equal("mp2", r.Audio.Single().Codec);
        Assert.Equal(100, r.Duration);
        Assert.False(r.Truncated);
    }

    [Fact]
    public void Missing_video_bitrate_is_estimated()
    {
        var r = MediaInfoReport.Parse(Mpeg1.Replace("\"BitRate\":\"1150000\",", ""));
        Assert.Equal(1300 - 224, r.Video!.BitrateKbit);
        Assert.True(r.Video.BitrateEstimated);
    }

    [Fact]
    public void Absurd_bitrates_are_dropped() =>
        Assert.True(MediaInfoReport.Parse(Mpeg1.Replace("1150000", "4211575000")).Video!.BitrateKbit < 2000);

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"media\":null}")]
    [InlineData("{\"media\":{\"track\":[{\"@type\":\"General\",\"FileSize\":\"5\"}]}}")]
    public void Unknown_files_get_an_error(string json) => Assert.NotNull(MediaInfoReport.Parse(json).Error);

    [Fact]
    public void Truncated_files_are_marked() =>
        Assert.True(MediaInfoReport.Parse(Mpeg1.Replace("\"OverallBitRate\"", "\"extra\":{\"IsTruncated\":\"Yes\"},\"OverallBitRate\"")).Truncated);

    [Theory]
    [InlineData("DIV3", "msmpeg4v3")]
    [InlineData("MP42", "msmpeg4v2")]
    [InlineData("XVID", "mpeg4")]
    public void Old_divx_is_told_from_mpeg4(string id, string codec) =>
        Assert.Equal(codec, MediaInfoReport.Parse(
            "{\"media\":{\"track\":[{\"@type\":\"Video\",\"Format\":\"MPEG-4 Visual\",\"CodecID\":\"" + id + "\"}]}}").Video!.Codec);
}

public sealed class FolderFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mwz").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private static FileReport Sample(string name) => new()
    {
        Name = name,
        Size = 971457673,
        Modified = "2022-07-04T00:18:54Z",
        Measured = "2026-12-22T12:00:00Z",
        Container = "MPEG-4",
        Duration = 6544.6,
        BitrateKbit = 1187,
        Video = new() { Codec = "h264", Width = 464, Height = 352, Fps = 29.97, BitrateKbit = 930, BitsPerPixel = 0.19, Encoder = "x264" },
        Audio = [new() { Codec = "aac", Channels = 2, Language = "de" }],
        Check = new() { Time = "2026-12-22T13:00:00Z", Errors = 1, Messages = ["[h264] error: \"bad\" \\ block"] },
    };

    [Theory]
    [InlineData("a.mp4")]
    [InlineData("Ein \"Film\" & Süßes: #1 \\ 😀 \u0085\u2028.avi")]
    [InlineData("- no: yes.mkv")]
    public void Round_trip(string name)
    {
        var text = FolderFile.Write([Sample(name)]);
        var back = FolderFile.Parse(text)[name];
        Assert.Equal(text, FolderFile.Write([back]));
        Assert.Equal(29.97, back.Video!.Fps);
        Assert.Equal(1, back.Check!.Errors);
    }

    [Fact]
    public void Saved_only_when_changed_and_folder_date_is_kept()
    {
        var path = Path.Combine(_folder, ".movie.yaml");
        var date = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(_folder, date);
        Assert.True(FolderFile.Save(path, [Sample("b.avi"), Sample("a.avi")]));
        Assert.Equal(date, Directory.GetLastWriteTimeUtc(_folder));
        Assert.False(FolderFile.Save(path, [Sample("a.avi"), Sample("b.avi")]));
        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.Hidden));
        Assert.True(FolderFile.Save(path, [Sample("a.avi")]));
        Assert.True(FolderFile.Save(path, []));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void Foreign_files_are_left_alone()
    {
        var path = Path.Combine(_folder, ".movie.yaml");
        File.WriteAllText(path, "title: mine\n");
        Assert.False(FolderFile.Save(path, []));
        Assert.Empty(FolderFile.Load(path));
        Assert.Empty(FolderFile.Parse("a: [broken"));
        Assert.Empty(FolderFile.Parse("version: 99\nfiles: []\n"));
    }
}

public sealed class MeasureDatabaseTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mwz").FullName;
    private readonly Database _db;
    private readonly long _v;
    private const string F = @"E:\P\G\Film";

    public MeasureDatabaseTests()
    {
        _db = new Database(Path.Combine(_folder, "t.db"));
        _v = _db.UpsertVolume("v", "V", @"G:\", true);
    }

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_folder, true);
    }

    private FileRecord See(string path, long reference, long size = 10)
    {
        _db.RecordSeen(path, _v, reference, size, 1000);
        return _db.Find(path)!;
    }

    [Fact]
    public void Folder_is_written_after_its_last_file()
    {
        var a = See(F + @"\a.avi", 1);
        var b = See(F + @"\b.avi", 2);
        See(F + @"\CD2\c.avi", 3);
        Assert.Equal(3, _db.NextToMeasure(_v, 10).Count);
        Assert.True(_db.SetReport(a, new FileReport { Name = "a.avi" }));
        Assert.Empty(_db.DirtyFolders(_v, 10));
        Assert.True(_db.SetReport(b, new FileReport { Name = "b.avi" }));
        Assert.Equal([F], _db.DirtyFolders(_v, 10));
        Assert.Equal(["a.avi", "b.avi"], _db.ReportsIn(F).Select(r => r.Name).Order());
        _db.FolderWritten(F);
        Assert.Empty(_db.DirtyFolders(_v, 10));
        Assert.Equal(1, _db.CountWaiting());
    }

    [Fact]
    public void Looking_for_folders_stays_fast()
    {
        for (var i = 0; i < 6000; i++)
        {
            var file = See($@"E:\P\G\Film {i / 3}\{i % 3}.avi", i);
            if (i % 3 == 0)
                _db.SetReport(file, new FileReport());
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(_db.DirtyFolders(_v, 200));
        Assert.True(clock.ElapsedMilliseconds < 1000, $"{clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Postponed_files_do_not_hold_up_the_folder()
    {
        var a = See(F + @"\a.avi", 1);
        var b = See(F + @"\b.avi", 2);
        _db.SetReport(a, new FileReport());
        _db.Postpone(b, TimeSpan.FromHours(1));
        Assert.Empty(_db.NextToMeasure(_v, 10));
        Assert.Equal([F], _db.DirtyFolders(_v, 10));
    }

    [Fact]
    public void An_edit_discards_the_report_and_a_rename_keeps_it()
    {
        var a = See(F + @"\a.avi", 1);
        _db.SetReport(a, new FileReport { Name = "a.avi" });
        _db.FolderWritten(F);
        _db.Rename(a.Path, F + @"\z.avi", folder: false);
        Assert.Equal("z.avi", _db.ReportsIn(F).Single().Name);
        Assert.Equal([F], _db.DirtyFolders(_v, 10));
        See(F + @"\z.avi", 1, size: 11);
        Assert.Empty(_db.ReportsIn(F));
        Assert.False(_db.SetReport(a, new FileReport())); // measured before the edit
    }

    [Fact]
    public void Folder_rename_over_old_records()
    {
        See(F + @"\a.avi", 1);
        See(@"E:\P\G\Neu\a.avi", 2);
        _db.MarkDeleted(@"E:\P\G\Neu\a.avi", _v, 2);
        Assert.Equal(1, _db.Rename(F, @"E:\P\G\Neu", folder: true));
        Assert.Equal("new", _db.Find(@"E:\P\G\Neu\a.avi")!.State);
    }

    [Fact]
    public void Hard_links_are_followed_one_by_one()
    {
        var engine = new Engine(null!, _folder, new Log(Path.Combine(_folder, "logs")));
        engine.Attach(_db, new Settings());
        var paths = new LibraryPaths([]);
        paths.Add(@"E:\P", @"G:\");
        engine.AttachPaths(paths);
        var existing = new HashSet<string> { @"G:\Film\a.avi", @"G:\Clips\x.avi" };
        engine.Exists = existing.Contains;
        See(@"E:\P\Film\a.avi", 7);
        See(@"E:\P\Clips\x.avi", 7);

        existing.Remove(@"G:\Clips\x.avi");
        existing.Add(@"G:\Clips\y.avi");
        engine.Apply(_db, _v, new Change(ChangeKind.Renamed, @"G:\Clips\y.avi", @"G:\Clips\x.avi", 7, false), "v");
        Assert.Equal([@"E:\P\Clips\y.avi", @"E:\P\Film\a.avi"], _db.FindByReference(_v, 7).Select(r => r.Path).Order());

        existing.Remove(@"G:\Clips\y.avi");
        engine.Apply(_db, _v, new Change(ChangeKind.Modified, @"G:\Clips\y.avi", null, 7, false), "v");
        Assert.Equal([@"E:\P\Film\a.avi"], _db.FindByReference(_v, 7).Select(r => r.Path));
    }
}
