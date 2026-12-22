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
        public Thread? Thread { get; set; }
    }

    private readonly Dictionary<string, Measuring> _measuring = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _stopping;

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
                || (db.NextToMeasure(id, 1).Count == 0 && db.DirtyFolders(id, 1).Count == 0))
                continue;
            var work = new Measuring(_platform.CreateMeasurer());
            work.Thread = new Thread(() =>
            {
                try
                {
                    using var background = _platform.BackgroundMode();
                    MeasureVolume(db, id, volume.Guid, work.Measurer);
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
            work.Measurer.Dispose(); // ends a measurement in progress
        foreach (var work in running)
            work.Thread?.Join(TimeSpan.FromSeconds(10));
    }

    /// <summary>Hands the helpers' reads to the load check while they happen, so that they do not look like another program.</summary>
    private void CountMeasurerReads()
    {
        lock (_gate)
        {
            foreach (var (guid, work) in _measuring)
            {
                var total = work.Measurer.BytesRead;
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
            if (batch.Count == 0)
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

        if (known.TryGetValue(info.Name, out var report) && report.Measured is not null && report.Fits(file.Size, file.ModifiedTicks))
        {
            db.SetReport(file, report); // measured before, e.g. by another installation or before a move
            return;
        }
        try
        {
            report = MediaInfoReport.Parse(measurer.Measure(physical));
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
            _log.Warn($"{file.Path}: {e.Message}");
            report = new FileReport { Error = e.Message };
        }
        report.Name = info.Name;
        report.Size = file.Size;
        report.Modified = FileReport.Stamp(file.ModifiedTicks);
        report.Measured = Database.Now();
        db.SetReport(file, report);
    }

    private bool WriteFolders(Database db, long volumeId, string guid)
    {
        while (db.DirtyFolders(volumeId, MeasureBatch) is { Count: > 0 } folders)
        {
            foreach (var folder in folders)
            {
                if (!WaitForTurn(guid))
                    return false;
                LibraryPaths paths;
                string name;
                lock (_gate)
                {
                    paths = _paths;
                    name = _settings.FolderFile;
                }
                var physical = paths.ToPhysical(folder);
                try
                {
                    // Unmark first: a change during the write marks the folder again.
                    db.FolderWritten(folder);
                    if (name.Length > 0 && physical is not null && Directory.Exists(physical))
                        FolderFile.Save(Path.Combine(physical, name), db.ReportsIn(folder));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _log.Warn($"{folder}: {e.Message}");
                    db.PostponeFolder(folder, volumeId, TimeSpan.FromHours(1));
                }
            }
        }
        return true;
    }
}
