using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace MediaWizz.App;

/// <summary>
/// Explorer starts the program once for every selected file. The first one
/// collects the paths of the others, so that one window opens for all.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Gather
{
    private static readonly TimeSpan Calm = TimeSpan.FromMilliseconds(900);

    /// <summary>All selected paths, or null when another process takes care of this one.</summary>
    public static IReadOnlyList<string>? Paths(string path)
    {
        var name = $"MediaWizzTags-{WindowsIdentity.GetCurrent().User}-{System.Diagnostics.Process.GetCurrentProcess().SessionId}";
        for (var attempt = 0; attempt < 20; attempt++)
        {
            using var first = new Mutex(false, @"Local\" + name);
            bool mine;
            try
            {
                mine = first.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                mine = true;
            }
            if (mine)
            {
                try
                {
                    return Listen(name, path);
                }
                finally
                {
                    first.ReleaseMutex();
                }
            }
            try
            {
                using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
                pipe.Connect(500);
                using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                writer.WriteLine(path);
                if (pipe.ReadByte() == 1)
                    return null;
            }
            catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
            {
                // The other one has just stopped collecting, or serves someone else at the moment.
            }
        }
        return [path];
    }

    private static List<string> Listen(string name, string path)
    {
        var all = new List<string> { path };
        while (true)
        {
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            using var quiet = new CancellationTokenSource(Calm);
            try
            {
                pipe.WaitForConnectionAsync(quiet.Token).GetAwaiter().GetResult();
                using var reader = new StreamReader(pipe, leaveOpen: true);
                using var slow = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                if (reader.ReadLineAsync(slow.Token).AsTask().GetAwaiter().GetResult() is { Length: > 0 } other)
                {
                    all.Add(other);
                    pipe.WriteByte(1);
                    pipe.WaitForPipeDrain();
                }
            }
            catch (OperationCanceledException) when (quiet.IsCancellationRequested && !pipe.IsConnected)
            {
                return all.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                // That one tries again.
            }
        }
    }
}
