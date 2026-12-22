using System.Globalization;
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
    string? Crc32);

/// <summary>
/// The MediaWizz database (SQLite). Only the service writes to it. Paths are
/// logical paths under the watched roots; the physical volume is kept beside them.
/// </summary>
public sealed class Database : IDisposable
{
    public const int SchemaVersion = 1;
    private readonly SqliteConnection _db;
    private readonly Lock _gate = new();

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
            var state = edited || known.State == "new" ? "new" : moved || cameBack ? "verify" : known.State;
            Execute("""
                UPDATE files SET volume_id = $v, file_ref = $r, size = $s, mtime = $m, state = $st,
                    missing_since = NULL, changed = CASE WHEN $e THEN $t ELSE changed END
                WHERE id = $id
                """, ("$v", volumeId), ("$r", fileReference), ("$s", size), ("$m", modifiedTicks),
                ("$st", state), ("$e", edited ? 1 : 0), ("$t", now), ("$id", known.Id));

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
            if (!folder)
            {
                // A file that already exists under the new name is replaced by the renamed one.
                Execute("DELETE FROM files WHERE path = $n", ("$n", newPath));
                count = Execute("UPDATE files SET path = $n WHERE path = $o", ("$n", newPath), ("$o", oldPath));
            }
            else
            {
                var prefix = oldPath.TrimEnd('\\') + "\\";
                count = Execute("""
                    UPDATE files SET path = $n || substr(path, length($o) + 1)
                    WHERE substr(path, 1, length($p)) = $p COLLATE NOCASE
                    """, ("$n", newPath.TrimEnd('\\')), ("$o", oldPath.TrimEnd('\\')), ("$p", prefix));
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
                SELECT id, path, volume_id, file_ref, size, mtime, state, crc32 FROM files WHERE path = $p
                """, ("$p", path));
            using var r = cmd.ExecuteReader();
            return r.Read() ? Read(r) : null;
        }
    }

    public FileRecord? FindByReference(long volumeId, long fileReference)
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, path, volume_id, file_ref, size, mtime, state, crc32 FROM files
                WHERE volume_id = $v AND file_ref = $r AND state <> 'deleted'
                """, ("$v", volumeId), ("$r", fileReference));
            using var r = cmd.ExecuteReader();
            return r.Read() ? Read(r) : null;
        }
    }

    /// <summary>Paths of the files below a folder that belong to the volume and are not marked deleted.</summary>
    public IReadOnlyList<string> PathsUnder(string folder, long volumeId)
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT path FROM files
                WHERE volume_id = $v AND state <> 'deleted' AND substr(path, 1, length($p)) = $p COLLATE NOCASE
                """, ("$v", volumeId), ("$p", folder.TrimEnd('\\') + "\\"));
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read())
                list.Add(r.GetString(0));
            return list;
        }
    }

    public long CountFiles() => Count("SELECT count(*) FROM files WHERE state <> 'deleted'");

    /// <summary>Files that still wait for work (new, edited or moved).</summary>
    public long CountWaiting() => Count("SELECT count(*) FROM files WHERE state IN ('new', 'verify')");

    // ---- events -----------------------------------------------------------

    public void AddEvent(string kind, string? path, string? detail)
    {
        lock (_gate)
            AddEventLocked(kind, path, detail);
    }

    private void AddEventLocked(string kind, string? path, string? detail) =>
        Execute("INSERT INTO events(time, kind, path, detail) VALUES($t, $k, $p, $d)",
            ("$t", Now()), ("$k", kind), ("$p", path), ("$d", detail));

    public IReadOnlyList<(string Time, string Kind, string? Path, string? Detail)> RecentEvents(int count)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT time, kind, path, detail FROM events ORDER BY id DESC LIMIT $n", ("$n", count));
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
        lock (_gate)
        {
            using var copy = new SqliteConnection($"Data Source={target};Pooling=False");
            copy.Open();
            _db.BackupDatabase(copy);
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
        r.IsDBNull(7) ? null : r.GetString(7));

    private long Count(string sql)
    {
        lock (_gate)
            return Convert.ToInt64(Scalar(sql), CultureInfo.InvariantCulture);
    }

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] args)
    {
        var cmd = _db.CreateCommand();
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

    public void Dispose() => _db.Dispose();
}
