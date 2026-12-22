using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using static MediaWizz.Windows.Native;

namespace MediaWizz.Windows;

/// <summary>
/// Service side of the helper: hands it one path at a time and restarts it when
/// a file crashes or hangs it.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class MeasureClient(string program) : IMeasurer
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);
    private readonly Lock _gate = new();
    private Process? _process;
    private long _finished;
    private bool _disposed;

    public long BytesRead
    {
        get
        {
            lock (_gate)
                return _finished + Reads(_process);
        }
    }

    public string Measure(string physicalPath)
    {
        Process process;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            process = _process ??= Start();
        }
        try
        {
            process.StandardInput.WriteLine(JsonSerializer.Serialize(LongPath(physicalPath)));
            process.StandardInput.Flush();
            var answer = process.StandardOutput.ReadLineAsync();
            if (!answer.Wait(Timeout))
            {
                End();
                throw new MeasureException("no result within the time limit");
            }
            if (answer.Result is { } line)
                return line;
        }
        catch (Exception e) when (e is IOException or AggregateException or InvalidOperationException)
        {
        }
        End();
        throw new MeasureException("the file crashes the measuring program");
    }

    private Process Start()
    {
        var info = new ProcessStartInfo(program, "measure")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        var process = Process.Start(info) ?? throw new InvalidOperationException(program);
        Helpers.Adopt(process.Handle);
        return process;
    }

    private static long Reads(Process? process)
    {
        try
        {
            return process is not null && GetProcessIoCounters(process.Handle, out var c) ? (long)c.ReadBytes : 0;
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    }

    private void End()
    {
        lock (_gate)
        {
            if (_process is null)
                return;
            try { _process.Kill(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            _finished += Reads(_process);
            _process.Dispose();
            _process = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
        End();
    }
}

/// <summary>The helper itself: a path (JSON string) per line in, MediaInfo's JSON on one line out, until the input ends.</summary>
[SupportedOSPlatform("windows")]
public static class MeasureServer
{
    private const string Library = "libmediainfo";

    [DllImport(Library)]
    private static extern IntPtr MediaInfo_New();

    [DllImport(Library)]
    private static extern void MediaInfo_Delete(IntPtr handle);

    [DllImport(Library, CharSet = CharSet.Unicode)]
    private static extern nuint MediaInfo_Open(IntPtr handle, string file);

    [DllImport(Library)]
    private static extern void MediaInfo_Close(IntPtr handle);

    [DllImport(Library, CharSet = CharSet.Unicode)]
    private static extern IntPtr MediaInfo_Option(IntPtr handle, string option, string value);

    [DllImport(Library, CharSet = CharSet.Unicode)]
    private static extern IntPtr MediaInfo_Inform(IntPtr handle, nuint reserved);

    public static int Run()
    {
        SetPriorityClass(GetCurrentProcess(), IDLE_PRIORITY_CLASS);
        SetPriorityClass(GetCurrentProcess(), PROCESS_MODE_BACKGROUND_BEGIN);
        var utf8 = new UTF8Encoding(false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };
        while (input.ReadLine() is { } line)
        {
            var path = JsonSerializer.Deserialize<string>(line) ?? "";
            var handle = MediaInfo_New();
            try
            {
                MediaInfo_Option(handle, "Output", "JSON");
                var text = MediaInfo_Open(handle, path) == 0 ? null : Marshal.PtrToStringUni(MediaInfo_Inform(handle, 0));
                output.WriteLine(OneLine(text));
            }
            finally
            {
                MediaInfo_Close(handle);
                MediaInfo_Delete(handle);
            }
        }
        return 0;
    }

    /// <summary>JSON texts hold no raw line breaks, so those between the fields can go.</summary>
    private static string OneLine(string? json) =>
        string.IsNullOrWhiteSpace(json) ? "{}" : json.Replace("\r", " ").Replace("\n", " ");
}
