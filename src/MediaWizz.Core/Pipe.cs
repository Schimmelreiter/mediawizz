using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MediaWizz;

/// <summary>A request from the tray or the command line to the service.</summary>
public sealed record PipeRequest(string Command, Settings? Settings = null, string? Path = null,
    IReadOnlyList<string>? Paths = null, IReadOnlyList<string>? Add = null, IReadOnlyList<string>? Remove = null, bool New = false);

/// <summary>Something the tray should tell the user once.</summary>
public sealed record Notice(long Id, string Text, bool IsProblem);

public sealed record VolumeStatus(string Name, string Mount, bool MayWork, string Reason, string Text,
    string Short = "", string? Id = null);

public sealed record ServiceStatus(
    string Version,
    string State,
    string StateText,
    bool UserPaused,
    long Files,
    long Waiting,
    string DataDirectory,
    string SettingsFile,
    IReadOnlyList<VolumeStatus> Volumes,
    IReadOnlyList<string> RecentEvents,
    long ToCheck,
    long BytesToCheck,
    long Problems,
    string? Hint,
    IReadOnlyList<Notice> Notices,
    string? HomeAssistant = null,
    // Watched, but without a single file: not worth a line anywhere.
    IReadOnlyList<VolumeStatus>? Unused = null);

public sealed record PipeResponse(bool Ok, string? Error = null, ServiceStatus? Status = null, Settings? Settings = null,
    int Count = 0, IReadOnlyList<Problem>? Problems = null,
    IReadOnlyList<TaggedFile>? Files = null, IReadOnlyList<TagCount>? TagCounts = null,
    IReadOnlyList<string>? Outside = null, IReadOnlyList<string>? Words = null);

/// <summary>
/// One JSON line in, one JSON line out, over the named pipe "MediaWizz".
/// The service is the only writer of settings, database and sidecar files;
/// tray and command line only ask it.
/// </summary>
public static class Pipe
{
    public const string Name = "MediaWizz";
    public const int MaxLine = 1024 * 1024;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<PipeResponse?> AskAsync(PipeRequest request, TimeSpan timeout, string name = Name)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(cts.Token);
            await WriteLineAsync(pipe, JsonSerializer.Serialize(request, Json), cts.Token);
            var line = await ReadLineAsync(pipe, cts.Token);
            return line is null ? null : JsonSerializer.Deserialize<PipeResponse>(line, Json);
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Serves requests until cancelled. <paramref name="create"/> makes each pipe instance (with its access rules).</summary>
    public static async Task ServeAsync(
        Func<NamedPipeServerStream> create,
        Func<PipeRequest, Task<PipeResponse>> handle,
        Action<Exception> log,
        CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = create();
                await pipe.WaitForConnectionAsync(stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                log(e);
                await Task.Delay(1000, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }
            _ = Task.Run(async () =>
            {
                await using (pipe)
                {
                    try
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        cts.CancelAfter(TimeSpan.FromSeconds(30));
                        var line = await ReadLineAsync(pipe, cts.Token);
                        if (line is null)
                            return;
                        cts.CancelAfter(Timeout.InfiniteTimeSpan); // some requests, like taking over tags, need their time
                        PipeResponse response;
                        try
                        {
                            var request = JsonSerializer.Deserialize<PipeRequest>(line, Json)
                                          ?? throw new InvalidDataException("empty request");
                            response = await handle(request);
                        }
                        catch (Exception e) when (e is JsonException or InvalidDataException)
                        {
                            response = new PipeResponse(false, e.Message);
                        }
                        cts.CancelAfter(TimeSpan.FromSeconds(30));
                        await WriteLineAsync(pipe, JsonSerializer.Serialize(response, Json), cts.Token);
                    }
                    catch (IOException)
                    {
                        // The other side has gone, e.g. it did not wait for the answer.
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        log(e);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }, CancellationToken.None);
        }
    }

    private static async Task WriteLineAsync(Stream stream, string line, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await stream.WriteAsync(bytes, token);
        await stream.FlushAsync(token);
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken token)
    {
        var buffer = new MemoryStream();
        var one = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(one, token);
            if (read == 0)
                return buffer.Length == 0 ? null : Encoding.UTF8.GetString(buffer.ToArray());
            var newline = Array.IndexOf(one, (byte)'\n', 0, read);
            buffer.Write(one, 0, newline >= 0 ? newline : read);
            if (newline >= 0)
                return Encoding.UTF8.GetString(buffer.ToArray());
            if (buffer.Length > MaxLine)
                throw new InvalidDataException("request too long");
        }
    }
}
