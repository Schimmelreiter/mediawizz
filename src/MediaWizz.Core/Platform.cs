using System.IO.Pipes;

namespace MediaWizz;

/// <summary>A watched root or a junction below it, with the place it points to.</summary>
public sealed record RootLink(string Logical, string Physical);

/// <summary>A volume that holds part of the collection (one RAID enclosure, usually).</summary>
public sealed record VolumeInfo(string Guid, string Mount, string? Label, bool Online);

public enum ChangeKind
{
    Created,
    Modified,
    Deleted,
    Renamed,
}

/// <summary>
/// One entry of a volume's change journal, already folded per file. The path is
/// null for a deletion whose folder is gone too; the file ID identifies the file.
/// <paramref name="Streams"/>: a named stream was written or removed, perhaps the tags.
/// <paramref name="Data"/>: the content itself was written as well. Writing a file anew
/// takes its named streams away, which is not the same as somebody removing the tags.
/// <paramref name="Usn"/>: where in the journal the entry ends.
/// </summary>
public sealed record Change(ChangeKind Kind, string? PhysicalPath, string? OldPhysicalPath, long FileReference, bool IsDirectory,
    bool Streams = false, bool Data = false, long Usn = 0);

/// <summary>
/// What the journal reported since the stored position. <paramref name="Lost"/>
/// means the journal was recreated or has overwritten entries MediaWizz has not
/// read yet, so the volume needs a full walk.
/// </summary>
public sealed record JournalBatch(long JournalId, long NextUsn, IReadOnlyList<Change> Changes, bool Lost);

/// <summary>The parts of Windows MediaWizz needs. A fake implements it in the tests.</summary>
public interface IPlatform
{
    /// <summary>The roots and every junction below them, without walking into the junction targets.</summary>
    IReadOnlyList<RootLink> ResolveRoots(IEnumerable<string> roots, IReadOnlyCollection<string> excludedNames);

    /// <summary>The volumes that hold these physical paths. Unreachable ones are returned with Online = false.</summary>
    IReadOnlyList<VolumeInfo> VolumesOf(IEnumerable<string> physicalPaths);

    /// <summary>Volume of one physical path, or null.</summary>
    string? VolumeGuidOf(string physicalPath);

    /// <summary>Processor load in percent caused by other programs, i.e. without MediaWizz and its helpers.</summary>
    double CpuPercent();

    /// <summary>Bytes per second read from the volume by all programs.</summary>
    double ReadBytesPerSecond(VolumeInfo volume);

    JournalBatch ReadJournal(VolumeInfo volume, long? journalId, long? nextUsn);

    /// <summary>
    /// Whether the journal holds a write to the content of this file from the given
    /// position up to this moment, finished or not. The journal is read with a
    /// delay, so an entry may describe a file that has been written anew since.
    /// True as well when that cannot be told.
    /// </summary>
    bool ContentWrittenSince(VolumeInfo volume, long journalId, long usn, long fileReference) => true;

    /// <summary>NTFS file ID of a file, or null.</summary>
    long? FileReference(string physicalPath);

    /// <summary>Lowest processor and I/O priority for the current thread until disposed.</summary>
    IDisposable BackgroundMode();

    /// <summary>A program of its own that reads the technical data of files.</summary>
    IMeasurer CreateMeasurer();

    /// <summary>Full path of a program: the given one if it exists, otherwise a search in PATH; null if there is none.</summary>
    string? FindProgram(string given, string name);

    /// <summary>
    /// What ffprobe says about a file (<see cref="ProbeReport.Arguments"/>), with the
    /// same low rights as the player; null when it fails or does not finish in time.
    /// </summary>
    string? Probe(string ffprobe, string physicalPath, TimeSpan limit) => null;

    /// <summary>Opens a file for reading such that others may still rename, delete or write it.</summary>
    Stream OpenShared(string physicalPath);

    /// <summary>Lets ffmpeg play a file as fast as it can, without output.</summary>
    IPlayer StartPlayer(string ffmpeg, string physicalPath, int threads, bool audio, DecodeLog log);

    /// <summary>Text of a named NTFS stream, or null.</summary>
    string? ReadStream(string physicalPath, string name);

    /// <summary>Writes a named NTFS stream and keeps all dates and attributes of the file.</summary>
    void WriteStream(string physicalPath, string name, string text);

    /// <summary>Removes a named NTFS stream and keeps all dates and attributes of the file.</summary>
    void DeleteStream(string physicalPath, string name);

    /// <summary>Real place of a path that may lead through junctions or a share of this computer.</summary>
    string? RealPathOf(string path);

    /// <summary>Encrypts a secret so that only this service on this computer can read it again; begins with "dpapi:".</summary>
    string Protect(string text);

    /// <summary>The secret again. Fails for one that was encrypted on another computer.</summary>
    string Unprotect(string text);

    /// <summary>A pipe instance that ordinary users may connect to.</summary>
    NamedPipeServerStream CreatePipe();
}

/// <summary>Reads technical data of media files. A broken file can only take the helper down, not the service.</summary>
public interface IMeasurer : IDisposable
{
    /// <summary>MediaInfo's JSON for a file; throws MeasureException when the file defeats the helper.</summary>
    string Measure(string physicalPath);

    /// <summary>Bytes read so far, also during a running measurement.</summary>
    long BytesRead { get; }
}

/// <summary>A running ffmpeg.</summary>
public interface IPlayer : IDisposable
{
    bool Finished { get; }

    /// <summary>Valid once finished; waits until all output has been read.</summary>
    int ExitCode { get; }
    long BytesRead { get; }
    void Suspend();
    void Resume();
}

public sealed class MeasureException(string message) : Exception(message);

/// <summary>Counts the bytes MediaWizz itself reads, per volume, so the load check can subtract them.</summary>
public sealed class ReadMeter
{
    private readonly Dictionary<string, (long Bytes, DateTime Since)> _counts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public void Add(string volumeGuid, long bytes)
    {
        lock (_gate)
        {
            var (b, since) = _counts.GetValueOrDefault(volumeGuid, (0, DateTime.UtcNow));
            _counts[volumeGuid] = (b + bytes, since);
        }
    }

    /// <summary>Rate since the last call for this volume, then starts counting anew.</summary>
    public double TakeRate(string volumeGuid, DateTime now)
    {
        lock (_gate)
        {
            var (bytes, since) = _counts.GetValueOrDefault(volumeGuid, (0, now));
            _counts[volumeGuid] = (0, now);
            var seconds = (now - since).TotalSeconds;
            return seconds <= 0 ? 0 : bytes / seconds;
        }
    }
}
