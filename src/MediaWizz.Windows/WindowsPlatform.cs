using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using static MediaWizz.Windows.Native;

namespace MediaWizz.Windows;

[SupportedOSPlatform("windows")]
public sealed class WindowsPlatform : IPlatform
{
    private const int JunctionSearchDepth = 4;
    private readonly Dictionary<string, (long Bytes, DateTime Time)> _diskReads = new(StringComparer.OrdinalIgnoreCase);
    private (long Idle, long Busy)? _cpu;

    /// <summary>Data folder stored by "mwz install --data".</summary>
    public static string? RegistryDataDirectory()
    {
        using var key = Registry.LocalMachine.OpenSubKey(DataLocation.RegistryKey);
        return key?.GetValue(DataLocation.RegistryValue) as string;
    }

    public IReadOnlyList<RootLink> ResolveRoots(IEnumerable<string> roots, IReadOnlyCollection<string> excludedNames)
    {
        var excluded = new HashSet<string>(excludedNames, StringComparer.OrdinalIgnoreCase);
        var links = new List<RootLink>();
        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
                continue;
            links.Add(new RootLink(root, Target(root) ?? root));
            Search(root, 0);
        }
        return links;

        // Junctions below a root, without entering them: their targets are the
        // RAID enclosures, which this search must not wake up.
        void Search(string folder, int depth)
        {
            if (depth >= JunctionSearchDepth)
                return;
            IEnumerable<DirectoryInfo> children;
            try
            {
                children = new DirectoryInfo(folder).EnumerateDirectories("*", new EnumerationOptions
                {
                    AttributesToSkip = 0,
                    IgnoreInaccessible = true,
                }).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return;
            }
            foreach (var child in children)
            {
                if (excluded.Contains(child.Name))
                    continue;
                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    if (Target(child.FullName) is { } target)
                        links.Add(new RootLink(child.FullName, target));
                }
                else
                {
                    Search(child.FullName, depth + 1);
                }
            }
        }
    }

    private static string? Target(string path)
    {
        try
        {
            if (!new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
                return null;
            var link = new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: false)?.FullName;
            using var handle = CreateFileW(path, FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            // The enclosure may be off; then the junction's own target has to do.
            return handle.IsInvalid
                ? link
                : RealPath(handle, _ => Call(b => GetVolumePathNameW(link ?? path, b, b.Length))) ?? link;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public IReadOnlyList<VolumeInfo> VolumesOf(IEnumerable<string> physicalPaths)
    {
        var result = new Dictionary<string, VolumeInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in physicalPaths)
        {
            var mount = Call(b => GetVolumePathNameW(path, b, b.Length));
            if (mount is null)
                continue;
            var guid = Call(b => GetVolumeNameForVolumeMountPointW(mount, b, b.Length));
            var online = guid is not null && Directory.Exists(path);
            var label = online ? Call(b => GetVolumeInformationW(mount, b, b.Length, out _, out _, out _, null, 0)) : null;
            var key = guid ?? "offline:" + mount;
            if (!result.TryGetValue(key, out var known) || (!known.Online && online))
                result[key] = new VolumeInfo(key, mount, string.IsNullOrEmpty(label) ? mount.TrimEnd('\\') : label, online);
        }
        return result.Values.ToList();
    }

    public string? VolumeGuidOf(string physicalPath)
    {
        var mount = Call(b => GetVolumePathNameW(physicalPath, b, b.Length));
        return mount is null ? null : Call(b => GetVolumeNameForVolumeMountPointW(mount, b, b.Length)) ?? "offline:" + mount;
    }

    public double CpuPercent()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return 0;
        var busy = kernel + user - idle; // kernel time includes idle time
        var previous = _cpu;
        _cpu = (idle, busy);
        if (previous is not { } p)
            return 0;
        var total = (idle - p.Idle) + (busy - p.Busy);
        return total <= 0 ? 0 : 100.0 * (busy - p.Busy) / total;
    }

    /// <summary>Read rate of the volume from the disk performance counters (all programs).</summary>
    public double ReadBytesPerSecond(VolumeInfo volume)
    {
        if (!volume.Online)
            return 0;
        using var handle = CreateFileW(volume.Guid.TrimEnd('\\'), 0, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            return 0;
        var size = Marshal.SizeOf<DISK_PERFORMANCE>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!DeviceIoControl(handle, IOCTL_DISK_PERFORMANCE, IntPtr.Zero, 0, buffer, size, out _, IntPtr.Zero))
                return 0;
            var bytes = Marshal.PtrToStructure<DISK_PERFORMANCE>(buffer).BytesRead;
            var now = DateTime.UtcNow;
            var rate = 0.0;
            if (_diskReads.TryGetValue(volume.Guid, out var before) && bytes >= before.Bytes)
            {
                var seconds = (now - before.Time).TotalSeconds;
                rate = seconds > 0 ? (bytes - before.Bytes) / seconds : 0;
            }
            _diskReads[volume.Guid] = (bytes, now);
            return rate;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public JournalBatch ReadJournal(VolumeInfo volume, long? journalId, long? nextUsn) =>
        UsnJournal.Read(volume, journalId, nextUsn);

    public long? FileReference(string physicalPath)
    {
        using var handle = CreateFileW(LongPath(physicalPath), FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
            return null;
        return ((long)info.FileIndexHigh << 32) | info.FileIndexLow;
    }

    public IMeasurer CreateMeasurer() => new MeasureClient(Path.Combine(AppContext.BaseDirectory, "MediaWizz.exe"));

    public IDisposable BackgroundMode() => new Background();

    private sealed class Background : IDisposable
    {
        private readonly bool _active = SetThreadPriority(GetCurrentThread(), THREAD_MODE_BACKGROUND_BEGIN);

        public void Dispose()
        {
            if (_active)
                SetThreadPriority(GetCurrentThread(), THREAD_MODE_BACKGROUND_END);
        }
    }

    /// <summary>The service runs as LocalSystem; signed-in users may talk to it.</summary>
    public NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        // Signed-in users, also over SSH, so that "mwz status" works in a remote shell.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(Pipe.Name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }
}
