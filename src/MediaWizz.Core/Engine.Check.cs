using System.Buffers;
using System.Globalization;
using System.IO.Hashing;

namespace MediaWizz;

/// <summary>
/// Checking: plays each file from start to end and computes its checksum in the
/// same pass. The checksum reader follows ffmpeg closely, so that it finds the
/// data in the system's cache and the enclosure delivers it only once.
/// </summary>
public sealed partial class Engine
{
    private const int Block = 1024 * 1024;
    private const long Lead = 32L * Block;
    private const string CrcStream = "CRC32";
    private static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(10);

    private readonly List<Notice> _notices = [];
    private long _lastNotice;
    private int _handFiles, _handProblems;
    private (string Given, string? Found, DateTime Time) _ffmpeg = ("?", null, DateTime.MinValue);

    private string? Ffmpeg()
    {
        string given;
        lock (_gate)
        {
            given = _settings.Check.Ffmpeg;
            if (_ffmpeg.Given == given && DateTime.Now - _ffmpeg.Time <= TimeSpan.FromMinutes(1))
                return _ffmpeg.Found;
        }
        // Outside the lock: the search looks into every folder of PATH, and one of them may be slow.
        var found = _platform.FindProgram(given, "ffmpeg.exe");
        lock (_gate)
            _ffmpeg = (given, found, DateTime.Now);
        return found;
    }

    /// <summary>All work of a volume: new files are measured first, then one file after the other is checked.</summary>
    private void WorkOn(Database db, long volumeId, string guid, Measuring work)
    {
        while (!_stopping)
        {
            work.Checking = false;
            if (!db.IsWantedByHand(volumeId))
            {
                LookAtStreams(db, volumeId, guid);
                MeasureVolume(db, volumeId, guid, work.Measurer);
            }
            RankFiles(db);
            CheckSettings settings;
            lock (_gate)
                settings = _settings.Check;
            var ffmpeg = Ffmpeg();
            if (!WaitForTurn(guid) || db.NextToCheck(volumeId, settings, ffmpeg is not null) is not { } task)
                return;
            work.Checking = true;
            work.Current = Path.GetFileName(task.File.Path.Replace('\\', '/'));
            try
            {
                CheckFile(db, task, settings, ffmpeg, guid, work);
            }
            finally
            {
                work.Current = null;
            }
            // The folder is written once its last file is done, or after a while.
            var next = db.NextToCheck(volumeId, settings, ffmpeg is not null);
            if (next is null || !LibraryPaths.Same(FolderOf(next.File.Path), FolderOf(task.File.Path)))
                db.FolderReady(FolderOf(task.File.Path));
        }
    }

    private static string FolderOf(string path) => path[..Math.Max(0, path.LastIndexOf('\\'))];

    private void RankFiles(Database db)
    {
        FolderLayout layout;
        List<string> roots;
        lock (_gate)
        {
            layout = _settings.CreateFolderLayout();
            roots = _settings.Roots;
        }
        bool IsMovie(string path)
        {
            var folder = FolderOf(path);
            var root = roots.FirstOrDefault(r => LibraryPaths.IsUnder(folder, r));
            return root is not null && layout.Match(folder[root.Length..])?.Layout.Kind == ContentKind.Movie;
        }
        while (!_stopping && db.RankFiles(IsMovie) > 0)
        {
        }
    }

    /// <summary>Checks one file. Internal for the tests.</summary>
    private void CheckFile(Database db, CheckTask task, CheckSettings settings, string? ffmpeg, string guid, Measuring work)
    {
        var file = task.File;
        LibraryPaths paths;
        lock (_gate)
            paths = _paths;
        var physical = paths.IsExcluded(file.Path) ? null : paths.ToPhysical(file.Path);
        if (physical is null)
        {
            db.Postpone(file, TimeSpan.FromDays(1));
            return;
        }
        var info = new FileInfo(physical);
        if (!info.Exists)
        {
            db.Postpone(file, TimeSpan.FromHours(1));
            return;
        }
        if (info.Length != file.Size || info.LastWriteTimeUtc.Ticks != file.ModifiedTicks)
        {
            db.RecordSeen(file.Path, file.VolumeId!.Value, file.FileReference, info.Length, info.LastWriteTimeUtc.Ticks);
            return;
        }
        var report = db.ReportOf(file);
        if (report is null)
        {
            db.Postpone(file, TimeSpan.FromHours(1));
            return;
        }

        CheckReport? played = null;
        string? crc = null;
        try
        {
            if (!ReadThrough(physical, task, settings, ffmpeg, report, guid, work, out played, out crc))
            {
                if (!_stopping)
                    db.Postpone(file, TimeSpan.FromMinutes(15)); // interrupted for too long; from the start later
                return;
            }
            // ffmpeg gives up altogether when only the sound is beyond repair. Then the picture gets a chance of its own.
            if (played?.Result == PlayState.Unplayable && report.Video is not null && report.Audio.Count > 0 && file.Size > 0
                && ReadThrough(physical, task with { Checksum = false }, settings, ffmpeg, report, guid, work, out var silent, out _, audio: false)
                && silent is not null && silent.Result != PlayState.Unplayable)
            {
                silent.Result = PlayState.Damaged;
                silent.Messages = [.. played.Messages, .. silent.Messages];
                silent.Errors += played.Errors;
                silent.Spots = Math.Max(1, silent.Spots);
                played = silent;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // In use, no rights, or the enclosure went away: no verdict on the file.
            _log.Warn($"{file.Path}: {e.Message}");
            db.Postpone(file, TimeSpan.FromHours(1));
            return;
        }
        // An enclosure that drops out looks like a broken file to ffmpeg. Judge only what is still there and unchanged.
        info.Refresh();
        if (!info.Exists || info.Length != file.Size || info.LastWriteTimeUtc.Ticks != file.ModifiedTicks)
        {
            db.Postpone(file, TimeSpan.FromMinutes(15));
            return;
        }

        var problem = false;
        if (played is not null)
        {
            db.SetPlayed(file, played);
            problem |= PlayState.IsProblem(played.Result);
            if (problem)
                _log.Warn($"{file.Path}: {Text.Describe(new FileReport { Check = played, Duration = report.Duration })}");
        }
        if (crc is not null)
            problem |= JudgeChecksum(db, file, physical, crc, settings);
        db.Checked(file);
        if (problem)
        {
            var state = db.GetChecksum(file).State;
            var kind = state is "corrupt" or "mismatch" ? state : played?.Result ?? PlayState.Damaged;
            _home.Problem(file.Path, kind, played is null ? "" : Text.Describe(new FileReport { Check = played, Duration = report.Duration }));
        }
        Tell(db, file, task.ByHand, problem);
    }

    /// <summary>Plays and reads the file at the same time. False: given up because of a long pause or a stop.</summary>
    private bool ReadThrough(string physical, CheckTask task, CheckSettings settings, string? ffmpeg, FileReport report,
        string guid, Measuring work, out CheckReport? played, out string? crc, bool audio = true)
    {
        played = null;
        crc = null;
        var log = new DecodeLog();
        var play = task.Play && ffmpeg is not null && task.File.Size > 0;
        if (task.Play && task.File.Size == 0)
            played = new CheckReport { Time = Database.Now(), Result = PlayState.Unplayable, Messages = ["0 bytes"] };

        using var stream = task.Checksum ? _platform.OpenShared(physical) : null;
        using var player = play ? _platform.StartPlayer(ffmpeg!, physical, settings.Threads, audio, log) : null;
        work.Player = player;
        // Only here: the database must not wait with the lowest priority while it is locked for others.
        using var background = _platform.BackgroundMode();
        var hash = new Crc32();
        var buffer = ArrayPool<byte>.Shared.Rent(Block);
        try
        {
            long position = 0;
            var end = stream is null;
            while (true)
            {
                if (_stopping)
                    return false;
                if (!MayWork(guid))
                {
                    player?.Suspend();
                    var since = DateTime.UtcNow;
                    while (!MayWork(guid))
                    {
                        // Holding a file open for hours would keep its folder from being renamed.
                        if (_stopping || DateTime.UtcNow - since > LongestPause || !_volumes.Any(v => v.Guid == guid && v.Online))
                            return false;
                        Thread.Sleep(250);
                    }
                    player?.Resume();
                }
                var running = player is { Finished: false };
                if (!end && (!running || position < player!.BytesRead + Lead))
                {
                    var n = stream!.Read(buffer, 0, Block);
                    if (n == 0)
                    {
                        end = true;
                        continue;
                    }
                    hash.Append(buffer.AsSpan(0, n));
                    position += n;
                    Interlocked.Add(ref work.CheckBytes, n);
                }
                else if (running)
                {
                    Thread.Sleep(20);
                }
                else if (end)
                {
                    break;
                }
            }
            if (player is not null)
            {
                var exit = player.ExitCode;
                played = log.Judge(report, exit, Database.Now());
            }
            if (stream is not null)
                crc = hash.GetCurrentHashAsUInt32().ToString("X8", CultureInfo.InvariantCulture);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            // Both at once: counted twice, the reads of this program would look like those of another for a long time.
            lock (_gate)
            {
                if (player is not null)
                    Interlocked.Add(ref work.CheckBytes, player.BytesRead);
                work.Player = null;
            }
        }
    }

    /// <summary>Compares a fresh checksum with what was known. True when something is wrong.</summary>
    private bool JudgeChecksum(Database db, FileRecord file, string physical, string crc, CheckSettings settings)
    {
        var (known, state) = db.GetChecksum(file);
        string? stream = null;
        try
        {
            stream = _platform.ReadStream(physical, CrcStream)?.Trim().ToUpperInvariant();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{file.Path}: {e.Message}");
        }

        if (known is not null && state != "mismatch")
        {
            if (known != crc)
            {
                _log.Error($"{file.Path}: content changed although size and date did not, CRC32 {known} -> {crc}");
                db.SetChecksum(file, known, "corrupt", crc, $"{known} -> {crc}");
                return true;
            }
        }
        else if (state != "edited")
        {
            // First checksum: older ones from RapidCRC or a list must agree. After an edit they are simply out of date.
            var name = Path.GetFileName(physical);
            var older = SfvFile.IsCrc(stream ?? "") && stream != crc ? $"{CrcStream}: {stream}" : null;
            foreach (var list in SfvFile.ReadFolder(Path.GetDirectoryName(physical)!))
            {
                if (older is null && !list.Own && list.Entries.TryGetValue(name, out var listed) && listed != crc)
                    older = $"{Path.GetFileName(list.Path)}: {listed}";
            }
            if (older is not null)
            {
                _log.Warn($"{file.Path}: CRC32 is {crc}, but {older}");
                db.SetChecksum(file, crc, "mismatch", crc, $"{older} -> {crc}");
                return true;
            }
        }
        db.SetChecksum(file, crc, null, null, null);
        if (settings.ChecksumStream && stream != crc)
            SaveStream(file.Path, physical, crc);
        return false;
    }

    private void SaveStream(string path, string physical, string crc)
    {
        try
        {
            _platform.WriteStream(physical, CrcStream, crc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _log.Warn($"{path}: {e.Message}");
        }
    }

    private void Tell(Database db, FileRecord file, bool byHand, bool problem)
    {
        lock (_gate)
        {
            var name = Path.GetFileName(file.Path.Replace('\\', '/'));
            if (byHand)
            {
                _handFiles++;
                _handProblems += problem ? 1 : 0;
                if (db.CountByHand() == 0)
                {
                    AddNotice(_handFiles == 1
                        ? Text.Get(problem ? "notice.bad" : "notice.good", name)
                        : Text.Get("notice.done", _handFiles, _handProblems), _handProblems > 0);
                    _home.Finished(_handFiles, _handProblems);
                    _handFiles = _handProblems = 0;
                }
            }
            else if (problem && db.GetChecksum(file).State == "corrupt")
            {
                AddNotice(Text.Get("notice.corrupt", name), true);
            }
        }
    }

    private void TellFolder(string folder)
    {
        string? root;
        lock (_gate)
            root = _settings.Roots.FirstOrDefault(r => LibraryPaths.IsUnder(folder, r));
        if (root is not null)
            _home.Folder(root, folder[root.Length..].Trim('\\'));
    }

    private void AddNotice(string text, bool problem)
    {
        _notices.Add(new Notice(++_lastNotice, text, problem));
        if (_notices.Count > 20)
            _notices.RemoveAt(0);
    }

    private string? LogicalOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || _platform.RealPathOf(path) is not { } real)
            return null;
        lock (_gate)
            return _paths.ToLogical(real) is { } logical && !_paths.IsExcludedFolder(logical) ? logical : null;
    }

    private PipeResponse RequestCheck(string? path)
    {
        if (_db is not { } db || LogicalOf(path) is not { } logical)
            return new PipeResponse(false, Text.Get("check.outside", path ?? ""));
        var count = db.RequestCheck(logical);
        if (count == 0)
            return new PipeResponse(false, Text.Get("check.nothing", path ?? ""));
        _log.Info($"check requested: {logical} ({count})");
        return new PipeResponse(true, Count: count);
    }

    private PipeResponse Accept(string? path)
    {
        var logical = _db?.Find(path ?? "")?.Path ?? LogicalOf(path);
        if (_db is not { } db || logical is null || db.AcceptChecksum(logical) is not { } crc)
            return new PipeResponse(false, Text.Get("check.nothing", path ?? ""));
        string? physical;
        bool stream;
        lock (_gate)
        {
            physical = _paths.ToPhysical(logical);
            stream = _settings.Check.ChecksumStream;
        }
        if (stream && physical is not null)
            SaveStream(logical, physical, crc);
        _log.Info($"accepted as it is: {logical} {crc}");
        return new PipeResponse(true, Count: 1);
    }
}
