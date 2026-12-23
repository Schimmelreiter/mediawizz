using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MediaWizz;

public enum SeenResult
{
    Unchanged,
    New,
    Changed,
    Moved,
}

public sealed record FileRecord(
    long Id,
    string Path,
    long? VolumeId,
    long? FileReference,
    long Size,
    long ModifiedTicks,
    string State,
    string? Crc32,
    bool Measured);

/// <summary>
/// The MediaWizz database (SQLite). Only the service writes to it. Paths are
/// logical paths under the watched roots; the physical volume is kept beside them.
/// </summary>
public sealed partial class Database : IDisposable
{
    public const int SchemaVersion = 11;
    private readonly SqliteConnection _db;
    private readonly Lock _gate = new();

    // A second connection for questions that only look. In WAL mode it never
    // waits for a write, which can take seconds on a busy drive.
    private readonly SqliteConnection _view;
    private readonly Lock _viewGate = new();

    public Database(string file)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(file))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        _db.Open();
        Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;");
        Migrate();
        _view = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        _view.Open();
    }

    public static string Now() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private void Migrate()
    {
        var version = Convert.ToInt32(Scalar("PRAGMA user_version"), CultureInfo.InvariantCulture);
        if (version > SchemaVersion)
            throw new InvalidOperationException($"Database schema {version} is newer than this program ({SchemaVersion}).");
        if (version < 1)
        {
            Execute("""
                CREATE TABLE volumes(
                    id INTEGER PRIMARY KEY,
                    guid TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    label TEXT,
                    mount TEXT,
                    online INTEGER NOT NULL DEFAULT 0,
                    last_seen TEXT,
                    journal_id INTEGER,
                    next_usn INTEGER);
                CREATE TABLE files(
                    id INTEGER PRIMARY KEY,
                    path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    volume_id INTEGER REFERENCES volumes(id),
                    file_ref INTEGER,
                    size INTEGER NOT NULL,
                    mtime INTEGER NOT NULL,
                    state TEXT NOT NULL DEFAULT 'new',
                    first_seen TEXT NOT NULL,
                    changed TEXT,
                    measured TEXT,
                    crc32 TEXT,
                    crc_time TEXT,
                    decoded TEXT,
                    verified TEXT,
                    missing_since TEXT);
                CREATE INDEX files_ref ON files(volume_id, file_ref);
                CREATE INDEX files_state ON files(state);
                CREATE TABLE events(
                    id INTEGER PRIMARY KEY,
                    time TEXT NOT NULL,
                    kind TEXT NOT NULL,
                    path TEXT,
                    detail TEXT);
                CREATE INDEX events_time ON events(time);
                PRAGMA user_version = 1;
                """);
        }
        if (version < 2)
        {
            Execute("""
                BEGIN;
                ALTER TABLE files ADD COLUMN report TEXT;
                ALTER TABLE files ADD COLUMN retry_after INTEGER NOT NULL DEFAULT 0;
                CREATE TABLE dirty_folders(
                    path TEXT PRIMARY KEY COLLATE NOCASE,
                    volume_id INTEGER NOT NULL,
                    retry_after INTEGER NOT NULL DEFAULT 0);
                PRAGMA user_version = 2;
                COMMIT;
                """);
        }
        if (version < 3)
        {
            Execute("""
                BEGIN;
                ALTER TABLE files ADD COLUMN priority INTEGER;
                ALTER TABLE files ADD COLUMN play_state TEXT;
                ALTER TABLE files ADD COLUMN crc_state TEXT;
                ALTER TABLE files ADD COLUMN crc_found TEXT;
                ALTER TABLE files ADD COLUMN crc_note TEXT;
                CREATE INDEX files_check ON files(volume_id, priority DESC, path) WHERE state IN ('measured', 'verify');
                CREATE INDEX files_problem ON files(path) WHERE play_state IN ('damaged', 'unplayable') OR crc_state IN ('mismatch', 'corrupt');
                PRAGMA user_version = 3;
                COMMIT;
                """);
        }
        if (version < 4)
        {
            Execute("""
                BEGIN;
                CREATE TABLE tags(
                    file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
                    position INTEGER NOT NULL,
                    tag TEXT NOT NULL COLLATE NOCASE,
                    PRIMARY KEY(file_id, tag)) WITHOUT ROWID;
                CREATE INDEX tags_tag ON tags(tag);
                PRAGMA user_version = 4;
                COMMIT;
                """);
        }
        if (version < 5)
        {
            // For "which checksum was verified longest ago", asked every few seconds once everything is checked.
            Execute("""
                BEGIN;
                CREATE INDEX files_verified ON files(volume_id, verified) WHERE state = 'measured' AND crc_state = 'ok';
                PRAGMA user_version = 5;
                COMMIT;
                """);
        }
        if (version < 6)
        {
            // The file ID under which the stream with the tags was last seen or written; empty when it is not known to exist.
            Execute("""
                BEGIN;
                ALTER TABLE files ADD COLUMN tag_stream INTEGER;
                PRAGMA user_version = 6;
                COMMIT;
                """);
        }
        if (version < 7)
        {
            // Why a file could not be measured, as a column of its own: such files count as problems.
            // Those known so far are measured once more, now with a second opinion.
            Execute("""
                BEGIN;
                ALTER TABLE files ADD COLUMN measure_error TEXT;
                UPDATE files SET measure_error = json_extract(report, '$.error')
                    WHERE report LIKE '%"error"%' AND json_valid(report);
                UPDATE files SET state = 'new', retry_after = 0 WHERE measure_error IS NOT NULL AND state <> 'deleted';
                PRAGMA user_version = 7;
                COMMIT;
                """);
        }
        if (version < 8)
        {
            // Reports without a duration are made anew: the second opinion may know it,
            // and some of them describe files that are no media at all.
            Execute("""
                BEGIN;
                UPDATE files SET state = 'new', retry_after = 0
                    WHERE state NOT IN ('deleted', 'new') AND report IS NOT NULL AND measure_error IS NULL
                        AND (report NOT LIKE '%"duration":%' OR report LIKE '%"duration":0,%');
                PRAGMA user_version = 8;
                COMMIT;
                """);
        }
        if (version < 9)
        {
            // Bitrates MediaInfo worked out over a duration of next to nothing: measured once more.
            Execute("""
                BEGIN;
                UPDATE files SET state = 'new', retry_after = 0
                    WHERE state NOT IN ('deleted', 'new') AND report IS NOT NULL AND measure_error IS NULL AND json_valid(report)
                        AND json_extract(report, '$.bitrateKbit') > 1000000;
                PRAGMA user_version = 9;
                COMMIT;
                """);
        }
        if (version is 8 or 9 or 10)
        {
            // Versions 0.6.6 and 0.6.7 took the duration of DVD files from ffprobe, which is not to
            // be relied on there. What they measured of that kind is measured once more.
            Execute("""
                UPDATE files SET state = 'new', retry_after = 0
                    WHERE state NOT IN ('deleted', 'new') AND report LIKE '%"container":"MPEG-PS"%' AND json_valid(report)
                        AND json_extract(report, '$.duration') > 0
                        AND measured >= (SELECT min(time) FROM events WHERE kind = 'service'
                            AND (detail LIKE 'started 0.6.6%' OR detail LIKE 'started 0.6.7%'));
                """);
            // There the step before had no effect: the files got their old reports back from the folder files.
            Execute("""
                UPDATE files SET state = 'new', retry_after = 0
                    WHERE state NOT IN ('deleted', 'new') AND report IS NOT NULL AND measure_error IS NULL AND json_valid(report)
                        AND json_extract(report, '$.bitrateKbit') > 1000000;
                """);
        }
        if (version < 11)
            Execute("PRAGMA user_version = 11;");
    }

    // ---- volumes ----------------------------------------------------------

    public long UpsertVolume(string guid, string? label, string? mount, bool online)
    {
        lock (_gate)
        {
            Execute("""
                INSERT INTO volumes(guid, label, mount, online, last_seen) VALUES($g, $l, $m, $o, $t)
                ON CONFLICT(guid) DO UPDATE SET label = coalesce($l, label), mount = coalesce($m, mount),
                    online = $o, last_seen = CASE WHEN $o THEN $t ELSE last_seen END
                """, ("$g", guid), ("$l", label), ("$m", mount), ("$o", online ? 1 : 0), ("$t", Now()));
            return Convert.ToInt64(Scalar("SELECT id FROM volumes WHERE guid = $g", ("$g", guid)), CultureInfo.InvariantCulture);
        }
    }

    public (long? JournalId, long? NextUsn) GetJournalPosition(long volumeId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT journal_id, next_usn FROM volumes WHERE id = $v", ("$v", volumeId));
            using var r = cmd.ExecuteReader();
            return r.Read()
                ? (r.IsDBNull(0) ? null : r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1))
                : (null, null);
        }
    }

    public void SetJournalPosition(long volumeId, long journalId, long nextUsn)
    {
        lock (_gate)
            Execute("UPDATE volumes SET journal_id = $j, next_usn = $n WHERE id = $v",
                ("$j", journalId), ("$n", nextUsn), ("$v", volumeId));
    }

    // ---- files ------------------------------------------------------------

    /// <summary>
    /// Records that a file exists with this size and time. Same logical path on
    /// another volume means the folder was moved to another RAID: the CRC has to
    /// be verified again. A different size or time means the file was edited.
    /// </summary>
    public SeenResult RecordSeen(string path, long volumeId, long? fileReference, long size, long modifiedTicks, bool logNew = true)
    {
        lock (_gate)
        {
            var known = Find(path);
            var now = Now();
            if (known is null)
            {
                Execute("""
                    INSERT INTO files(path, volume_id, file_ref, size, mtime, state, first_seen)
                    VALUES($p, $v, $r, $s, $m, 'new', $t)
                    """, ("$p", path), ("$v", volumeId), ("$r", fileReference), ("$s", size), ("$m", modifiedTicks), ("$t", now));
                if (logNew)
                    AddEventLocked("new", path, null);
                return SeenResult.New;
            }

            var edited = known.Size != size || known.ModifiedTicks != modifiedTicks;
            var moved = known.VolumeId != volumeId;
            var cameBack = known.State == "deleted";
            if (!edited && !moved && !cameBack && known.FileReference == fileReference)
                return SeenResult.Unchanged;

            // An edited file is measured anew; a moved one keeps its data but is verified again.
            // Verifying needs a checksum; without one there is nothing to compare.
            var measured = known.Measured;
            var state = edited || !measured ? "new" : (moved || cameBack) && known.Crc32 is not null ? "verify" : "measured";
            Execute("""
                UPDATE files SET volume_id = $v, file_ref = $r, size = $s, mtime = $m, state = $st,
                    report = CASE WHEN $e THEN NULL ELSE report END, retry_after = 0,
                    decoded = CASE WHEN $e THEN NULL ELSE decoded END,
                    play_state = CASE WHEN $e THEN NULL ELSE play_state END,
                    crc_state = CASE WHEN $e THEN 'edited' ELSE crc_state END,
                    crc32 = CASE WHEN $e THEN NULL ELSE crc32 END,
                    crc_time = CASE WHEN $e THEN NULL ELSE crc_time END,
                    crc_found = CASE WHEN $e THEN NULL ELSE crc_found END,
                    crc_note = CASE WHEN $e THEN NULL ELSE crc_note END,
                    priority = CASE WHEN $e AND coalesce(priority, 0) < 2 THEN 2 ELSE priority END,
                    tag_stream = CASE WHEN $e THEN NULL ELSE tag_stream END,
                    missing_since = NULL, changed = CASE WHEN $e THEN $t ELSE changed END
                WHERE id = $id
                """, ("$v", volumeId), ("$r", fileReference), ("$s", size), ("$m", modifiedTicks),
                ("$st", state), ("$e", edited ? 1 : 0), ("$t", now), ("$id", known.Id));

            if (edited || moved || cameBack)
                MarkDirtyLocked(path, volumeId);
            if (edited)
            {
                AddEventLocked("changed", path, $"size {known.Size} -> {size}");
                return SeenResult.Changed;
            }
            if (moved || cameBack)
            {
                AddEventLocked("moved", path, cameBack ? "back" : $"volume {known.VolumeId} -> {volumeId}");
                return SeenResult.Moved;
            }
            return SeenResult.Unchanged;
        }
    }

    /// <summary>
    /// Marks a file as deleted, but only if the deletion came from the volume and
    /// file the record belongs to. A delete on the old RAID after a move to a new
    /// one must not hit the moved file.
    /// </summary>
    public bool MarkDeleted(string path, long volumeId, long? fileReference)
    {
        lock (_gate)
        {
            var known = Find(path);
            if (known is null || known.State == "deleted" || known.VolumeId != volumeId)
                return false;
            if (fileReference is not null && known.FileReference is not null && known.FileReference != fileReference)
                return false;
            Execute("UPDATE files SET state = 'deleted', missing_since = $t WHERE id = $id", ("$t", Now()), ("$id", known.Id));
            MarkDirtyLocked(path, volumeId);
            AddEventLocked("deleted", path, null);
            return true;
        }
    }

    /// <summary>Renames a file or, with <paramref name="folder"/>, everything below a folder.</summary>
    public int Rename(string oldPath, string newPath, bool folder)
    {
        lock (_gate)
        {
            if (LibraryPaths.Same(oldPath, newPath))
                return 0;
            int count;
            // A file that already exists under the new name is replaced by the renamed one. Its
            // tags stay with the name unless the renamed file has its own: mostly it is the same
            // film in a better copy, and a file that returns under its old name keeps them as well.
            List<(string Path, long Id, List<string> Tags)> replaced = [];
            void Inherit()
            {
                foreach (var (path, id, tags) in replaced)
                {
                    if (Find(path) is not { } now || now.Id == id || TagsLocked(now.Id).Count > 0)
                        continue;
                    for (var i = 0; i < tags.Count; i++)
                        Execute("INSERT OR IGNORE INTO tags(file_id, position, tag) VALUES($id, $n, $t)", ("$id", now.Id), ("$n", i), ("$t", tags[i]));
                }
            }
            if (!folder)
            {
                if (Find(newPath) is { } old && TagsLocked(old.Id) is { Count: > 0 } tags)
                    replaced.Add((newPath, old.Id, tags));
                Execute("DELETE FROM files WHERE path = $n", ("$n", newPath));
                count = Execute("UPDATE files SET path = $n WHERE path = $o", ("$n", newPath), ("$o", oldPath));
                Inherit();
                if (Find(newPath)?.VolumeId is { } volume)
                {
                    MarkDirtyLocked(oldPath, volume);
                    MarkDirtyLocked(newPath, volume);
                }
            }
            else
            {
                // The folder file moves along and holds names only, so nothing has to be rewritten.
                var (from, to) = Range(oldPath);
                var (newFrom, newTo) = Range(newPath);
                using (var cmd = Command("SELECT id, path FROM files WHERE path > $f AND path < $u AND id IN (SELECT file_id FROM tags)",
                           ("$f", newFrom), ("$u", newTo)))
                {
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                        replaced.Add((r.GetString(1), r.GetInt64(0), []));
                }
                replaced = replaced.Select(x => (x.Path, x.Id, TagsLocked(x.Id))).ToList();
                count = Execute("""
                    UPDATE OR REPLACE files SET path = $n || substr(path, length($o) + 1)
                    WHERE path > $f AND path < $u
                    """, ("$n", newPath.TrimEnd('\\')), ("$o", oldPath.TrimEnd('\\')), ("$f", from), ("$u", to));
                Inherit();
            }
            if (count > 0)
                AddEventLocked("renamed", newPath, folder ? $"{oldPath} ({count})" : oldPath);
            return count;
        }
    }

    public FileRecord? Find(string path)
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, path, volume_id, file_ref, size, mtime, state, crc32, report IS NOT NULL FROM files WHERE path = $p
                """, ("$p", path));
            using var r = cmd.ExecuteReader();
            return r.Read() ? Read(r) : null;
        }
    }

    /// <summary>All paths of one file: more than one when it has hard links.</summary>
    public IReadOnlyList<FileRecord> FindByReference(long volumeId, long fileReference)
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, path, volume_id, file_ref, size, mtime, state, crc32, report IS NOT NULL FROM files
                WHERE volume_id = $v AND file_ref = $r AND state <> 'deleted'
                """, ("$v", volumeId), ("$r", fileReference));
            return ReadAll(cmd);
        }
    }

    /// <summary>Paths of the files below a folder that belong to the volume and are not marked deleted.</summary>
    public IReadOnlyList<string> PathsUnder(string folder, long volumeId)
    {
        lock (_gate)
        {
            var (from, to) = Range(folder);
            using var cmd = Command("""
                SELECT path FROM files WHERE path > $f AND path < $u AND volume_id = $v AND state <> 'deleted'
                """, ("$v", volumeId), ("$f", from), ("$u", to));
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read())
                list.Add(r.GetString(0));
            return list;
        }
    }

    public long CountFiles() => Count("SELECT count(*) FROM files WHERE state <> 'deleted'");

    /// <summary>Known files per volume. A volume that only holds the watched folder with its junctions has none.</summary>
    public IReadOnlyDictionary<long, long> CountFilesByVolume()
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT volume_id, count(*) FROM files WHERE state <> 'deleted' GROUP BY volume_id");
            using var r = cmd.ExecuteReader();
            var counts = new Dictionary<long, long>();
            while (r.Read())
                counts[r.GetInt64(0)] = r.GetInt64(1);
            return counts;
        }
    }

    /// <summary>Files that still have to be measured.</summary>
    public long CountWaiting() => Count("SELECT count(*) FROM files WHERE state = 'new'");

    // ---- measuring --------------------------------------------------------

    /// <summary>The next files to measure on a volume: latest arrivals first, otherwise folder by folder.</summary>
    public IReadOnlyList<FileRecord> NextToMeasure(long volumeId, int count)
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, path, volume_id, file_ref, size, mtime, state, crc32, report IS NOT NULL FROM files
                WHERE state = 'new' AND volume_id = $v AND retry_after <= $t
                ORDER BY coalesce(priority, 0) = 3 DESC, substr(coalesce(changed, first_seen), 1, 13) DESC, path LIMIT $n
                """, ("$v", volumeId), ("$t", Seconds()), ("$n", count));
            return ReadAll(cmd);
        }
    }

    /// <summary>Stores a report, unless the file changed again in the meantime.</summary>
    public bool SetReport(FileRecord file, FileReport report)
    {
        lock (_gate)
        {
            var done = Execute("""
                UPDATE files SET report = $r, measured = $t, retry_after = 0, measure_error = $e,
                    decoded = coalesce(decoded, $d), play_state = coalesce(play_state, $ps),
                    state = CASE WHEN crc32 IS NULL AND $c IS NULL THEN 'measured' ELSE 'verify' END,
                    crc32 = coalesce(crc32, $c)
                WHERE id = $id AND path = $p AND size = $s AND mtime = $m AND state = 'new'
                """, ("$r", JsonSerializer.Serialize(report, Pipe.Json)), ("$t", report.Measured ?? Now()), ("$id", file.Id),
                ("$d", report.Check?.Time), ("$ps", report.Check?.Result), ("$c", report.CrcProblem is null ? report.Crc32 : null),
                ("$e", report.Error),
                ("$p", file.Path), ("$s", file.Size), ("$m", file.ModifiedTicks)) > 0;
            if (done && file.VolumeId is { } volume)
                MarkDirtyLocked(file.Path, volume);
            return done;
        }
    }

    public FileReport? ReportOf(FileRecord file)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT report FROM files WHERE id = $id", ("$id", file.Id));
            return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<FileReport>(json, Pipe.Json) : null;
        }
    }

    public void Postpone(FileRecord file, TimeSpan wait)
    {
        lock (_gate)
            Execute("UPDATE files SET retry_after = $t WHERE id = $id", ("$t", Seconds() + (long)wait.TotalSeconds), ("$id", file.Id));
    }

    /// <summary>Reports of the files directly in a folder.</summary>
    public IReadOnlyList<FileReport> ReportsIn(string folder)
    {
        lock (_gate)
        {
            var (from, to) = Range(folder);
            using var cmd = Command("""
                SELECT path, size, mtime, report, crc32, verified, crc_state, id FROM files
                WHERE path > $f AND path < $u AND instr(substr(path, length($f) + 1), '\') = 0
                    AND report IS NOT NULL AND state <> 'deleted'
                """, ("$f", from), ("$u", to));
            using var r = cmd.ExecuteReader();
            var list = new List<FileReport>();
            var ids = new List<long>();
            while (r.Read())
            {
                if (JsonSerializer.Deserialize<FileReport>(r.GetString(3), Pipe.Json) is not { } report)
                    continue;
                // The row knows the current name; the report may be older than a rename.
                report.Name = r.GetString(0)[from.Length..];
                report.Size = r.GetInt64(1);
                report.Modified = FileReport.Stamp(r.GetInt64(2));
                report.Crc32 = r.IsDBNull(4) ? null : r.GetString(4);
                report.Verified = r.IsDBNull(5) || report.Crc32 is null ? null : r.GetString(5);
                report.CrcProblem = !r.IsDBNull(6) && r.GetString(6) is "mismatch" or "corrupt" ? r.GetString(6) : null;
                report.Tags = [];
                ids.Add(r.GetInt64(7));
                list.Add(report);
            }
            r.Close();
            for (var i = 0; i < list.Count; i++)
                list[i].Tags = TagsLocked(ids[i]);
            return list;
        }
    }

    /// <summary>Folders whose file has to be written, without those where files are still to be measured.</summary>
    public IReadOnlyList<string> DirtyFolders(long volumeId, int count)
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT d.path FROM dirty_folders d
                WHERE d.volume_id = $v AND d.retry_after <= $t AND NOT EXISTS(
                    SELECT 1 FROM files f WHERE f.path > d.path || '\' AND f.path < d.path || ']'
                        AND +f.state = 'new' AND f.retry_after <= $t -- '+': search by path, not among all new files
                        AND instr(substr(f.path, length(d.path) + 2), '\') = 0)
                LIMIT $n
                """, ("$v", volumeId), ("$t", Seconds()), ("$n", count));
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read())
                list.Add(r.GetString(0));
            return list;
        }
    }

    /// <summary>Takes the folder off the list of those to write. False when it was not on it any more.</summary>
    public bool FolderWritten(string folder)
    {
        lock (_gate)
            return Execute("DELETE FROM dirty_folders WHERE path = $p", ("$p", folder)) > 0;
    }

    public void PostponeFolder(string folder, long volumeId, TimeSpan wait)
    {
        lock (_gate)
            Execute("INSERT OR REPLACE INTO dirty_folders(path, volume_id, retry_after) VALUES($p, $v, $t)",
                ("$p", folder), ("$v", volumeId), ("$t", Seconds() + (long)wait.TotalSeconds));
    }

    /// <summary>Marks a folder to be written later at the latest; many results in one folder then need one write.</summary>
    private void MarkDirtyLaterLocked(string file, long volumeId, TimeSpan wait)
    {
        var end = file.LastIndexOf('\\');
        if (end > 0)
            Execute("""
                INSERT INTO dirty_folders(path, volume_id, retry_after) VALUES($p, $v, $t)
                ON CONFLICT(path) DO UPDATE SET volume_id = $v, retry_after = min(retry_after, $t)
                """, ("$p", file[..end]), ("$v", volumeId), ("$t", Seconds() + (long)wait.TotalSeconds));
    }

    /// <summary>Nothing more is coming for this folder right now: write it at the next opportunity.</summary>
    public void FolderReady(string folder)
    {
        lock (_gate)
            Execute("UPDATE dirty_folders SET retry_after = 0 WHERE path = $p", ("$p", folder));
    }

    private void MarkDirtyLocked(string file, long volumeId)
    {
        var end = file.LastIndexOf('\\');
        if (end > 0)
            Execute("""
                INSERT INTO dirty_folders(path, volume_id) VALUES($p, $v)
                ON CONFLICT(path) DO UPDATE SET volume_id = $v, retry_after = 0
                """, ("$p", file[..end]), ("$v", volumeId));
    }

    /// <summary>Bounds for an indexed search of everything below a folder: ']' follows '\' in the alphabet.</summary>
    private static (string From, string To) Range(string folder)
    {
        folder = folder.TrimEnd('\\');
        return (folder + "\\", folder + "]");
    }

    private static long Seconds() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // ---- events -----------------------------------------------------------

    public void AddEvent(string kind, string? path, string? detail)
    {
        lock (_gate)
            AddEventLocked(kind, path, detail);
    }

    private void AddEventLocked(string kind, string? path, string? detail) =>
        Execute("INSERT INTO events(time, kind, path, detail) VALUES($t, $k, $p, $d)",
            ("$t", Now()), ("$k", kind), ("$p", path), ("$d", detail));

    /// <summary>Removes events older than this. Returns how many.</summary>
    public int ForgetEvents(TimeSpan age)
    {
        lock (_gate)
            return Execute("DELETE FROM events WHERE time < $t",
                ("$t", DateTime.UtcNow.Subtract(age).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)));
    }

    public IReadOnlyList<(string Time, string Kind, string? Path, string? Detail)> RecentEvents(int count)
    {
        lock (_viewGate)
        {
            using var cmd = View("SELECT time, kind, path, detail FROM events ORDER BY id DESC LIMIT $n", ("$n", count));
            using var r = cmd.ExecuteReader();
            var list = new List<(string, string, string?, string?)>();
            while (r.Read())
                list.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
            return list;
        }
    }

    // ---- backup -----------------------------------------------------------

    /// <summary>Copies the database consistently while it is in use, keeping the newest <paramref name="keep"/>.</summary>
    public string Backup(string directory, int keep = 7)
    {
        Directory.CreateDirectory(directory);
        var target = System.IO.Path.Combine(directory, $"mediawizz-{DateTime.Now:yyyyMMdd-HHmmss}.db");
        try
        {
            lock (_gate)
            {
                using var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Pooling = false }.ToString());
                copy.Open();
                _db.BackupDatabase(copy);
            }
        }
        catch
        {
            try { File.Delete(target); } catch (IOException) { } // half a copy is worth nothing
            throw;
        }
        foreach (var old in Directory.GetFiles(directory, "mediawizz-*.db").OrderDescending().Skip(keep))
            File.Delete(old);
        return target;
    }

    public DateTime? LastBackup(string directory) =>
        Directory.Exists(directory)
            ? Directory.GetFiles(directory, "mediawizz-*.db").Select(File.GetLastWriteTime).DefaultIfEmpty().Max() is var t && t != default ? t : null
            : null;

    // ---- plumbing ---------------------------------------------------------

    private static FileRecord Read(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1),
        r.IsDBNull(2) ? null : r.GetInt64(2),
        r.IsDBNull(3) ? null : r.GetInt64(3),
        r.GetInt64(4), r.GetInt64(5), r.GetString(6),
        r.IsDBNull(7) ? null : r.GetString(7),
        r.GetInt64(8) != 0);

    private static List<FileRecord> ReadAll(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        var list = new List<FileRecord>();
        while (r.Read())
            list.Add(Read(r));
        return list;
    }

    private long Count(string sql)
    {
        lock (_viewGate)
        {
            using var cmd = View(sql);
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    private SqliteCommand View(string sql, params (string Name, object? Value)[] args) => Fill(_view.CreateCommand(), sql, args);

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] args)
    {
        return Fill(_db.CreateCommand(), sql, args);
    }

    private static SqliteCommand Fill(SqliteCommand cmd, string sql, (string Name, object? Value)[] args)
    {
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private int Execute(string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(sql, args);
        return cmd.ExecuteNonQuery();
    }

    private object? Scalar(string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(sql, args);
        return cmd.ExecuteScalar();
    }

    public void Dispose()
    {
        _view.Dispose();
        _db.Dispose();
    }
}
