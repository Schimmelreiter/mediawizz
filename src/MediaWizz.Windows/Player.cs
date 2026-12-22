using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static MediaWizz.Windows.Native;

namespace MediaWizz.Windows;

/// <summary>
/// ffmpeg playing a file into nothing. It gets the file as an open handle
/// (standard input) instead of a name: that handle allows others to rename and
/// delete the file meanwhile, and unusual names and long paths do not matter.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class Player : IPlayer
{
    private readonly SafeProcessHandle _process;
    private readonly Task _output;
    private readonly Lock _gate = new();
    private bool _disposed;
    private bool _suspended;
    private long _read;

    public Player(string ffmpeg, string file, int threads, bool audio, DecodeLog log)
        : this(ffmpeg, $"-hide_banner -nostdin -v error -threads {threads} -i fd: "
            + $"-map 0:V? {(audio ? "-map 0:a? " : "")}-max_error_rate 1 -fps_mode passthrough -progress pipe:1 -stats_period 0.1 -f null -",
            file, log.Progress, log.Message)
    {
    }

    /// <summary>Any program of the ffmpeg family, with the file as its standard input and the rights of nobody.</summary>
    public Player(string ffmpeg, string arguments, string file, Action<string> output, Action<string> messages)
    {
        var inherit = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = 1 };
        var attributes = Marshal.AllocHGlobal(inherit.nLength);
        SafeFileHandle? input = null, outRead = null, outWrite = null, errRead = null, errWrite = null;
        var list = IntPtr.Zero;
        var handles = IntPtr.Zero;
        // Empty, not null: another account may not use the desktop of the service, so Windows makes one for it.
        var desktop = Marshal.StringToHGlobalUni("");
        try
        {
            Marshal.StructureToPtr(inherit, attributes, false);
            input = CreateFileW(LongPath(file), GENERIC_READ, FILE_SHARE_ALL, attributes, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, IntPtr.Zero);
            if (input.IsInvalid)
                throw new Win32Exception();
            if (!CreatePipe(out outRead, out outWrite, attributes, 0) || !CreatePipe(out errRead, out errWrite, attributes, 0)
                || !SetHandleInformation(outRead, 1, 0) || !SetHandleInformation(errRead, 1, 0))
                throw new Win32Exception();

            // Only these three handles are inherited, not those of a player on another volume.
            nint size = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            list = Marshal.AllocHGlobal(size);
            handles = Marshal.AllocHGlobal(3 * IntPtr.Size);
            Marshal.WriteIntPtr(handles, 0, input.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size, outWrite.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, 2 * IntPtr.Size, errWrite.DangerousGetHandle());
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size)
                || !UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles, 3 * IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();

            var startup = new STARTUPINFOEX
            {
                cb = Marshal.SizeOf<STARTUPINFOEX>(),
                dwFlags = STARTF_USESTDHANDLES,
                hStdInput = input.DangerousGetHandle(),
                hStdOutput = outWrite.DangerousGetHandle(),
                hStdError = errWrite.DangerousGetHandle(),
                lpAttributeList = list,
                lpDesktop = LowRights.Token is null ? IntPtr.Zero : desktop,
            };
            var command = new StringBuilder($"\"{ffmpeg}\" {arguments}");
            const uint flags = EXTENDED_STARTUPINFO_PRESENT | CREATE_NO_WINDOW | CREATE_SUSPENDED | BELOW_NORMAL_PRIORITY_CLASS;
            PROCESS_INFORMATION info;
            var token = LowRights.Token;
            var folder = Path.GetDirectoryName(ffmpeg);
            var started = token is null
                ? CreateProcessW(ffmpeg, command, IntPtr.Zero, IntPtr.Zero, true, flags, IntPtr.Zero, folder, ref startup, out info)
                : CreateProcessAsUserW(token, ffmpeg, command, IntPtr.Zero, IntPtr.Zero, true, flags, IntPtr.Zero, folder, ref startup, out info);
            if (!started)
                throw new Win32Exception();
            _process = new SafeProcessHandle(info.hProcess, true);
            Helpers.Adopt(info.hProcess);
            // Below everything the user runs, but not "idle": Windows confines idle programs to the
            // efficiency cores, where a large collection would take months.
            var full = new PROCESS_POWER_THROTTLING_STATE { Version = 1, ControlMask = 1, StateMask = 0 };
            SetProcessInformation(info.hProcess, ProcessPowerThrottling, ref full, Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
            var veryLow = 0;
            NtSetInformationProcess(info.hProcess, ProcessIoPriority, ref veryLow, sizeof(int));
            ResumeThread(info.hThread);
            CloseHandle(info.hThread);
            _output = Task.WhenAll(Read(outRead, output), Read(errRead, messages));
            outRead = errRead = null; // now owned by the readers
        }
        finally
        {
            input?.Dispose();
            outWrite?.Dispose();
            errWrite?.Dispose();
            outRead?.Dispose();
            errRead?.Dispose();
            if (list != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(list);
                Marshal.FreeHGlobal(list);
            }
            Marshal.FreeHGlobal(desktop);
            Marshal.FreeHGlobal(handles);
            Marshal.FreeHGlobal(attributes);
        }
    }

    private static Task Read(SafeFileHandle handle, Action<string> line) => Task.Factory.StartNew(() =>
    {
        using var reader = new StreamReader(new FileStream(handle, FileAccess.Read, 4096), new UTF8Encoding(false));
        while (reader.ReadLine() is { } text)
            line(text);
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public bool Finished => WaitForSingleObject(_process, 0) == 0;

    public int ExitCode
    {
        get
        {
            _output.Wait(TimeSpan.FromSeconds(30));
            return GetExitCodeProcess(_process, out var code) ? code : -1;
        }
    }

    public long BytesRead
    {
        get
        {
            lock (_gate)
            {
                if (!_disposed && GetProcessIoCounters(_process.DangerousGetHandle(), out var c))
                    _read = (long)c.ReadBytes;
                return _read;
            }
        }
    }

    public void Suspend()
    {
        lock (_gate)
        {
            if (!_disposed && !_suspended)
                _suspended = NtSuspendProcess(_process.DangerousGetHandle()) == 0;
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (!_disposed && _suspended)
            {
                NtResumeProcess(_process.DangerousGetHandle());
                _suspended = false;
            }
        }
    }

    public void Dispose()
    {
        _ = BytesRead;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (!Finished)
                TerminateProcess(_process.DangerousGetHandle(), 1);
        }
        _output.Wait(TimeSpan.FromSeconds(5));
        _process.Dispose();
    }
}

/// <summary>
/// All helper programs belong to one job: they end with the service whatever
/// happens to it, and Windows adds up the processor time they use.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Helpers
{
    private static readonly IntPtr Job = Create();

    private static IntPtr Create()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
        return job;
    }

    public static void Adopt(IntPtr process) => AssignProcessToJobObject(Job, process);

    /// <summary>Processor time of this program and all its helpers, past and present, in 100 ns.</summary>
    public static long ProcessorTime()
    {
        long own;
        using (var self = Process.GetCurrentProcess()) // asked every few seconds: a handle each time otherwise
            own = self.TotalProcessorTime.Ticks;
        return QueryInformationJobObject(Job, JobObjectBasicAccountingInformation, out var info,
            Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(), IntPtr.Zero)
            ? own + info.TotalUserTime + info.TotalKernelTime
            : own;
    }
}
