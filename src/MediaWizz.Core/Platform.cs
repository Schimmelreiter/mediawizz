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

/// <summary>One entry of a volume's change journal, already folded per file.</summary>
public sealed record Change(ChangeKind Kind, string PhysicalPath, string? OldPhysicalPath, long FileReference, bool IsDirectory);

/// <summary>
/// What the journal reported since the stored position. <paramref name="Lost"/>
/// means the journal was recreated or has overwritten entries MediaWizz has not
/// read yet, so the volume needs a full walk. <paramref name="Unresolved"/>
/// counts entries whose folder no longer exists (a deleted folder); those are
/// caught by a walk as well.
/// </summary>
public sealed record JournalBatch(long JournalId, long NextUsn, IReadOnlyList<Change> Changes, bool Lost, int Unresolved);

/// <summary>The parts of Windows MediaWizz needs. A fake implements it in the tests.</summary>
public interface IPlatform
{
    /// <summary>The roots and every junction below them, without walking into the junction targets.</summary>
    IReadOnlyList<RootLink> ResolveRoots(IEnumerable<string> roots, IReadOnlyCollection<string> excludedNames);

    /// <summary>The volumes that hold these physical paths. Unreachable ones are returned with Online = false.</summary>
    IReadOnlyList<VolumeInfo> VolumesOf(IEnumerable<string> physicalPaths);

    /// <summary>Volume of one physical path, or null.</summary>
    string? VolumeGuidOf(string physicalPath);

    /// <summary>Total processor load in percent, all programs.</summary>
    double CpuPercent();

    /// <summary>Bytes per second read from the volume by all programs.</summary>
    double ReadBytesPerSecond(VolumeInfo volume);

    JournalBatch ReadJournal(VolumeInfo volume, long? journalId, long? nextUsn);

    /// <summary>NTFS file ID of a file, or null.</summary>
    long? FileReference(string physicalPath);

    /// <summary>Lowest processor and I/O priority for the current thread until disposed.</summary>
    IDisposable BackgroundMode();

    /// <summary>A pipe instance that ordinary users may connect to.</summary>
    NamedPipeServerStream CreatePipe();
}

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
