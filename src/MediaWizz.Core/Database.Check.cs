using System.Globalization;
using System.Text.Json;

namespace MediaWizz;

public sealed record Problem(string Path, string Kind, string Detail, string? Time);

/// <summary>What the check of a file has to do.</summary>
public sealed record CheckTask(FileRecord File, bool Play, bool Checksum, bool ByHand);

/// <summary>The part of the database that plans checks and keeps their results.</summary>
public sealed partial class Database
{
    public const int PriorityClip = 0;
    public const int PriorityMovie = 1;
    public const int PriorityArrival = 2;
    public const int PriorityByHand = 3;

    private static readonly TimeSpan FolderDelay = TimeSpan.FromMinutes(10);

    private const string Columns = "id, path, volume_id, file_ref, size, mtime, state, crc32, report IS NOT NULL";
    private const string Due = """
        state IN ('measured', 'verify') AND (priority = 3 OR ($play AND decoded IS NULL)
            OR ($crc AND (crc_time IS NULL OR state = 'verify')))
        """;

    /// <summary>
    /// The next file to check: asked for by hand, then new arrivals, movies and
    /// clips; when nothing is left, the one whose checksum was verified longest ago.
    /// </summary>
    public CheckTask? NextToCheck(long volumeId, CheckSettings settings, bool canPlay)
    {
        lock (_gate)
        {
            var play = settings.Playback && canPlay;
            (string, object?)[] args = [("$v", volumeId), ("$t", Seconds()), ("$play", play ? 1 : 0), ("$crc", settings.Checksums ? 1 : 0)];
            using (var cmd = Command($"""
                SELECT {Columns}, decoded IS NULL, crc_time IS NULL, coalesce(priority, 0) FROM files
                WHERE volume_id = $v AND retry_after <= $t AND {Due}
                ORDER BY priority DESC, path LIMIT 1
                """, args))
            {
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    var file = Read(r);
                    var hand = r.GetInt64(11) == PriorityByHand;
                    return new CheckTask(file, play && (hand || r.GetInt64(9) != 0),
                        settings.Checksums && (hand || r.GetInt64(10) != 0 || file.State == "verify"), hand);
                }
            }
            if (!settings.Checksums || settings.VerifyAfterDays == 0)
                return null;
            var before = DateTime.UtcNow.AddDays(-settings.VerifyAfterDays).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            using var old = Command($"""
                SELECT {Columns} FROM files
                WHERE volume_id = $v AND state = 'measured' AND crc_state = 'ok' AND verified < $b AND retry_after <= $t
                ORDER BY verified LIMIT 1
                """, ("$v", volumeId), ("$t", Seconds()), ("$b", before));
            return ReadAll(old).FirstOrDefault() is { } due ? new CheckTask(due, false, true, false) : null;
        }
    }

    /// <summary>Files and bytes that are still to be checked.</summary>
    public (long Files, long Bytes) CountToCheck(CheckSettings settings, bool canPlay)
    {
        lock (_viewGate)
        {
            using var cmd = View($"SELECT count(*), coalesce(sum(size), 0) FROM files WHERE {Due}",
                ("$play", settings.Playback && canPlay ? 1 : 0), ("$crc", settings.Checksums ? 1 : 0));
            using var r = cmd.ExecuteReader();
            r.Read();
            return (r.GetInt64(0), r.GetInt64(1));
        }
    }

    /// <summary>True when a measured file on this volume waits for a check asked for by hand.</summary>
    public bool IsWantedByHand(long volumeId)
    {
        lock (_gate)
            return Scalar("SELECT 1 FROM files WHERE volume_id = $v AND priority = 3 AND retry_after <= $t AND state IN ('measured', 'verify') LIMIT 1",
                ("$v", volumeId), ("$t", Seconds())) is not null;
    }

    public long CountByHand() => Count("SELECT count(*) FROM files WHERE priority = 3 AND state <> 'deleted'");

    /// <summary>Stores the verdict on playing a file, unless the file changed meanwhile.</summary>
    public bool SetPlayed(FileRecord file, CheckReport check)
    {
        lock (_gate)
        {
            string? json;
            using (var cmd = Command("SELECT report FROM files WHERE id = $id", ("$id", file.Id)))
                json = cmd.ExecuteScalar() as string;
            if (json is null || JsonSerializer.Deserialize<FileReport>(json, Pipe.Json) is not { } report)
                return false;
            report.Check = check;
            var done = Execute("""
                UPDATE files SET report = $r, decoded = $t, play_state = $ps
                WHERE id = $id AND size = $s AND mtime = $m AND state <> 'deleted'
                """, ("$r", JsonSerializer.Serialize(report, Pipe.Json)), ("$t", check.Time), ("$ps", check.Result),
                ("$id", file.Id), ("$s", file.Size), ("$m", file.ModifiedTicks)) > 0;
            if (done)
            {
                if (PlayState.IsProblem(check.Result))
                    AddEventLocked(check.Result, file.Path, check.Messages.FirstOrDefault());
                MarkDirtyLaterLocked(file.Path, file.VolumeId ?? 0, FolderDelay);
            }
            return done;
        }
    }

    public (string? Crc, string? State) GetChecksum(FileRecord file)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT crc32, crc_state FROM files WHERE id = $id", ("$id", file.Id));
            using var r = cmd.ExecuteReader();
            return r.Read() ? (r.IsDBNull(0) ? null : r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)) : (null, null);
        }
    }

    /// <summary>
    /// Stores a checksum. <paramref name="problem"/> is null, "mismatch" or
    /// "corrupt"; then <paramref name="found"/> is what the file has now.
    /// </summary>
    public bool SetChecksum(FileRecord file, string crc, string? problem, string? found, string? note)
    {
        lock (_gate)
        {
            var done = Execute("""
                UPDATE files SET crc32 = $c, crc_time = coalesce(crc_time, $t), verified = $t, crc_state = $st, crc_found = $f,
                    crc_note = $n, state = 'measured'
                WHERE id = $id AND size = $s AND mtime = $m AND state <> 'deleted'
                """, ("$c", crc), ("$t", Now()), ("$st", problem ?? "ok"), ("$f", found), ("$n", note),
                ("$id", file.Id), ("$s", file.Size), ("$m", file.ModifiedTicks)) > 0;
            if (done)
            {
                if (problem is not null)
                    AddEventLocked(problem, file.Path, note);
                MarkDirtyLaterLocked(file.Path, file.VolumeId ?? 0, FolderDelay);
            }
            return done;
        }
    }

    /// <summary>Ends the special rank of a file that was asked for by hand or had just arrived.</summary>
    public void Checked(FileRecord file)
    {
        lock (_gate)
            Execute("UPDATE files SET priority = 0 WHERE id = $id AND priority > 1", ("$id", file.Id));
    }

    /// <summary>Asks for a check of a file or of everything below a folder. Returns the number of files.</summary>
    public int RequestCheck(string path)
    {
        lock (_gate)
        {
            var (from, to) = Range(path);
            return Execute("""
                UPDATE files SET priority = 3, retry_after = 0
                WHERE (path = $p OR (path > $f AND path < $u)) AND state <> 'deleted'
                """, ("$p", path), ("$f", from), ("$u", to));
        }
    }

    public void SetArrival(string path)
    {
        lock (_gate)
            Execute("UPDATE files SET priority = 2 WHERE path = $p AND coalesce(priority, 0) < 2", ("$p", path));
    }

    /// <summary>Gives files without a rank one: movies come before clips. Returns how many were handled.</summary>
    public int RankFiles(Func<string, bool> isMovie, int count = 5000)
    {
        lock (_gate)
        {
            var files = new List<(long Id, string Path)>();
            using (var cmd = Command("SELECT id, path FROM files WHERE priority IS NULL LIMIT $n", ("$n", count)))
            {
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    files.Add((r.GetInt64(0), r.GetString(1)));
            }
            if (files.Count == 0)
                return 0;
            using var transaction = _db.BeginTransaction();
            foreach (var (id, path) in files)
            {
                using var cmd = Command("UPDATE files SET priority = $r WHERE id = $id",
                    ("$r", isMovie(path) ? PriorityMovie : PriorityClip), ("$id", id));
                cmd.Transaction = transaction;
                cmd.ExecuteNonQuery();
            }
            transaction.Commit();
            return files.Count;
        }
    }

    /// <summary>Good checksums of the files directly in a folder.</summary>
    public Dictionary<string, string> ChecksumsIn(string folder)
    {
        lock (_gate)
        {
            var (from, to) = Range(folder);
            using var cmd = Command("""
                SELECT path, crc32 FROM files
                WHERE path > $f AND path < $u AND instr(substr(path, length($f) + 1), '\') = 0
                    AND crc32 IS NOT NULL AND crc_state = 'ok' AND state <> 'deleted'
                """, ("$f", from), ("$u", to));
            using var r = cmd.ExecuteReader();
            var list = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (r.Read())
                list[r.GetString(0)[from.Length..]] = r.GetString(1);
            return list;
        }
    }

    private const string IsProblem =
        "(play_state IN ('damaged', 'unplayable') OR crc_state IN ('mismatch', 'corrupt') OR measure_error IS NOT NULL) AND state <> 'deleted'";

    /// <summary>Kind of the problem of a file that could not be measured.</summary>
    public const string Unreadable = "unreadable";

    /// <summary>Why a file could not be measured last time, or null.</summary>
    public string? MeasureErrorOf(FileRecord file)
    {
        lock (_gate)
            return Scalar("SELECT measure_error FROM files WHERE id = $id", ("$id", file.Id)) as string;
    }

    public long CountProblems() => Count($"SELECT count(*) FROM files WHERE {IsProblem}");

    public IReadOnlyList<Problem> Problems(int count)
    {
        lock (_viewGate)
        {
            using var cmd = View($"""
                SELECT path, play_state, crc_state, crc_note, report, decoded, verified, measure_error, measured FROM files
                WHERE {IsProblem} ORDER BY path LIMIT $n
                """, ("$n", count));
            using var r = cmd.ExecuteReader();
            var list = new List<Problem>();
            while (r.Read())
            {
                string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
                if (S(2) is "mismatch" or "corrupt")
                    list.Add(new Problem(r.GetString(0), S(2)!, S(3) ?? "", S(6)));
                if (PlayState.IsProblem(S(1)))
                {
                    var check = S(4) is { } json ? JsonSerializer.Deserialize<FileReport>(json, Pipe.Json) : null;
                    list.Add(new Problem(r.GetString(0), S(1)!, Text.Describe(check), S(5)));
                }
                else if (S(7) is { } error)
                {
                    // Once a check has found the file unplayable, that says more.
                    list.Add(new Problem(r.GetString(0), Unreadable, Text.MeasureError(error), S(8)));
                }
            }
            return list;
        }
    }

    /// <summary>Takes the present content of a file as good. Returns its checksum, or null when there was nothing to settle.</summary>
    public string? AcceptChecksum(string path)
    {
        lock (_gate)
        {
            var file = Find(path);
            if (file is null)
                return null;
            string? crc;
            using (var cmd = Command("SELECT crc_found FROM files WHERE id = $id AND crc_state IN ('mismatch', 'corrupt')", ("$id", file.Id)))
                crc = cmd.ExecuteScalar() as string;
            if (crc is null)
                return null;
            Execute("UPDATE files SET crc32 = $c, crc_state = 'ok', crc_found = NULL, crc_note = NULL WHERE id = $id", ("$c", crc), ("$id", file.Id));
            AddEventLocked("accepted", path, crc);
            MarkDirtyLocked(path, file.VolumeId ?? 0);
            return crc;
        }
    }
}
