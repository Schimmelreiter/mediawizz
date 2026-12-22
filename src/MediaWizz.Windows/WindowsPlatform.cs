using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using static MediaWizz.Windows.Native;

namespace MediaWizz.Windows;

[SupportedOSPlatform("windows")]
public sealed class WindowsPlatform : IPlatform
{
    private const int JunctionSearchDepth = 4;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _mounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Bytes, DateTime Time)> _diskReads = new(StringComparer.OrdinalIgnoreCase);
    private (long Idle, long Busy, long Own)? _cpu;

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
            if (guid is not null)
                _mounts[guid] = mount;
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
        var own = Helpers.ProcessorTime();
        _cpu = (idle, busy, own);
        if (previous is not { } p)
            return 0;
        var total = (idle - p.Idle) + (busy - p.Busy);
        return total <= 0 ? 0 : Math.Max(0, 100.0 * (busy - p.Busy - (own - p.Own)) / total);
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

    public bool ContentWrittenSince(VolumeInfo volume, long journalId, long usn, long fileReference) =>
        UsnJournal.ContentWrittenSince(volume, journalId, usn, fileReference);

    public long? FileReference(string physicalPath)
    {
        using var handle = CreateFileW(LongPath(physicalPath), FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
            return null;
        return ((long)info.FileIndexHigh << 32) | info.FileIndexLow;
    }

    public IMeasurer CreateMeasurer() => new MeasureClient(Path.Combine(AppContext.BaseDirectory, "MediaWizz.exe"));

    public string? FindProgram(string given, string name)
    {
        if (given.Length > 0)
            return File.Exists(given) ? Path.GetFullPath(given) : null;
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Prepend(AppContext.BaseDirectory)
            .Select(f => Path.Combine(f.Trim('"'), name))
            .FirstOrDefault(File.Exists);
    }

    public Stream OpenShared(string physicalPath) =>
        new FileStream(physicalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);

    public IPlayer StartPlayer(string ffmpeg, string physicalPath, int threads, bool audio, DecodeLog log) =>
        new Player(ffmpeg, physicalPath, threads, audio, log);

    public string? Probe(string ffprobe, string physicalPath, TimeSpan limit)
    {
        var text = new StringBuilder();
        try
        {
            using var probe = new Player(ffprobe, ProbeReport.Arguments + " -i fd:", physicalPath, line => text.Append(line), _ => { });
            var end = DateTime.UtcNow + limit;
            while (!probe.Finished)
            {
                if (DateTime.UtcNow > end)
                    return null;
                Thread.Sleep(20);
            }
            return probe.ExitCode == 0 && text.Length > 0 ? text.ToString() : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            return null;
        }
    }

    public string? ReadStream(string physicalPath, string name)
    {
        using var handle = CreateFileW(LongPath(physicalPath) + ":" + name, GENERIC_READ, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            return null;
        using var stream = new FileStream(handle, FileAccess.Read, 1);
        var buffer = new byte[4096];
        var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return System.Text.Encoding.UTF8.GetString(buffer, 0, length).TrimStart('\ufeff');
    }

    public void WriteStream(string physicalPath, string name, string text) => ChangeStream(physicalPath, name, text);

    public void DeleteStream(string physicalPath, string name) => ChangeStream(physicalPath, name, null);

    private static void ChangeStream(string physicalPath, string name, string? text)
    {
        var path = LongPath(physicalPath);
        using var file = CreateFileW(path, FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        var size = Marshal.SizeOf<FILE_BASIC_INFO>();
        if (file.IsInvalid || !GetFileInformationByHandleEx(file, 0, out var before, size))
            throw new System.ComponentModel.Win32Exception();
        var readOnly = (before.FileAttributes & 1) != 0;
        if (readOnly)
        {
            var writable = new FILE_BASIC_INFO { FileAttributes = before.FileAttributes & ~1u };
            if (writable.FileAttributes == 0)
                writable.FileAttributes = 0x80; // "normal"; 0 would mean no change
            SetFileInformationByHandle(file, 0, ref writable, size);
        }
        try
        {
            if (text is null)
            {
                const int notFound = 2;
                if (!DeleteFileW(path + ":" + name) && Marshal.GetLastWin32Error() is not notFound and var error)
                    throw new System.ComponentModel.Win32Exception(error);
                return;
            }
            using var handle = CreateFileW(path + ":" + name, GENERIC_WRITE, FILE_SHARE_ALL, IntPtr.Zero, CREATE_ALWAYS, 0, IntPtr.Zero);
            if (handle.IsInvalid)
                throw new System.ComponentModel.Win32Exception();
            // -1: what is written through this handle leaves the dates of the file alone. Otherwise the
            // file looks edited to anyone who looks before the dates are put back, also to MediaWizz itself.
            var keep = new FILE_BASIC_INFO { CreationTime = -1, LastAccessTime = -1, LastWriteTime = -1, ChangeTime = -1 };
            SetFileInformationByHandle(handle, 0, ref keep, size);
            using var stream = new FileStream(handle, FileAccess.Write, 1);
            stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
        }
        finally
        {
            SetFileInformationByHandle(file, 0, ref before, size); // all four dates and the attributes
        }
    }

    public string? RealPathOf(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = LocalPathOfShare(path) ?? path;
        using var handle = CreateFileW(LongPath(path), FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        return handle.IsInvalid ? null : RealPath(handle, guid => _mounts.GetValueOrDefault(guid));
    }

    /// <summary>\\this-computer\share\x as a local path, if the share exists here.</summary>
    private static string? LocalPathOfShare(string path)
    {
        var parts = path.TrimStart('\\').Split('\\', 3);
        if (parts.Length < 2 || !parts[0].Split('.')[0].Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            return null;
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\LanmanServer\Shares");
        var place = (key?.GetValue(parts[1]) as string[])?.FirstOrDefault(v => v.StartsWith("Path=", StringComparison.OrdinalIgnoreCase))?[5..];
        return place is null ? null : parts.Length == 3 ? Path.Combine(place, parts[2]) : place;
    }

    public IDisposable BackgroundMode() => new Background();

    // Bound to the account of the service, so that other users of this computer cannot read it either.
    public string Protect(string text) =>
        HomeAssistantSettings.Encrypted + Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(
            System.Text.Encoding.UTF8.GetBytes(text), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));

    public string Unprotect(string text) =>
        !text.StartsWith(HomeAssistantSettings.Encrypted, StringComparison.Ordinal) ? text
            : System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                Convert.FromBase64String(text[HomeAssistantSettings.Encrypted.Length..]), null,
                System.Security.Cryptography.DataProtectionScope.CurrentUser));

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
