namespace MediaWizz;

public sealed partial class Database
{
    /// <summary>Tags given by hand, by path, for the files at or below a path.</summary>
    public IReadOnlyList<(FileRecord File, List<string> Tags)> TaggedUnder(string path, bool untagged = false)
    {
        lock (_gate)
        {
            var (from, to) = Range(path);
            var files = new List<FileRecord>();
            using (var cmd = Command($"""
                SELECT {Columns} FROM files
                WHERE (path = $p OR (path > $f AND path < $u)) AND state <> 'deleted'
                    {(untagged ? "" : "AND id IN (SELECT file_id FROM tags)")} ORDER BY path
                """, ("$p", path), ("$f", from), ("$u", to)))
                files = ReadAll(cmd).ToList();
            return files.Select(f => (f, TagsLocked(f.Id))).ToList();
        }
    }

    /// <summary>All folders that hold known files.</summary>
    public IReadOnlyList<string> Folders()
    {
        lock (_viewGate)
        {
            using var cmd = View("SELECT path FROM files WHERE state <> 'deleted'");
            using var r = cmd.ExecuteReader();
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (r.Read())
            {
                var path = r.GetString(0);
                folders.Add(path[..Math.Max(0, path.LastIndexOf('\\'))]);
            }
            return folders.ToList();
        }
    }

    public List<string> TagsOf(long fileId)
    {
        lock (_gate)
            return TagsLocked(fileId);
    }

    private List<string> TagsLocked(long fileId)
    {
        using var cmd = Command("SELECT tag FROM tags WHERE file_id = $id ORDER BY position", ("$id", fileId));
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read())
            list.Add(r.GetString(0));
        return list;
    }

    /// <summary>Files that carry a tag.</summary>
    public IReadOnlyList<(FileRecord File, List<string> Tags)> FilesWithTag(string tag)
    {
        lock (_gate)
        {
            List<FileRecord> files;
            using (var cmd = Command($"SELECT {Columns} FROM files WHERE state <> 'deleted' AND id IN (SELECT file_id FROM tags WHERE tag = $t) ORDER BY path", ("$t", tag)))
                files = ReadAll(cmd).ToList();
            return files.Select(f => (f, TagsLocked(f.Id))).ToList();
        }
    }

    public IReadOnlyList<(string Tag, long Files)> CountTags()
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT tag, count(*) FROM tags JOIN files ON files.id = file_id WHERE state <> 'deleted'
                GROUP BY tag ORDER BY count(*) DESC, tag
                """);
            using var r = cmd.ExecuteReader();
            var list = new List<(string, long)>();
            while (r.Read())
                list.Add((r.GetString(0), r.GetInt64(1)));
            return list;
        }
    }

    /// <summary>
    /// The file ID under which the stream with the tags was last seen or written,
    /// or null. Only a stream known to have been at this very file can have been
    /// removed from it on purpose.
    /// </summary>
    public long? TagStreamOf(long fileId)
    {
        lock (_gate)
            return Scalar("SELECT tag_stream FROM files WHERE id = $id", ("$id", fileId)) is long reference ? reference : null;
    }

    public void SetTagStream(long fileId, long? reference)
    {
        lock (_gate)
            Execute("UPDATE files SET tag_stream = $r WHERE id = $id AND tag_stream IS NOT $r", ("$r", reference), ("$id", fileId));
    }

    /// <summary>Tagged files of a volume whose stream is not known to exist: never looked at, lost, or not written yet.</summary>
    public IReadOnlyList<FileRecord> TaggedWithoutStream(long volumeId, int count)
    {
        lock (_gate)
        {
            using var cmd = Command($"""
                SELECT {Columns} FROM files
                WHERE volume_id = $v AND state <> 'deleted' AND tag_stream IS NULL AND id IN (SELECT file_id FROM tags)
                ORDER BY path LIMIT $n
                """, ("$v", volumeId), ("$n", count));
            return ReadAll(cmd).ToList();
        }
    }

    public void SetTags(FileRecord file, IReadOnlyList<string> tags)
    {
        lock (_gate)
        {
            using var transaction = _db.BeginTransaction();
            Execute("DELETE FROM tags WHERE file_id = $id", ("$id", file.Id));
            for (var i = 0; i < tags.Count; i++)
                Execute("INSERT OR IGNORE INTO tags(file_id, position, tag) VALUES($id, $n, $t)", ("$id", file.Id), ("$n", i), ("$t", tags[i]));
            MarkDirtyLocked(file.Path, file.VolumeId ?? 0);
            transaction.Commit();
        }
    }
}
