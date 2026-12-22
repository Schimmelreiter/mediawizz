using System.IO.Pipes;
using System.Text;

namespace MediaWizz.Tests;

public class DecodeLogTests
{
    private static FileReport Film(double seconds, string container = "AVI") =>
        new() { Container = container, Duration = seconds, Video = new() { Codec = "mpeg4" } };

    private static DecodeLog Played(double seconds, long frames = 1000)
    {
        var log = new DecodeLog();
        log.Progress($"frame={frames}");
        log.Progress(FormattableString.Invariant($"out_time_us={(long)(seconds * 1e6)}"));
        return log;
    }

    [Fact]
    public void Container_oddities_do_not_count()
    {
        var log = Played(100);
        log.Message("[null @ 000001d2] Application provided invalid, non monotonically increasing dts to muxer in stream 0: 5 >= 5");
        log.Message("    Last message repeated 500 times");
        log.Message("[mp3float @ 0x55] Header missing");
        var r = log.Judge(Film(100), 0, "t");
        Assert.Equal((PlayState.Ok, 0, 0), (r.Result, r.Errors, r.Spots));
    }

    [Fact]
    public void Faults_are_counted_by_place()
    {
        var log = new DecodeLog();
        log.Progress("frame=10");
        for (var i = 0; i < 300; i++)
            log.Message($"[h264 @ 0x1] error while decoding MB {i} 3");
        log.Progress("out_time_us=60000000");
        log.Message("[h264 @ 0x1] error while decoding MB 9 9");
        log.Message("    Last message repeated 4 times");
        var r = log.Judge(Film(60), 0, "t");
        Assert.Equal((PlayState.Minor, 305, 2), (r.Result, r.Errors, r.Spots));
        Assert.Equal("00:00:00 [h264] error while decoding MB 0 3", Assert.Single(r.Messages));
        for (var s = 100; s < 200; s += 20)
        {
            log.Progress($"out_time_us={s}000000");
            log.Message("[h264 @ 0x1] error while decoding MB 1 1");
        }
        Assert.Equal(PlayState.Damaged, log.Judge(Film(190), 0, "t").Result);
    }

    [Fact]
    public void Soft_faults_never_mean_damaged()
    {
        var log = new DecodeLog();
        log.Progress("frame=1");
        for (var s = 0; s < 600; s += 10)
        {
            log.Progress($"out_time_us={s + 1}000000");
            log.Message("[wmv2 @ 0x1] dc overflow- block: 3 qscale: 4//");
        }
        Assert.Equal(PlayState.Minor, log.Judge(Film(600), 0, "t").Result);
    }

    [Fact]
    public void A_file_that_stops_early_is_damaged_unless_its_duration_is_a_guess()
    {
        var r = Played(24).Judge(Film(5055), 0, "t");
        Assert.Equal((PlayState.Damaged, true), (r.Result, r.EndsEarly));
        Assert.Contains("00:00:24", Text.Describe(new FileReport { Duration = 5055, Check = r }));
        Assert.Equal(PlayState.Ok, Played(24).Judge(Film(5055, "MPEG-PS"), 0, "t").Result);
        Assert.Equal(PlayState.Ok, Played(95).Judge(Film(100), 0, "t").Result);
    }

    [Fact]
    public void Nothing_decoded()
    {
        var log = new DecodeLog();
        log.Message("Error opening input files: Invalid data found when processing input");
        Assert.Equal(PlayState.Unplayable, log.Judge(new FileReport { Error = "x" }, 1, "t").Result);
        Assert.Equal(PlayState.Unplayable, new DecodeLog().Judge(Film(10), 1, "t").Result);
        Assert.Equal(PlayState.Empty, new DecodeLog().Judge(new FileReport { Container = "BDAV" }, 1, "t").Result);
        Assert.Equal(PlayState.Ok, Played(50, 0).Judge(new FileReport { Audio = [new()], Duration = 50 }, 0, "t").Result);
    }
}

public sealed class SfvFileTests : IDisposable
{
    private readonly string _folder = Path.Combine(Directory.CreateTempSubdirectory("mwz").FullName, "Ein Film");
    public SfvFileTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_folder)!, true);

    [Fact]
    public void Own_list_is_kept_complete()
    {
        var path = SfvFile.Save(_folder, new Dictionary<string, string> { ["b ä.avi"] = "00C0FFEE", ["a.avi"] = "12345678" })!;
        Assert.Equal("Ein Film.sfv", Path.GetFileName(path));
        var raw = File.ReadAllBytes(path);
        Assert.Equal([0xEF, 0xBB, 0xBF], raw[..3]);
        Assert.EndsWith("a.avi 12345678\r\nb ä.avi 00C0FFEE\r\n", Encoding.UTF8.GetString(raw));
        Assert.Null(SfvFile.Save(_folder, new Dictionary<string, string> { ["a.avi"] = "12345678", ["b ä.avi"] = "00C0FFEE" }));
        Assert.NotNull(SfvFile.Save(_folder, new Dictionary<string, string> { ["a.avi"] = "12345678" }));
        Assert.DoesNotContain("COFFEE", File.ReadAllText(path));
        Assert.NotNull(SfvFile.Save(_folder, new Dictionary<string, string>()));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void Foreign_list_is_only_added_to()
    {
        var foreign = Path.Combine(_folder, "release.sfv");
        var before = "; made by X\r\nTeil 1 \xe4.avi aabbccdd\r\nTeil 2.avi 11111111"u8.ToArray();
        before = Encoding.Latin1.GetBytes("; made by X\r\nTeil 1 ä.avi aabbccdd\r\nTeil 2.avi 11111111");
        File.WriteAllBytes(foreign, before);
        var sums = new Dictionary<string, string> { ["Teil 1 ä.avi"] = "AABBCCDD", ["Teil 2.avi"] = "22222222", ["Bonus ü.avi"] = "33333333", ["日本.avi"] = "44444444" };
        Assert.Equal(foreign, SfvFile.Save(_folder, sums));
        var after = File.ReadAllBytes(foreign);
        Assert.Equal(before, after[..before.Length]);
        Assert.Equal("\r\nBonus ü.avi 33333333\r\n", Encoding.Latin1.GetString(after[before.Length..]));
        Assert.Null(SfvFile.Save(_folder, sums));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void Lists_of_other_files_are_left_alone()
    {
        File.WriteAllText(Path.Combine(_folder, "Ein Film.sfv"), "cover.jpg 11111111\n");
        Assert.Equal("Ein Film (2).sfv", Path.GetFileName(SfvFile.Save(_folder, new Dictionary<string, string> { ["a.avi"] = "12345678" })));
    }
}

public sealed class CheckEngineTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mwz").FullName;
    private readonly Database _db;
    private readonly long _v;
    private readonly CheckSettings _all = new();
    private const string F = @"E:\P\Genre\Film";

    public CheckEngineTests()
    {
        _db = new Database(Path.Combine(_folder, "t.db"));
        _v = _db.UpsertVolume("v", "V", @"G:\", true);
    }

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_folder, true);
    }

    private FileRecord Measured(string path, long reference, long size = 10)
    {
        _db.RecordSeen(path, _v, reference, size, 1000);
        _db.SetReport(_db.Find(path)!, new FileReport { Name = "x", Measured = "m" });
        return _db.Find(path)!;
    }

    [Fact]
    public void Order_by_hand_arrivals_movies_clips()
    {
        Measured(@"E:\P\A\Clips\1.avi", 1);
        Measured(@"E:\P\B\Film\2.avi", 2);
        Measured(@"E:\P\C\Clips\3.avi", 3);
        Measured(@"E:\P\D\Clips\4.avi", 4);
        Assert.Equal(4, _db.RankFiles(p => p.Contains("Film")));
        Assert.Equal(0, _db.RankFiles(_ => true));
        _db.SetArrival(@"E:\P\C\Clips\3.avi");
        Assert.False(_db.IsWantedByHand(_v));
        Assert.Equal(1, _db.RequestCheck(@"E:\P\D"));
        Assert.True(_db.IsWantedByHand(_v));
        var order = new List<string>();
        while (_db.NextToCheck(_v, _all, true) is { } t)
        {
            order.Add(Path.GetFileName(t.File.Path.Replace('\\', '/'))[..1]);
            _db.SetPlayed(t.File, new CheckReport { Time = "t" });
            _db.SetChecksum(t.File, "12345678", null, null, null);
            _db.Checked(t.File);
        }
        Assert.Equal("4321".ToCharArray().Select(c => c.ToString()), order.Select(o => o).Take(2).Concat(["2", "1"]));
        Assert.Equal(["4", "3", "2", "1"], order);
    }

    [Fact]
    public void Switched_off_parts_are_not_done()
    {
        Measured(F + @"\a.avi", 1);
        Assert.Null(_db.NextToCheck(_v, new CheckSettings { Playback = false, Checksums = false }, true));
        Assert.Equal((true, false), Do(new CheckSettings { Checksums = false }, true));
        Assert.Equal((false, true), Do(new CheckSettings { Playback = false }, true));
        Assert.Equal((false, true), Do(new CheckSettings(), false)); // no ffmpeg
        Assert.Equal((1L, 10L), _db.CountToCheck(_all, true));
        (bool, bool) Do(CheckSettings s, bool can) => _db.NextToCheck(_v, s, can) is { } t ? (t.Play, t.Checksum) : default;
    }

    [Fact]
    public void Results_reach_the_folder_and_an_edit_discards_them()
    {
        var a = Measured(F + @"\a.avi", 1);
        _db.FolderWritten(F);
        _db.SetPlayed(a, new CheckReport { Time = "t", Result = PlayState.Damaged, Spots = 9, Messages = ["m"] });
        _db.SetChecksum(a, "0000BEEF", null, null, null);
        Assert.Empty(_db.DirtyFolders(_v, 5)); // collected for a while
        _db.FolderReady(F);
        Assert.Equal([F], _db.DirtyFolders(_v, 5));
        var report = _db.ReportsIn(F).Single();
        Assert.Equal(("0000BEEF", PlayState.Damaged), (report.Crc32, report.Check!.Result));
        var back = FolderFile.Parse(FolderFile.Write([report]))["a.avi"];
        Assert.Equal(("0000BEEF", PlayState.Damaged, 9), (back.Crc32, back.Check!.Result, back.Check.Spots));
        Assert.Equal("damaged", _db.Problems(5).Single().Kind);
        Assert.Equal("0000BEEF", _db.ChecksumsIn(F)["a.avi"]);

        _db.RecordSeen(a.Path, _v, 1, 11, 2000);
        Assert.Equal((null, "edited"), _db.GetChecksum(_db.Find(a.Path)!));
        Assert.Equal(0, _db.CountProblems());
        Assert.False(_db.SetPlayed(a, new CheckReport()));
    }

    [Fact]
    public void Moved_file_is_verified_and_old_checksums_come_round_again()
    {
        var a = Measured(F + @"\a.avi", 1);
        _db.SetPlayed(a, new CheckReport { Time = "t" });
        _db.SetChecksum(a, "0000BEEF", null, null, null);
        Assert.Null(_db.NextToCheck(_v, _all, true));
        var v2 = _db.UpsertVolume("w", "W", @"H:\", true);
        _db.RecordSeen(a.Path, v2, 5, 10, 1000);
        var task = _db.NextToCheck(v2, _all, true)!;
        Assert.Equal((false, true, "verify"), (task.Play, task.Checksum, task.File.State));
        _db.SetChecksum(task.File, "0000BEEF", null, null, null);
        Assert.Null(_db.NextToCheck(v2, _all, true));
        Assert.Null(_db.NextToCheck(v2, new CheckSettings { VerifyAfterDays = 1 }, true));
    }

    [Fact]
    public void Accepting_settles_a_mismatch()
    {
        var a = Measured(F + @"\a.avi", 1);
        _db.SetChecksum(a, "AAAAAAAA", "corrupt", "BBBBBBBB", "AAAAAAAA -> BBBBBBBB");
        Assert.Empty(_db.ChecksumsIn(F));
        Assert.Equal("corrupt", _db.Problems(5).Single().Kind);
        Assert.Equal("BBBBBBBB", _db.AcceptChecksum(a.Path));
        Assert.Null(_db.AcceptChecksum(a.Path));
        Assert.Equal(("BBBBBBBB", "ok"), _db.GetChecksum(a));
        Assert.Equal(0, _db.CountProblems());
    }

    [Fact]
    public void Settings_round_trip()
    {
        var s = Settings.Parse("check:\n  playback: false\n  ffmpeg: ' \"D:\\x\\ffmpeg.exe\" '\n");
        Assert.False(s.Check.Playback);
        Assert.True(s.Check.Checksums);
        Assert.Equal(@"D:\x\ffmpeg.exe", s.Check.Ffmpeg);
        Assert.False(Settings.Parse(s.ToYaml()).Check.Playback);
        Assert.NotEmpty(new Settings { Check = new() { Threads = 0 } }.Normalise());
    }
}
