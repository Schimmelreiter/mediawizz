using System.IO.Pipes;

namespace MediaWizz.Tests;

public class LibraryPathsTests
{
    private static LibraryPaths Sample()
    {
        var paths = new LibraryPaths(["Private"]);
        paths.Add(@"E:\Media\Videos", @"E:\Media\Videos");
        paths.Add(@"E:\Media\Videos\Drama", @"G:\Videos\Drama");
        paths.Add(@"E:\Media\Videos\Classics (FR 1960)", @"H:\");
        return paths;
    }

    [Fact]
    public void Junction_targets_map_to_logical_paths()
    {
        var paths = Sample();
        Assert.Equal(@"E:\Media\Videos\Drama\Film\a.avi", paths.ToLogical(@"G:\Videos\Drama\Film\a.avi"));
        Assert.Equal(@"E:\Media\Videos\Classics (FR 1960)\Film\b.avi", paths.ToLogical(@"H:\Film\b.avi"));
        Assert.Equal(@"E:\Media\Videos\Other\c.avi", paths.ToLogical(@"E:\Media\Videos\Other\c.avi"));
        Assert.Null(paths.ToLogical(@"G:\Videos\Drama2\x.avi"));
        Assert.Null(paths.ToLogical(@"D:\x.avi"));
    }

    [Fact]
    public void Logical_paths_map_back()
    {
        var paths = Sample();
        Assert.Equal(@"G:\Videos\Drama\Film\a.avi", paths.ToPhysical(@"E:\Media\Videos\Drama\Film\a.avi"));
        Assert.Equal(@"H:\Film\b.avi", paths.ToPhysical(@"E:\Media\Videos\Classics (FR 1960)\Film\b.avi"));
    }

    [Fact]
    public void Second_views_and_excluded_targets_are_dropped()
    {
        var links = LibraryPaths.Distinct(
        [
            new(@"E:\P", @"E:\P"),
            new(@"E:\P\Filme\A", @"C:\mnt\1\A\Filme"),
            new(@"E:\P\Filme\Sites", @"C:\mnt\2\Sites"),
            new(@"E:\P\Filme\Tarnung", @"C:\mnt\1\Private\Filme"),
            new(@"E:\P\Genres\A", @"C:\mnt\1\A"),
            new(@"E:\P\Genres\Sites", @"C:\mnt\2\Sites"),
        ], ["Private"]);
        Assert.Equal([@"E:\P", @"E:\P\Genres\A", @"E:\P\Genres\Sites"], links.Select(l => l.Logical).Order());
    }

    [Fact]
    public void Excluded_folder_names_anywhere()
    {
        var paths = Sample();
        Assert.True(paths.IsExcluded(@"E:\Media\Videos\Private\x.avi"));
        Assert.True(paths.IsExcludedFolder(@"E:\Media\Videos\private"));
        Assert.False(paths.IsExcluded(@"E:\Media\Videos\Drama\Private.avi"));
    }
}

public class FolderLayoutTests
{
    private static FolderLayout Sample() => new Settings
    {
        Layouts =
        [
            new() { Pattern = @"<Genre> (<Label>)\<Movie>", GenreAsTag = true },
            new() { Pattern = @"Clips\<Genre>", Kind = ContentKind.Clips, GenreAsTag = true },
            new() { Pattern = @"<Genre>\<Series>\<Movie>", GenreAsTag = true, SeriesAsTag = true },
            new() { Pattern = @"<Genre>\<Movie>", GenreAsTag = true, SeriesAsTag = false },
        ],
    }.CreateFolderLayout();

    [Fact]
    public void Single_movie_and_series()
    {
        var layout = Sample();
        var single = layout.Match(@"Drama\Ein Film (2001)")!;
        Assert.Equal("Drama", single.Genre);
        Assert.Equal("Ein Film (2001)", single.Movie);
        Assert.Null(single.Series);
        Assert.Equal(["Drama"], single.AutomaticTags());

        var series = layout.Match(@"Drama\Crime Nights\Crime Nights 043")!;
        Assert.Equal("Crime Nights", series.Series);
        Assert.Equal(["Drama", "Crime Nights"], series.AutomaticTags());
        Assert.Equal(@"Drama\Crime Nights\Crime Nights 043", series.MovieFolder);
    }

    [Fact]
    public void Part_folders_belong_to_the_movie_above()
    {
        var match = Sample().Match(@"Drama\Ein Film\CD2")!;
        Assert.Equal("Ein Film", match.Movie);
        Assert.Null(match.Series);
        Assert.Equal("CD2", match.PartFolder);

        var dvd = Sample().Match(@"Drama\Serie\Folge 1\VIDEO_TS")!;
        Assert.Equal("Folge 1", dvd.Movie);
        Assert.Equal("Serie", dvd.Series);
    }

    [Fact]
    public void Text_and_placeholders_in_one_folder_name()
    {
        var match = Sample().Match(@"Classics (FR 1960)\Der Film")!;
        Assert.Equal("Classics", match.Genre);
        Assert.Equal("FR 1960", match.Values["Label"]);
        Assert.Equal("Der Film", match.Movie);
    }

    [Fact]
    public void Clips_and_nothing()
    {
        var clips = Sample().Match(@"Clips\Drama")!;
        Assert.Equal(ContentKind.Clips, clips.Layout.Kind);
        Assert.Null(clips.MovieFolder);
        Assert.Null(Sample().Match(@"Drama"));
        Assert.Null(Sample().Match(@"a\b\c\d"));
    }

    [Theory]
    [InlineData(@"<Genre>\<Genre>", ContentKind.Movie)]
    [InlineData(@"<Genre>\<Series>", ContentKind.Movie)]
    [InlineData(@"<Genre\<Movie>", ContentKind.Movie)]
    [InlineData(@"<Gen re>\<Movie>", ContentKind.Movie)]
    public void Bad_patterns_are_reported(string pattern, ContentKind kind) =>
        Assert.NotNull(FolderLayout.Validate(new Layout { Pattern = pattern, Kind = kind }));

    [Fact]
    public void Good_patterns_pass() =>
        Assert.Null(FolderLayout.Validate(new Layout { Pattern = @"Genres\<Genre>\*\<Movie>" }));
}

public class SettingsTests
{
    [Fact]
    public void Yaml_round_trip()
    {
        var s = new Settings { Language = "de", Roots = [@"E:\Media\Videos\"], Exclude = ["Private", "private"] };
        s.Load.QuietHours = ["22:00-06:00"];
        s.Layouts.Add(new Layout { Pattern = @"<Genre> (<Label>)\<Movie>" });
        Assert.Empty(s.Normalise());
        var back = Settings.Parse(s.ToYaml());
        Assert.Equal("de", back.Language);
        Assert.Equal([@"E:\Media\Videos"], back.Roots);
        Assert.Equal(["Private"], back.Exclude);
        Assert.Equal(3, back.Layouts.Count);
        Assert.Equal(@"<Genre> (<Label>)\<Movie>", back.Layouts[2].Pattern);
        Assert.Equal(["22:00-06:00"], back.Load.QuietHours);
    }

    [Fact]
    public void Defaults_when_empty() => Assert.Equal(2, Settings.Parse("").Layouts.Count);

    [Fact]
    public void Problems_are_listed()
    {
        var s = Settings.Parse("load:\n  cpu_limit_percent: 2\n  quiet_hours: ['abends']\nlayouts:\n  - pattern: '<Genre>'\n");
        var problems = s.Normalise();
        Assert.Equal(3, problems.Count);
    }

    [Fact]
    public void Extensions_are_normalised()
    {
        var s = new Settings { Extensions = ["AVI", ".Mkv", "mkv"] };
        s.Normalise();
        Assert.Equal([".avi", ".mkv"], s.Extensions);
        Assert.True(s.IsMediaFile(@"x\Film.MKV"));
        Assert.False(s.IsMediaFile(@"x\Film.nfo"));
    }

    [Fact]
    public void Time_ranges_over_midnight()
    {
        Assert.True(TimeRange.TryParse("22:00-6:00", out var night));
        Assert.True(night.Contains(new TimeOnly(23, 0)));
        Assert.True(night.Contains(new TimeOnly(5, 59)));
        Assert.False(night.Contains(new TimeOnly(6, 0)));
        Assert.True(TimeRange.TryParse("18:00-23:30", out var evening));
        Assert.False(evening.Contains(new TimeOnly(23, 30)));
        Assert.False(TimeRange.TryParse("18:00-18:00", out _));
    }

    [Fact]
    public void Data_location_order()
    {
        Assert.Equal(Path.GetFullPath("/x/y"), DataLocation.Resolve("/x/y", () => "/z"));
        if (Environment.GetEnvironmentVariable(DataLocation.EnvironmentVariable) is null)
        {
            Assert.Equal(Path.GetFullPath("/z"), DataLocation.Resolve(null, () => "/z"));
            Assert.Equal(DataLocation.Default, DataLocation.Resolve(null, () => null));
        }
    }
}

public class LoadGovernorTests
{
    private static readonly DateTime T0 = new(2026, 12, 22, 12, 0, 0);
    private const double MB = 1024 * 1024;

    private static LoadSample Sample(int seconds, double cpu, double reads = 0, double own = 0, bool online = true) =>
        new(T0.AddSeconds(seconds), cpu, new Dictionary<string, VolumeLoad> { ["v1"] = new(online, reads, own) });

    [Fact]
    public void Busy_processor_pauses_and_calm_resumes_later()
    {
        var g = new LoadGovernor(new LoadSettings { CpuLimitPercent = 60, ResumeAfterSeconds = 60 }, []);
        Assert.True(g.Decide(Sample(0, 10))[0].MayWork);
        Assert.Equal(PauseReason.Cpu, g.Decide(Sample(5, 90))[0].Reason);
        Assert.Equal(PauseReason.Settling, g.Decide(Sample(10, 10))[0].Reason);
        Assert.Equal(PauseReason.Settling, g.Decide(Sample(60, 10))[0].Reason);
        Assert.True(g.Decide(Sample(70, 10))[0].MayWork);
    }

    [Fact]
    public void Other_readers_pause_only_their_volume_and_own_reads_do_not_count()
    {
        var g = new LoadGovernor(new LoadSettings { ForeignReadLimitMbPerSecond = 1, ResumeAfterSeconds = 30 }, []);
        var sample = new LoadSample(T0, 5, new Dictionary<string, VolumeLoad>
        {
            ["v1"] = new(true, 8 * MB, 0),
            ["v2"] = new(true, 50 * MB, 49.5 * MB),
        });
        var d = g.Decide(sample);
        Assert.Equal(PauseReason.ForeignReads, d[0].Reason);
        Assert.Equal(8, d[0].Value, 3);
        Assert.True(d[1].MayWork);
    }

    [Fact]
    public void Read_ahead_is_told_from_other_readers_by_listening()
    {
        var g = new LoadGovernor(new LoadSettings { ForeignReadLimitMbPerSecond = 1, ResumeAfterSeconds = 60 }, []);
        PauseReason At(int s, double reads, double own) => g.Decide(Sample(s, 5, reads * MB, own * MB))[0].Reason;
        Assert.Equal(PauseReason.None, At(0, 0, 0));
        Assert.Equal(PauseReason.None, At(5, 15, 10)); // read-ahead, less than our own
        Assert.Equal(PauseReason.Listening, At(10, 30, 10)); // suspicious
        Assert.Equal(PauseReason.Listening, At(15, 2, 1)); // the last file ends
        Assert.Equal(PauseReason.None, At(20, 0, 0)); // nobody there: go on at once
        Assert.Equal(PauseReason.None, At(100, 12, 10));
        Assert.Equal(PauseReason.Listening, At(110, 12, 10)); // time to listen again
        Assert.Equal(PauseReason.ForeignReads, At(115, 3, 0)); // somebody is there
        Assert.Equal(PauseReason.Settling, At(120, 0, 0)); // gone again, but only just
        Assert.Equal(PauseReason.None, At(180, 0, 0));
    }

    [Fact]
    public void A_film_being_played_is_no_reason_to_stop_but_a_copy_is()
    {
        var g = new LoadGovernor(new LoadSettings { ResumeAfterSeconds = 60 }, []);
        VolumeDecision At(int s, double reads) => g.Decide(Sample(s, 5, reads * MB, 0))[0];
        Assert.True(At(0, 4).MayWork); // a player
        Assert.True(At(5, 12).MayWork); // a film of very high quality
        var copy = At(10, 80);
        Assert.Equal((PauseReason.ForeignReads, 80), (copy.Reason, Math.Round(copy.Value)));
        // The copy is through: what is shown is the wait, not a rate of next to nothing.
        var after = At(15, 0.1);
        Assert.Equal((PauseReason.Settling, 60), (after.Reason, Math.Round(after.Value)));
        var later = At(55, 0);
        Assert.Equal((PauseReason.Settling, 20), (later.Reason, Math.Round(later.Value)));
        Text.Use("de");
        try
        {
            Assert.Equal("wieder ruhig, weiter in 20 s", LoadGovernor.Describe(later));
        }
        finally
        {
            Text.Use(null);
        }
        Assert.True(At(75, 3).MayWork);
    }

    [Fact]
    public void Settings_of_the_first_versions_get_the_new_read_limit()
    {
        // Their files hold the default of then; a value somebody chose stays.
        Assert.Equal(20, Settings.Parse("version: 1\nload:\n  foreign_read_limit_mb_per_second: 1\n").Load.ForeignReadLimitMbPerSecond);
        Assert.Equal(5, Settings.Parse("version: 1\nload:\n  foreign_read_limit_mb_per_second: 5\n").Load.ForeignReadLimitMbPerSecond);
        Assert.Equal(1, Settings.Parse("version: 2\nload:\n  foreign_read_limit_mb_per_second: 1\n").Load.ForeignReadLimitMbPerSecond);
        Assert.Equal(20, new Settings().Load.ForeignReadLimitMbPerSecond);
        Assert.Equal(2, Settings.Parse("version: 1\n").Version);
    }

    [Fact]
    public void Volume_busy_during_a_hand_pause_is_still_tracked()
    {
        var g = new LoadGovernor(new LoadSettings { ResumeAfterSeconds = 30 }, []) { UserPaused = true };
        Assert.Equal(PauseReason.User, g.Decide(Sample(0, 5, 50 * MB))[0].Reason);
        g.UserPaused = false;
        Assert.Equal(PauseReason.Settling, g.Decide(Sample(10, 5, 0))[0].Reason);
        Assert.True(g.Decide(Sample(40, 5, 0))[0].MayWork);
    }

    [Fact]
    public void Quiet_hours_and_offline()
    {
        TimeRange.TryParse("11:30-12:30", out var quiet);
        var g = new LoadGovernor(new LoadSettings(), [quiet]);
        Assert.Equal(PauseReason.QuietHours, g.Decide(Sample(0, 0))[0].Reason);
        Assert.Equal(PauseReason.Offline, g.Decide(Sample(0, 0, online: false))[0].Reason);
        Assert.True(g.Decide(Sample(3600, 0))[0].MayWork);
    }
}

public sealed class DatabaseTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mwz").FullName;
    private readonly Database _db;
    private readonly long _v1;
    private readonly long _v2;

    public DatabaseTests()
    {
        _db = new Database(Path.Combine(_folder, "test.db"));
        _v1 = _db.UpsertVolume(@"\\?\Volume{1}\", "Disk 1", @"G:\", true);
        _v2 = _db.UpsertVolume(@"\\?\Volume{2}\", "Disk 2", @"H:\", true);
    }

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_folder, true);
    }

    private const string A = @"E:\Media\Videos\Drama\Film\a.avi";

    [Fact]
    public void New_unchanged_edited()
    {
        Assert.Equal(SeenResult.New, _db.RecordSeen(A, _v1, 11, 100, 1000));
        Assert.Equal(SeenResult.Unchanged, _db.RecordSeen(A.ToUpperInvariant(), _v1, 11, 100, 1000));
        Assert.Equal(SeenResult.Changed, _db.RecordSeen(A, _v1, 11, 101, 1000));
        Assert.Equal(1, _db.CountFiles());
        Assert.Equal(1, _db.CountWaiting());
    }

    [Fact]
    public void Moved_to_another_volume_is_verified_again_and_the_old_delete_is_ignored()
    {
        _db.RecordSeen(A, _v1, 11, 100, 1000);
        Assert.Equal(SeenResult.Moved, _db.RecordSeen(A, _v2, 77, 100, 1000));
        // Never measured yet, so it stays waiting as new (a measured one would become "verify").
        Assert.Equal("new", _db.Find(A)!.State);
        Assert.False(_db.MarkDeleted(A, _v1, 11));
        Assert.True(_db.MarkDeleted(A, _v2, 77));
        Assert.Equal(0, _db.CountFiles());
        Assert.Equal(SeenResult.Moved, _db.RecordSeen(A, _v2, 78, 100, 1000));
    }

    [Fact]
    public void Rename_file_and_folder()
    {
        _db.RecordSeen(A, _v1, 11, 100, 1000);
        _db.RecordSeen(@"E:\Media\Videos\Drama\Film\b.avi", _v1, 12, 100, 1000);
        _db.RecordSeen(@"E:\Media\Videos\Drama\Filmchen\c.avi", _v1, 13, 100, 1000);
        Assert.Equal(1, _db.Rename(A, @"E:\Media\Videos\Drama\Film\a2.avi", folder: false));
        Assert.Equal(2, _db.Rename(@"E:\Media\Videos\Drama\Film", @"E:\Media\Videos\Drama\Der Film", folder: true));
        Assert.NotNull(_db.Find(@"E:\Media\Videos\Drama\Der Film\a2.avi"));
        Assert.NotNull(_db.Find(@"E:\Media\Videos\Drama\Filmchen\c.avi"));
        Assert.Equal(2, _db.PathsUnder(@"E:\Media\Videos\Drama\Der Film", _v1).Count);
        Assert.Equal(12, _db.FindByReference(_v1, 12).Single().FileReference);
    }

    [Fact]
    public void Journal_position_and_backup()
    {
        _db.SetJournalPosition(_v1, 5, 1234);
        Assert.Equal((5L, 1234L), _db.GetJournalPosition(_v1));
        Assert.Equal((null, null), _db.GetJournalPosition(_v2));
        var backups = Path.Combine(_folder, "backup");
        var file = _db.Backup(backups, keep: 1);
        Assert.True(File.Exists(file));
        Assert.NotNull(_db.LastBackup(backups));
        _db.AddEvent("test", A, "detail");
        Assert.Equal("test", _db.RecentEvents(5)[0].Kind);
        Assert.Equal(0, _db.ForgetEvents(TimeSpan.FromDays(1)));
        Assert.True(_db.ForgetEvents(TimeSpan.FromSeconds(-5)) > 0);
        Assert.Empty(_db.RecentEvents(5));
    }

    [Fact]
    public void Engine_applies_journal_entries()
    {
        var engine = new Engine(null!, _folder, new Log(Path.Combine(_folder, "logs")));
        var settings = new Settings { Exclude = ["Private"] };
        settings.Normalise();
        engine.Exists = _ => false;
        engine.Attach(_db, settings);
        var paths = new LibraryPaths(settings.Exclude);
        paths.Add(@"E:\Media\Videos\Drama", @"G:\Videos\Drama");
        engine.AttachPaths(paths);

        _db.RecordSeen(A, _v1, 11, 100, 1000);
        engine.Apply(_db, _v1, new Change(ChangeKind.Renamed, @"G:\Videos\Drama\Neu", @"G:\Videos\Drama\Film", 50, true), "v1");
        Assert.NotNull(_db.Find(@"E:\Media\Videos\Drama\Neu\a.avi"));
        engine.Apply(_db, _v1, new Change(ChangeKind.Deleted, @"G:\Videos\Drama\Neu\a.avi", null, 11, false), "v1");
        Assert.Equal("deleted", _db.Find(@"E:\Media\Videos\Drama\Neu\a.avi")!.State);
        // Folder gone as well: only the file ID is known.
        _db.RecordSeen(@"E:\Media\Videos\Drama\Weg\d.avi", _v1, 21, 5, 5);
        engine.Apply(_db, _v1, new Change(ChangeKind.Deleted, null, null, 21, false), "v1");
        Assert.Equal("deleted", _db.Find(@"E:\Media\Videos\Drama\Weg\d.avi")!.State);
        // Not media, excluded, outside the roots: ignored.
        engine.Apply(_db, _v1, new Change(ChangeKind.Deleted, @"G:\Videos\Drama\x.nfo", null, 1, false), "v1");
        engine.Apply(_db, _v1, new Change(ChangeKind.Deleted, @"G:\Other\x.avi", null, 1, false), "v1");
        Assert.Equal(0, _db.CountFiles());
    }
}

public class PipeTests
{
    [Fact]
    public async Task Request_and_answer()
    {
        var name = "mwz-test-" + Guid.NewGuid().ToString("N")[..8];
        using var stop = new CancellationTokenSource();
        var server = Pipe.ServeAsync(
            () => new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous),
            r => Task.FromResult(r.Command == "settings.get"
                ? new PipeResponse(true, Settings: new Settings { Language = "de" })
                : new PipeResponse(false, "nope")),
            _ => { },
            stop.Token);

        var answer = await Pipe.AskAsync(new PipeRequest("settings.get"), TimeSpan.FromSeconds(10), name);
        Assert.True(answer!.Ok);
        Assert.Equal("de", answer.Settings!.Language);
        var refused = await Pipe.AskAsync(new PipeRequest("x"), TimeSpan.FromSeconds(10), name);
        Assert.False(refused!.Ok);
        stop.Cancel();
        await server;
        Assert.Null(await Pipe.AskAsync(new PipeRequest("status"), TimeSpan.FromMilliseconds(300), name));
    }
}

public class TextTests
{
    [Fact]
    public void Both_languages_have_every_text() =>
        Assert.Equal(Text.EnglishKeys.Order(), Text.GermanKeys.Order());

    [Fact]
    public void Language_choice()
    {
        Assert.Equal("de", Text.Detect("de"));
        Assert.Equal("en", Text.Detect("en"));
    }
}
