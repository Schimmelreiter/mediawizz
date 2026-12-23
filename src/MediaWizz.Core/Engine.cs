using System.Reflection;

namespace MediaWizz;

/// <summary>
/// The service's work loop: keeps the list of files current from the volumes'
/// change journals, walks a volume completely when its journal cannot be
/// trusted, honours the load protection and answers tray and command line.
/// New and changed files are measured one after the other per volume; the
/// results go to the database and to one hidden file per folder.
/// </summary>
public sealed partial class Engine
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan JournalInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RootsInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BackupInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan WalkRetry = TimeSpan.FromMinutes(15);
    private const long FolderCost = 64 * 1024;
    private const long EntryCost = 4 * 1024;

    private readonly IPlatform _platform;
    private readonly string _dataDirectory;
    private readonly Log _log;
    private readonly ReadMeter _meter = new();
    private readonly Lock _gate = new();

    private Settings _settings = new();
    private LibraryPaths _paths = new([]);
    private List<VolumeInfo> _volumes = [];
    private IReadOnlyList<VolumeDecision> _decisions = [];
    private readonly LoadGovernor _governor;
    private readonly HashSet<string> _needsWalk = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _walking = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _volumeIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _lastWalk = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PauseReason> _lastReason = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastJournal = DateTime.MinValue;
    private DateTime _lastRoots = DateTime.MinValue;
    private bool _rootsChanged = true;
    private Database? _db;
    private readonly HomeAssistantLink _home;
    private readonly List<Thread> _walks = [];
    private DateTime _nextBackup = DateTime.MinValue;
    private (DateTime Time, long Files, long Waiting, long ToCheck, long Bytes, long Problems) _counts;
    private IReadOnlyDictionary<long, long>? _filesByVolume;

    public Engine(IPlatform platform, string dataDirectory, Log log)
    {
        _platform = platform;
        _dataDirectory = dataDirectory;
        _log = log;
        _governor = new LoadGovernor(_settings.Load, []);
        WrittenSince = JournalKnowsWrite;
        _home = new HomeAssistantLink(Status, Execute, text => _platform.Unprotect(text), log);
    }

    public static string Version =>
        typeof(Engine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0";

    public string SettingsFile => DataLocation.SettingsFile(_dataDirectory);

    public async Task RunAsync(CancellationToken stop)
    {
        Directory.CreateDirectory(_dataDirectory);
        ApplySettings(LoadSettings());
        using var db = new Database(DataLocation.DatabaseFile(_dataDirectory));
        _db = db;
        _log.Info($"MediaWizz {Version} started, data folder {_dataDirectory}");
        db.AddEvent("service", null, $"started {Version}");

        var pipe = Pipe.ServeAsync(_platform.CreatePipe, HandleAsync, e => _log.Error("pipe", e), stop);
        var home = Task.Run(() => _home.RunAsync(stop), CancellationToken.None);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    Step(DateTime.Now);
                }
                catch (Exception e)
                {
                    _log.Error("work loop", e);
                }
                await Task.Delay(Tick, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            await pipe;
            await home;
            StopMeasuring();
            FinishFolders();
            _tagWork.Wait(TimeSpan.FromSeconds(20));
            lock (_gate)
                db.AddEvent("service", null, "stopped");
            _db = null;
            _log.Info("MediaWizz stopped");
        }
    }

    private Settings LoadSettings()
    {
        try
        {
            var settings = Settings.LoadFrom(SettingsFile);
            var problems = settings.Normalise();
            if (problems.Count > 0)
                _log.Warn(Text.Get("error.settings", SettingsFile, string.Join("; ", problems)));
            var home = settings.HomeAssistant;
            var plain = home.Password.Length > 0 && !home.Password.StartsWith(HomeAssistantSettings.Encrypted, StringComparison.Ordinal);
            if (plain)
                home.Password = _platform.Protect(home.Password);
            if (plain || !File.Exists(SettingsFile))
                settings.SaveTo(SettingsFile);
            return settings;
        }
        catch (Exception e)
        {
            _log.Error(Text.Get("error.settings", SettingsFile, e.Message));
            return new Settings();
        }
    }

    private void ApplySettings(Settings settings)
    {
        lock (_gate)
        {
            _settings = settings;
            Text.Use(settings.Language);
            _governor.Settings = settings.Load;
            _governor.QuietHours = settings.QuietRanges();
            _rootsChanged = true;
        }
        _home.Configure(settings.HomeAssistant);
    }

    /// <summary>One round of the work loop. Public for the tests.</summary>
    public void Step(DateTime now)
    {
        var db = _db ?? throw new InvalidOperationException("not running");

        if (_rootsChanged || now - _lastRoots >= RootsInterval)
            RefreshRoots(db, now);

        CountMeasurerReads();
        var sample = new LoadSample(now, _platform.CpuPercent(),
            _volumes.ToDictionary(v => v.Guid,
                v => new VolumeLoad(v.Online, v.Online ? _platform.ReadBytesPerSecond(v) : 0, _meter.TakeRate(v.Guid, now)),
                StringComparer.OrdinalIgnoreCase));
        lock (_gate)
            _decisions = _governor.Decide(sample);
        foreach (var d in _decisions)
        {
            var logged = _lastReason.GetValueOrDefault(d.Volume, PauseReason.Listening);
            if (d.Reason is PauseReason.Listening or PauseReason.Settling || d.Reason == logged)
                continue;
            _lastReason[d.Volume] = d.Reason;
            _log.Info($"{_volumes.FirstOrDefault(v => v.Guid == d.Volume)?.Label}: {(d.MayWork ? Text.Get("state.ready") : LoadGovernor.Describe(d))}");
        }

        if (now - _lastJournal >= JournalInterval)
        {
            _lastJournal = now;
            // A few kilobytes per volume, so this does not wait for a calm moment;
            // otherwise a busy data drive would never report its new files.
            foreach (var volume in _volumes.Where(v => v.Online && !_governor.UserPaused))
            {
                try
                {
                    ReadJournal(db, volume);
                }
                catch (Exception e)
                {
                    _log.Error($"journal of {volume.Mount}", e); // the other volumes go on
                }
            }
        }

        List<string> pending;
        lock (_gate)
            pending = _needsWalk.Where(g => !_walking.Contains(g)
                && now - _lastWalk.GetValueOrDefault(g) >= WalkRetry).ToList();
        foreach (var guid in pending)
        {
            if (MayWork(guid))
                StartWalk(db, guid);
        }
        StartMeasuring(db);
        WriteFoldersMeanwhile(db);

        if (DateTime.Now >= _nextBackup)
            DailyCare(db);
    }

    /// <summary>Once a day: a copy of the database, and old events and logs go.</summary>
    private void DailyCare(Database db)
    {
        var backups = DataLocation.BackupDirectory(_dataDirectory);
        var last = db.LastBackup(backups);
        if (last is { } time && DateTime.Now - time < BackupInterval)
        {
            _nextBackup = time + BackupInterval;
            return;
        }
        // Whatever happens, not again at the next round: a full drive must not be filled with attempts.
        _nextBackup = DateTime.Now.AddHours(1);
        var file = db.Backup(backups);
        _nextBackup = DateTime.Now + BackupInterval;
        _log.Info($"database backup {file}");
        var gone = db.ForgetEvents(TimeSpan.FromDays(180));
        if (gone > 0)
            _log.Info($"{gone:N0} old events removed");
        _log.RemoveOld();
    }

    private void NeedsWalk(string volumeGuid)
    {
        lock (_gate)
            _needsWalk.Add(volumeGuid);
    }

    private bool MayWork(string volumeGuid)
    {
        lock (_gate)
            return _decisions.FirstOrDefault(d => string.Equals(d.Volume, volumeGuid, StringComparison.OrdinalIgnoreCase))?.MayWork ?? false;
    }

    /// <summary>
    /// Finds the junctions below the roots. A junction that points somewhere
    /// else than before means the folder moved to another volume; the files are
    /// then seen on the new volume and verified again.
    /// </summary>
    private void RefreshRoots(Database db, DateTime now)
    {
        _lastRoots = now;
        Settings settings;
        lock (_gate)
        {
            settings = _settings;
            _rootsChanged = false;
        }
        var links = LibraryPaths.Distinct(_platform.ResolveRoots(settings.Roots, settings.Exclude), settings.Exclude);
        var paths = new LibraryPaths(settings.Exclude);
        foreach (var link in links)
            paths.Add(link.Logical, link.Physical);

        var before = _paths.Links.ToDictionary(l => l.Logical, l => l.Physical, StringComparer.OrdinalIgnoreCase);
        foreach (var link in links)
        {
            if (before.TryGetValue(link.Logical, out var old) && !LibraryPaths.Same(old, link.Physical))
            {
                _log.Info($"junction {link.Logical} now points to {link.Physical} (was {old})");
                db.AddEvent("junction", link.Logical, $"{old} -> {link.Physical}");
                if (_platform.VolumeGuidOf(link.Physical) is { } guid)
                    NeedsWalk(guid);
            }
        }

        var volumes = _platform.VolumesOf(links.Select(l => l.Physical)).ToList();
        foreach (var volume in volumes)
        {
            var id = db.UpsertVolume(volume.Guid, volume.Label, volume.Mount, volume.Online);
            _volumeIds[volume.Guid] = id;
            if (volume.Online && db.GetJournalPosition(id).NextUsn is null)
                NeedsWalk(volume.Guid);
        }
        lock (_gate)
        {
            _paths = paths;
            _volumes = volumes;
        }
    }

    private void ReadJournal(Database db, VolumeInfo volume)
    {
        lock (_gate)
        {
            if (_walking.Contains(volume.Guid))
                return;
        }
        if (!_volumeIds.TryGetValue(volume.Guid, out var id))
            return;
        var (journalId, nextUsn) = db.GetJournalPosition(id);
        if (nextUsn is null)
            return;
        JournalBatch batch;
        using (_platform.BackgroundMode())
            batch = _platform.ReadJournal(volume, journalId, nextUsn);
        if (batch.Lost)
        {
            _log.Warn($"change journal of {volume.Mount} cannot be followed, walking the volume");
            db.AddEvent("journal", volume.Mount, "lost, full walk");
            NeedsWalk(volume.Guid);
            return;
        }
        foreach (var change in batch.Changes)
        {
            try
            {
                Apply(db, id, change, volume.Guid);
            }
            catch (Exception e)
            {
                // One entry must not hold up all that follow; the walk finds what it was about.
                _log.Error($"journal entry {change}", e);
                NeedsWalk(volume.Guid);
            }
        }
        db.SetJournalPosition(id, batch.JournalId, batch.NextUsn);
    }

    /// <summary>Applies one journal entry to the database. Public for the tests.</summary>
    public void Apply(Database db, long volumeId, Change change, string volumeGuid)
    {
        LibraryPaths paths;
        Settings settings;
        lock (_gate)
        {
            paths = _paths;
            settings = _settings;
        }
        // The file ID finds the record even when folders above it were renamed or deleted meanwhile.
        // A file with hard links has several records: only those whose path is gone are affected.
        var known = change.IsDirectory ? [] : db.FindByReference(volumeId, change.FileReference);
        var gone = known.Where(k => paths.ToPhysical(k.Path) is not { } p || !Exists(p)).ToList();
        if (change.Kind == ChangeKind.Deleted)
        {
            foreach (var record in gone)
                db.MarkDeleted(record.Path, volumeId, change.FileReference);
            return;
        }
        if (change.PhysicalPath is null)
            return;
        var logical = paths.ToLogical(change.PhysicalPath);
        var oldLogical = change.OldPhysicalPath is null ? null : paths.ToLogical(change.OldPhysicalPath);
        bool Wanted(string? p) => p is not null && !paths.IsExcluded(p) && (change.IsDirectory || settings.IsMediaFile(p));

        switch (change.Kind)
        {
            case ChangeKind.Renamed when change.IsDirectory:
                if (logical is null && oldLogical is null)
                    break;
                if (oldLogical is null || logical is null || db.Rename(oldLogical, logical, folder: true) == 0)
                    NeedsWalk(volumeGuid); // came in, went out, or several folders were renamed at once
                // Tags that stayed with a name now belong to another file, which does not carry them yet.
                if (logical is not null && !paths.IsExcluded(logical))
                {
                    foreach (var (file, _) in db.TaggedUnder(logical))
                    {
                        if (paths.ToPhysical(file.Path) is { } physical && Exists(physical))
                            SyncTags(db, file, physical, emptyCounts: false);
                    }
                }
                // The results file travels with its folder, so nothing is written and nothing else tells.
                foreach (var place in new[] { oldLogical, logical }.OfType<string>().Where(p => !paths.IsExcluded(p)))
                    TellFolder(place);
                break;

            case ChangeKind.Renamed or ChangeKind.Created or ChangeKind.Modified when !change.IsDirectory:
                if (Wanted(logical))
                {
                    if (!known.Any(k => LibraryPaths.Same(k.Path, logical!)))
                    {
                        var source = gone.FirstOrDefault(k => oldLogical is not null && LibraryPaths.Same(k.Path, oldLogical))
                                     ?? gone.FirstOrDefault();
                        if (source is not null)
                        {
                            db.Rename(source.Path, logical!, folder: false);
                            gone.Remove(source);
                        }
                    }
                    See(db, volumeId, logical!, change.PhysicalPath);
                    if (db.Find(logical!) is { } tagged)
                    {
                        var hasTags = db.TagsOf(tagged.Id).Count > 0;
                        // Written anew: the stream went with the old content, whatever was known about it.
                        if (change.Data && hasTags)
                            db.SetTagStream(tagged.Id, null);
                        if (change.Streams || ((change.Data || change.Kind == ChangeKind.Renamed) && hasTags))
                        {
                            SyncTags(db, tagged, change.PhysicalPath, emptyCounts: change.Streams && !change.Data,
                                writeAgain: change.Kind == ChangeKind.Renamed,
                                writtenSince: () => WrittenSince(volumeId, volumeGuid, change));
                        }
                    }
                }
                foreach (var record in gone)
                    db.MarkDeleted(record.Path, volumeId, change.FileReference); // moved out of the collection, or a link removed
                foreach (var record in known.Except(gone).Where(k => logical is null || !LibraryPaths.Same(k.Path, logical)))
                {
                    if (paths.ToPhysical(record.Path) is { } other && Exists(other))
                        See(db, volumeId, record.Path, other); // an edit shows under every name of the file
                }
                break;
        }
    }

    /// <summary>Replaced in the tests, which have no Windows paths.</summary>
    internal Func<string, bool> Exists { get; set; } = File.Exists;

    /// <summary>
    /// Whether the content of the file was written after a journal entry. The
    /// journal is read with a delay: an entry about the streams of a file may be
    /// looked at when the file has long been written anew, which takes all its
    /// streams away. Replaced in the tests, which have no journal.
    /// </summary>
    internal Func<long, string, Change, bool> WrittenSince { get; set; }

    private bool JournalKnowsWrite(long volumeId, string volumeGuid, Change change)
    {
        try
        {
            return _volumes.FirstOrDefault(v => v.Guid == volumeGuid) is not { } volume
                || _db?.GetJournalPosition(volumeId) is not ({ } journal, _)
                || _platform.ContentWrittenSince(volume, journal, change.Usn, change.FileReference);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return true; // not known, so nothing is concluded from a missing stream
        }
    }

    private void See(Database db, long volumeId, string logical, string physical)
    {
        var info = new FileInfo(physical);
        // While MediaWizz writes tags to the file, its dates are not to be trusted; the journal reports that write too.
        if (!info.Exists || IsBeingTagged(logical))
            return;
        var seen = db.RecordSeen(logical, volumeId, _platform.FileReference(physical), info.Length, info.LastWriteTimeUtc.Ticks);
        if (seen != SeenResult.Unchanged)
            db.SetArrival(logical);
        // Not every program takes the streams along when it moves a file to another volume.
        if (seen == SeenResult.Moved && db.Find(logical) is { } moved)
            SyncTags(db, moved, physical, emptyCounts: false);
    }

    /// <summary>
    /// Walks every root folder that lies on this volume, records each media file
    /// and marks the ones that are gone. The walk waits whenever the load
    /// protection says no, and gives up without marking anything if the volume
    /// goes away meanwhile.
    /// </summary>
    private void StartWalk(Database db, string guid)
    {
        if (!_volumeIds.TryGetValue(guid, out var volumeId))
            return;
        VolumeInfo? volume = _volumes.FirstOrDefault(v => v.Guid == guid);
        if (volume is null)
            return;
        lock (_gate)
        {
            _walking.Add(guid);
            _needsWalk.Remove(guid);
            _lastWalk[guid] = DateTime.Now;
        }

        LibraryPaths paths;
        Settings settings;
        lock (_gate)
        {
            paths = _paths;
            settings = _settings;
        }
        var links = paths.Links.Where(l => string.Equals(_platform.VolumeGuidOf(l.Physical), guid, StringComparison.OrdinalIgnoreCase)).ToList();

        // A thread of its own: the background mode (lowest I/O priority) belongs to a thread.
        var thread = new Thread(() =>
        {
            JournalBatch? position = null;
            var first = db.GetJournalPosition(volumeId).NextUsn is null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var complete = true;
            _log.Info($"walking {volume.Mount} ({string.Join(", ", links.Select(l => l.Logical))})");
            try
            {
                position = _platform.ReadJournal(volume, null, null);
                foreach (var (logical, physical) in links)
                {
                    var folders = new Stack<string>([physical]);
                    while (folders.Count > 0)
                    {
                        while (!MayWork(guid))
                        {
                            if (_stopping || !_volumes.Any(v => v.Guid == guid && v.Online))
                                throw new IOException(_stopping ? "service stops" : "volume went offline");
                            Thread.Sleep(500);
                        }
                        if (_stopping)
                            throw new IOException("service stops");
                        var folder = folders.Pop();
                        List<FileSystemInfo> entries;
                        try
                        {
                            using var background = _platform.BackgroundMode();
                            entries = new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions
                            {
                                AttributesToSkip = FileAttributes.ReparsePoint,
                                IgnoreInaccessible = true,
                                ReturnSpecialDirectories = false,
                            }).ToList();
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            _log.Warn($"cannot read {folder}: {e.Message}");
                            complete = false;
                            continue;
                        }
                        foreach (var entry in entries)
                        {
                            var entryLogical = paths.ToLogical(entry.FullName);
                            if (entryLogical is null || (entry is DirectoryInfo && paths.IsExcludedFolder(entryLogical)))
                                continue;
                            if (entry is DirectoryInfo)
                            {
                                folders.Push(entry.FullName);
                            }
                            else if (entry is FileInfo file && settings.IsMediaFile(file.Name) && !paths.IsExcluded(entryLogical))
                            {
                                seen.Add(entryLogical);
                                db.RecordSeen(entryLogical, volumeId, _platform.FileReference(file.FullName), file.Length, file.LastWriteTimeUtc.Ticks, logNew: !first);
                            }
                        }
                        // An estimate for the folder and file records just read, so that the
                        // load check does not take the walk for another program.
                        _meter.Add(guid, FolderCost + entries.Count * EntryCost);
                    }
                }
            }
            catch (Exception e)
            {
                complete = false;
                if (!_stopping)
                    _log.Error($"walk of {volume.Mount}", e);
            }
            try
            {
                if (complete && position is not null)
                {
                    var gone = 0;
                    foreach (var (logical, _) in links)
                    {
                        foreach (var path in db.PathsUnder(logical, volumeId))
                        {
                            if (!seen.Contains(path) && db.MarkDeleted(path, volumeId, null))
                                gone++;
                        }
                    }
                    db.SetJournalPosition(volumeId, position.JournalId, position.NextUsn);
                    // Whatever happened to tags meanwhile is not in the journal any more.
                    foreach (var (file, _) in links.SelectMany(l => db.TaggedUnder(l.Logical)))
                    {
                        if (paths.ToPhysical(file.Path) is { } physical && File.Exists(physical))
                            SyncTags(db, file, physical, emptyCounts: false);
                    }
                    _log.Info($"walk of {volume.Mount} done: {seen.Count:N0} files, {gone:N0} gone");
                }
            }
            catch (Exception e)
            {
                complete = false;
                _log.Error($"end of the walk of {volume.Mount}", e);
            }
            finally
            {
                lock (_gate)
                {
                    if (!complete)
                        _needsWalk.Add(guid);
                    _walking.Remove(guid);
                    _walks.Remove(Thread.CurrentThread);
                }
            }
        })
        {
            IsBackground = true,
            Name = "walk " + volume.Mount,
            Priority = ThreadPriority.Lowest,
        };
        lock (_gate)
            _walks.Add(thread);
        thread.Start();
    }

    private Task<PipeResponse> HandleAsync(PipeRequest request)
    {
        switch (request.Command)
        {
            case "status":
                return Task.FromResult(new PipeResponse(true, Status: Status()));
            case "pause":
            case "resume":
                SetPaused(request.Command == "pause");
                return Task.FromResult(new PipeResponse(true, Status: Status()));
            case "check":
                return Task.FromResult(RequestCheck(request.Path));
            case "accept":
                return Task.FromResult(Accept(request.Path));
            case "problems":
                return Task.FromResult(new PipeResponse(true, Problems: _db?.Problems(5000) ?? []));
            case "tags.show":
                return Task.FromResult(ShowTags(request.Path));
            case "tags.edit":
                return Task.FromResult(EditTags(request.Paths ?? []));
            case "tags.suggest":
                return Task.FromResult(SuggestGenres());
            case "tags.write":
                return Task.FromResult(WriteAgain(request.Path));
            case "tags.find":
                return Task.FromResult(FindTag(request.Path));
            case "tags.list":
                return Task.FromResult(ListTags());
            case "tags.change":
                return Task.FromResult(ChangeTags(request));
            case "tags.rename":
                return Task.FromResult(RenameTag(request.Remove?.FirstOrDefault(), request.Add?.FirstOrDefault()));
            case "tags.import":
                return Task.FromResult(ImportTags(request.Path));
            case "settings.get":
                lock (_gate)
                    return Task.FromResult(new PipeResponse(true, Settings: _settings.WithoutSecrets()));
            case "settings.save":
                if (request.Settings is not { } settings)
                    return Task.FromResult(new PipeResponse(false, "no settings"));
                var problems = settings.Normalise();
                if (problems.Count > 0)
                    return Task.FromResult(new PipeResponse(false, string.Join("; ", problems)));
                KeepPassword(settings.HomeAssistant);
                settings.SaveTo(SettingsFile);
                ApplySettings(settings);
                _log.Info("settings saved");
                return Task.FromResult(new PipeResponse(true, Settings: settings.WithoutSecrets()));
            case "homeassistant.test":
                return TestHomeAsync(request.Settings);
            default:
                return Task.FromResult(new PipeResponse(false, $"unknown command '{request.Command}'"));
        }
    }

    private void SetPaused(bool paused)
    {
        lock (_gate)
            _governor.UserPaused = paused;
        _db?.AddEvent(paused ? "pause" : "resume", null, null);
        _log.Info(paused ? "paused by hand" : "resumed by hand");
        _home.Refresh();
    }

    /// <summary>
    /// Puts the stored password in place of its placeholder and encrypts a new
    /// one. When broker or user have changed, the password has to be entered
    /// again; otherwise anyone could have it sent to a machine of theirs.
    /// </summary>
    internal void KeepPassword(HomeAssistantSettings settings)
    {
        HomeAssistantSettings old;
        lock (_gate)
            old = _settings.HomeAssistant;
        if (settings.Password == HomeAssistantSettings.Hidden)
            settings.Password = settings.SamePlace(old) ? old.Password : "";
        else if (settings.Password.Length > 0)
            settings.Password = _platform.Protect(settings.Password);
    }

    private async Task<PipeResponse> TestHomeAsync(Settings? settings)
    {
        if (settings is null)
            return new PipeResponse(false, "no settings");
        var problems = settings.HomeAssistant.Normalise().ToList();
        if (problems.Count > 0)
            return new PipeResponse(false, string.Join("; ", problems));
        KeepPassword(settings.HomeAssistant);
        var error = await _home.TestAsync(settings.HomeAssistant, CancellationToken.None);
        return new PipeResponse(error is null, error);
    }

    /// <summary>
    /// Carries out a command from Home Assistant. Only these three, and paths
    /// only inside the collection: relative to a watched folder or complete.
    /// Nothing is opened, so a path cannot lead the service to another machine.
    /// </summary>
    internal PipeResponse Execute(RemoteCommand command)
    {
        switch (command.Command)
        {
            case "pause":
            case "resume":
                SetPaused(command.Command == "pause");
                return new PipeResponse(true);
            case "check":
                var given = command.Path?.Trim() ?? "";
                var path = given.Replace('/', '\\').TrimEnd('\\');
                if (path.Length == 0 || path.Split('\\').Contains("..") || _db is not { } db)
                    return new PipeResponse(false, Text.Get("check.outside", given));
                List<string> places;
                lock (_gate)
                {
                    var roots = _settings.Roots;
                    var full = path.Contains(':') || path.StartsWith('\\');
                    places = (full ? roots.Where(r => LibraryPaths.IsUnder(path, r)).Select(_ => path) : roots.Select(r => $@"{r}\{path}"))
                        .Where(p => !_paths.IsExcludedFolder(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                }
                if (places.Count == 0)
                    return new PipeResponse(false, Text.Get("check.outside", given));
                var count = places.Sum(db.RequestCheck);
                if (count == 0)
                    return new PipeResponse(false, Text.Get("check.nothing", given));
                _log.Info($"check requested over MQTT: {given} ({count})");
                return new PipeResponse(true, Count: count);
            default:
                return new PipeResponse(false, $"unknown command '{command.Command}'");
        }
    }

    public ServiceStatus Status()
    {
        // The database first and without holding the lock: the work must not wait for a status request.
        var db = _db;
        var ffmpeg = Ffmpeg();
        CheckSettings check;
        lock (_gate)
            check = _settings.Check;
        HomeAssistantSettings home;
        lock (_gate)
            home = _settings.HomeAssistant;
        var link = home.Connection == HomeConnection.None ? null
            : _home.Connected ? Text.Get("ha.connected")
            : _home.Error ?? Text.Get("ha.connecting");
        // Counting reads the whole list of files. Tray, command line and Home Assistant ask every few seconds.
        var counts = _counts;
        if (db is not null && DateTime.UtcNow - counts.Time > TimeSpan.FromSeconds(10))
        {
            var (count, size) = db.CountToCheck(check, ffmpeg is not null);
            _counts = counts = (DateTime.UtcNow, db.CountFiles(), db.CountWaiting(), count, size, db.CountProblems());
            _filesByVolume = db.CountFilesByVolume();
        }
        var filesByVolume = _filesByVolume;
        var (_, files, waiting, toCheck, bytes, problems) = counts;
        var events = db?.RecentEvents(10).Select(e => $"{e.Time} {e.Kind} {e.Path} {e.Detail}".TrimEnd()).ToList() ?? [];
        lock (_gate)
        {
            // The watched folder itself may lie on a volume that holds nothing but junctions to the
            // others. It is watched for new ones, but there is nothing to say about it.
            bool Used(VolumeInfo v) => filesByVolume is null || _walking.Contains(v.Guid) || _measuring.ContainsKey(v.Guid)
                || !_volumeIds.TryGetValue(v.Guid, out var id) || filesByVolume.GetValueOrDefault(id) > 0;
            var all = _volumes.Select(v =>
            {
                var d = _decisions.FirstOrDefault(x => x.Volume == v.Guid) ?? new VolumeDecision(v.Guid, PauseReason.Offline, 0);
                var held = !d.MayWork && d.Reason != PauseReason.Listening;
                var text = held ? LoadGovernor.Describe(d)
                    : Text.Get(_walking.Contains(v.Guid) ? "state.walking"
                        : _measuring.TryGetValue(v.Guid, out var work) ? work.Checking ? "state.checking" : "state.measuring" : "state.ready");
                var brief = held ? Text.Get("held." + d.Reason) : text;
                if (d.Reason is PauseReason.None or PauseReason.Listening && _measuring.GetValueOrDefault(v.Guid)?.Current is { } current)
                    text += $" ({current})";
                return (Volume: v, Status: new VolumeStatus(v.Label ?? v.Guid, v.Mount, d.MayWork, d.Reason.ToString(), text, brief, v.Guid));
            }).ToList();
            var volumes = all.Where(x => Used(x.Volume)).Select(x => x.Status).ToList();
            var unused = all.Where(x => !Used(x.Volume)).Select(x => x.Status).ToList();
            var state = _governor.UserPaused ? "paused"
                : _walking.Count > 0 || _measuring.Count > 0 ? "running"
                : "idle";
            return new ServiceStatus(
                Version,
                state,
                Text.Get("state." + state),
                _governor.UserPaused,
                files,
                waiting,
                _dataDirectory,
                SettingsFile,
                volumes,
                events,
                toCheck,
                bytes,
                problems,
                check.Playback && ffmpeg is null ? Text.Get("hint.ffmpeg") : null,
                _notices.ToList(),
                link,
                unused);
        }
    }

    /// <summary>For tests: runs with an open database without the loop.</summary>
    internal void Attach(Database db, Settings settings)
    {
        _db = db;
        ApplySettings(settings);
    }

    internal void AttachPaths(LibraryPaths paths)
    {
        lock (_gate)
            _paths = paths;
    }
}
