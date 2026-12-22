using System.Text.Json;

namespace MediaWizz;

/// <summary>Measuring: one thread and one helper program per volume, so each enclosure gets one request at a time.</summary>
public sealed partial class Engine
{
    private const int MeasureBatch = 200;
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(60);

    private sealed class Measuring(IMeasurer measurer)
    {
        public IMeasurer Measurer { get; } = measurer;
        public long Counted { get; set; }

        /// <summary>Bytes read by finished checks and for checksums.</summary>
        public long CheckBytes;
        public IPlayer? Player { get; set; }
        public bool Checking { get; set; }

        /// <summary>Name of the file being checked.</summary>
        public string? Current { get; set; }
        public long BytesRead => Measurer.BytesRead + Interlocked.Read(ref CheckBytes) + (Player?.BytesRead ?? 0);
        public Thread? Thread { get; set; }
    }

    private readonly Dictionary<string, Measuring> _measuring = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _stopping;
    private readonly HashSet<string> _failedOnce = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(60);
    private (string? Ffmpeg, string? Found) _ffprobe = ("?", null);

    /// <summary>ffprobe, which comes with ffmpeg and lies next to it; null if there is none.</summary>
    private string? Ffprobe()
    {
        var ffmpeg = Ffmpeg();
        lock (_gate)
        {
            if (_ffprobe.Ffmpeg == ffmpeg)
                return _ffprobe.Found;
        }
        var beside = ffmpeg is null ? null : Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe.exe");
        var found = beside is not null && File.Exists(beside) ? beside : _platform.FindProgram("", "ffprobe.exe");
        lock (_gate)
            _ffprobe = (ffmpeg, found);
        return found;
    }

    /// <summary>The second opinion on a file; null when there is no ffprobe or it cannot read the file either.</summary>
    private FileReport? Probe(string physical, long size)
    {
        if (Ffprobe() is not { } program || _platform.Probe(program, physical, ProbeLimit) is not { } json)
            return null;
        try
        {
            if (ProbeReport.Parse(json) is not { Error: null } report)
                return null;
            if (!ProbeReport.TrustsDuration(report.Container, report.Duration, size))
            {
                report.Duration = null;
                report.BitrateKbit = null;
                if (report.Video is { BitrateEstimated: true } video)
                {
                    video.BitrateKbit = null;
                    video.BitrateEstimated = false;
                    video.BitsPerPixel = null;
                }
            }
            return report;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void StartMeasuring(Database db)
    {
        foreach (var volume in _volumes.Where(v => v.Online && MayWork(v.Guid)))
        {
            lock (_gate)
            {
                if (_measuring.ContainsKey(volume.Guid) || _walking.Contains(volume.Guid))
                    continue;
            }
            if (!_volumeIds.TryGetValue(volume.Guid, out var id)
                || (db.NextToMeasure(id, 1).Count == 0 && db.DirtyFolders(id, 1).Count == 0
                    && !HasStreamsToLook(db, id, volume.Guid)
                    && db.NextToCheck(id, _settings.Check, Ffmpeg() is not null) is null))
                continue;
            var work = new Measuring(_platform.CreateMeasurer());
            work.Thread = new Thread(() =>
            {
                try
                {
                    WorkOn(db, id, volume.Guid, work);
                }
                catch (Exception e)
                {
                    _log.Error($"measuring on {volume.Mount}", e);
                }
                finally
                {
                    lock (_gate)
                        _measuring.Remove(volume.Guid);
                    work.Measurer.Dispose();
                }
            })
            { IsBackground = true, Name = "measure " + volume.Mount, Priority = ThreadPriority.Lowest };
            lock (_gate)
                _measuring[volume.Guid] = work;
            work.Thread.Start();
        }
    }

    private void StopMeasuring()
    {
        _stopping = true;
        List<Measuring> running;
        lock (_gate)
            running = _measuring.Values.ToList();
        foreach (var work in running)
            work.Measurer.Dispose(); // ends a measurement in progress; a check notices _stopping itself
        foreach (var work in running)
            work.Thread?.Join(TimeSpan.FromSeconds(10));
        List<Thread> walks;
        lock (_gate)
            walks = _walks.ToList();
        foreach (var walk in walks)
            walk.Join(TimeSpan.FromSeconds(10));
    }

    /// <summary>Hands the helpers' reads to the load check while they happen, so that they do not look like another program.</summary>
    private void CountMeasurerReads()
    {
        lock (_gate)
        {
            foreach (var (guid, work) in _measuring)
            {
                var total = work.BytesRead;
                _meter.Add(guid, Math.Max(0, total - work.Counted));
                work.Counted = total;
            }
        }
    }

    /// <summary>Waits until the volume may be used; false when it is gone or the service stops.</summary>
    private bool WaitForTurn(string guid)
    {
        while (!_stopping)
        {
            if (MayWork(guid))
                return true;
            if (!_volumes.Any(v => v.Guid == guid && v.Online))
                return false;
            Thread.Sleep(500);
        }
        return false;
    }

    /// <summary>Measures until nothing is left. Internal for the tests.</summary>
    internal void MeasureVolume(Database db, long volumeId, string guid, IMeasurer measurer)
    {
        while (!_stopping)
        {
            var batch = db.NextToMeasure(volumeId, MeasureBatch);
            string? knownFolder = null;
            Dictionary<string, FileReport> known = [];
            foreach (var file in batch)
            {
                if (!WaitForTurn(guid))
                    return;
                if (db.IsWantedByHand(volumeId))
                    break; // somebody is waiting for a check
                LibraryPaths paths;
                Settings settings;
                lock (_gate)
                {
                    paths = _paths;
                    settings = _settings;
                }
                var physical = paths.IsExcluded(file.Path) ? null : paths.ToPhysical(file.Path);
                if (physical is null)
                {
                    db.Postpone(file, TimeSpan.FromDays(1)); // no longer part of the collection
                    continue;
                }
                var folder = Path.GetDirectoryName(physical)!;
                if (settings.FolderFile.Length > 0 && folder != knownFolder)
                {
                    knownFolder = folder;
                    known = FolderFile.Load(Path.Combine(folder, settings.FolderFile));
                }
                MeasureFile(db, file, physical, known, measurer);
            }
            if (!WriteFolders(db, volumeId, guid))
                return;
            if (batch.Count == 0 || db.IsWantedByHand(volumeId))
                return;
        }
    }

    private void MeasureFile(Database db, FileRecord file, string physical, Dictionary<string, FileReport> known, IMeasurer measurer)
    {
        var info = new FileInfo(physical);
        if (!info.Exists)
        {
            db.Postpone(file, TimeSpan.FromHours(1)); // the journal tells whether it was deleted or moved
            return;
        }
        if (info.Length != file.Size || info.LastWriteTimeUtc.Ticks != file.ModifiedTicks)
        {
            db.RecordSeen(file.Path, file.VolumeId!.Value, file.FileReference, info.Length, info.LastWriteTimeUtc.Ticks);
            return;
        }
        var age = DateTime.UtcNow - info.LastWriteTimeUtc;
        if (age >= TimeSpan.Zero && age < SettleTime)
        {
            db.Postpone(file, SettleTime); // probably still being written
            return;
        }

        // Only for a file the database has no report of yet: one that is to be measured again
        // must not get its old report back from the folder file. And a report without a result
        // or without a duration is not taken over either: the file gets another try.
        if (!file.Measured && known.TryGetValue(info.Name, out var kept) && kept.Measured is not null && kept.IsComplete()
            && kept.Fits(file.Size, file.ModifiedTicks))
        {
            var brought = kept.Tags;
            kept.Tags = [];
            db.SetReport(file, kept); // measured before, e.g. by another installation or before a move
            SyncTags(db, file, physical, emptyCounts: false, brought);
            return;
        }

        var before = db.MeasureErrorOf(file);
        FileReport? report = null;
        if (file.Size == 0)
            report = new FileReport { Error = "empty file" };
        // What the measuring program never finished with goes to the second opinion right away.
        var asked = report is null && before is "no result within the time limit" or "the file crashes the measuring program";
        if (asked)
            report = Probe(physical, file.Size);
        if (report is null)
        {
            string? failure = null;
            try
            {
                report = MediaInfoReport.Parse(measurer.Measure(physical));
            }
            catch (ObjectDisposedException) when (_stopping)
            {
                return;
            }
            catch (Exception e) when (e is MeasureException or JsonException)
            {
                if (_stopping)
                    return;
                info.Refresh();
                if (!info.Exists)
                {
                    db.Postpone(file, TimeSpan.FromHours(1)); // the volume went away: no verdict on the file
                    return;
                }
                failure = e.Message;
            }
            if (failure is not null || !report!.IsComplete())
            {
                // MediaInfo gives up on some files that play well, hangs on a few, finds no duration in
                // others, and names things that are no media at all (an archive, a container without
                // tracks). ffprobe may know better.
                var second = asked ? null : Probe(physical, file.Size);
                if (second is not null && report is { Error: null } && report.HasTracks())
                {
                    // MediaInfo knows more about the tracks; only what it lacks is filled in.
                    if (second.Duration > 0)
                    {
                        report.Duration = second.Duration;
                        // What MediaInfo worked out per second rested on a duration it did not have.
                        report.BitrateKbit = second.BitrateKbit ?? report.BitrateKbit;
                        if (report.Video is { } mine && second.Video is { } theirs && (mine.BitrateEstimated || mine.BitrateKbit is null))
                        {
                            mine.BitrateKbit = theirs.BitrateKbit;
                            mine.BitrateEstimated = theirs.BitrateEstimated;
                            mine.BitsPerPixel = theirs.BitsPerPixel;
                        }
                    }
                }
                else if (second is not null)
                {
                    report = second;
                }
                else if (report is { Error: null } && !report.HasTracks())
                {
                    report.Error = "not a known media format";
                }
                else if (failure is not null)
                {
                    // The helper runs with the lowest priority and may simply not have got its turn. Only the second failure counts.
                    bool first;
                    lock (_failedOnce)
                        first = _failedOnce.Add(file.Path);
                    if (first)
                    {
                        db.Postpone(file, TimeSpan.FromHours(2));
                        return;
                    }
                    report = new FileReport { Error = failure };
                }
            }
        }
        if (report is null)
            return; // cannot happen: every way above ends with a report or leaves
        report.Name = info.Name;
        report.Size = file.Size;
        report.Modified = FileReport.Stamp(file.ModifiedTicks);
        report.Measured = Database.Now();
        var stored = db.SetReport(file, report);
        lock (_failedOnce)
            _failedOnce.Remove(file.Path);
        if (stored && report.Error is { } error && error != before)
        {
            _log.Warn($"{file.Path}: {error}");
            db.AddEvent(Database.Unreadable, file.Path, error);
            _home.Problem(file.Path, Database.Unreadable, Text.MeasureError(error));
        }
        SyncTags(db, file, physical, emptyCounts: false, known.GetValueOrDefault(info.Name)?.Tags);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> _folderGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> _folderTasks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A worker that checks a long film does not get to the folder files of its volume
    /// before the film is through. A tag given or a file removed meanwhile would show
    /// there much later, so those folders are written from here in the meantime.
    /// </summary>
    private void WriteFoldersMeanwhile(Database db)
    {
        foreach (var volume in _volumes.Where(v => v.Online && MayWork(v.Guid)))
        {
            lock (_gate)
            {
                if (!_measuring.TryGetValue(volume.Guid, out var work) || !work.Checking
                    || (_folderTasks.TryGetValue(volume.Guid, out var running) && !running.IsCompleted))
                    continue;
            }
            if (!_volumeIds.TryGetValue(volume.Guid, out var id) || db.DirtyFolders(id, 1).Count == 0)
                continue;
            var task = Task.Run(() =>
            {
                try
                {
                    WriteFolders(db, id, volume.Guid, wait: false);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    if (!_stopping)
                        _log.Error($"folder files on {volume.Mount}", e);
                }
            });
            lock (_gate)
                _folderTasks[volume.Guid] = task;
        }
    }

    /// <summary>Lets the writes begun by <see cref="WriteFoldersMeanwhile"/> end.</summary>
    private void FinishFolders()
    {
        Task[] tasks;
        lock (_gate)
            tasks = [.. _folderTasks.Values];
        Task.WaitAll(tasks, TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// Writes the folder files that are due. What MediaWizz wrote into a folder that
    /// holds no media file any more is removed; the folder itself always stays.
    /// </summary>
    private bool WriteFolders(Database db, long volumeId, string guid, bool wait = true)
    {
        while (!_stopping && db.DirtyFolders(volumeId, MeasureBatch) is { Count: > 0 } folders)
        {
            foreach (var folder in folders)
            {
                if (wait ? !WaitForTurn(guid) : _stopping || !MayWork(guid))
                    return false;
                LibraryPaths paths;
                string name;
                bool list;
                lock (_gate)
                {
                    paths = _paths;
                    name = _settings.FolderFile;
                    list = _settings.Check is { Checksums: true, ChecksumSfv: true };
                }
                var physical = paths.ToPhysical(folder);
                // One at a time per volume: the worker and the writer in between may meet at a folder.
                lock (_folderGates.GetOrAdd(guid, _ => new object()))
                {
                    try
                    {
                        // Unmark first: a change during the write marks the folder again.
                        if (!db.FolderWritten(folder))
                            continue; // written by the other one just now
                        if (physical is null || !Directory.Exists(physical))
                        {
                            TellFolder(folder); // gone: whoever keeps a list of the collection wants to know
                            continue;
                        }
                        if (name.Length > 0)
                        {
                            FolderFile.Save(Path.Combine(physical, name), db.ReportsIn(folder));
                            TellFolder(folder);
                        }
                        if (list)
                            SfvFile.Save(physical, db.ChecksumsIn(folder));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        _log.Warn($"{folder}: {e.Message}");
                        db.PostponeFolder(folder, volumeId, TimeSpan.FromHours(1));
                    }
                }
            }
        }
        return true;
    }
}
