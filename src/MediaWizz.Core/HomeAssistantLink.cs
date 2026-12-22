using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace MediaWizz;

/// <summary>
/// Keeps the connection to Home Assistant: announces the device over MQTT and
/// takes commands, or posts to a webhook. Everything happens on a task of its
/// own; a missing broker never holds up the work on the files.
/// </summary>
public sealed class HomeAssistantLink(
    Func<ServiceStatus> status,
    Func<RemoteCommand, PipeResponse> execute,
    Func<string, string> unprotect,
    Log log,
    string? host = null)
{
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(5);
    private readonly string _host = host ?? Environment.MachineName;
    private readonly Lock _gate = new();
    private readonly Channel<(string Kind, JsonObject Content)> _news =
        Channel.CreateBounded<(string, JsonObject)>(new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest });
    private HomeAssistantSettings _settings = new();
    private CancellationTokenSource _changed = new();
    private volatile string? _error;
    private volatile bool _connected;

    /// <summary>How often numbers are sent while nothing special happens.</summary>
    internal TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(60);

    public bool Connected => _connected;
    public string? Error => _error;

    public void Configure(HomeAssistantSettings settings)
    {
        lock (_gate)
        {
            if (System.Text.Json.JsonSerializer.Serialize(settings) == System.Text.Json.JsonSerializer.Serialize(_settings))
                return;
            _settings = settings;
            _changed.Cancel();
            _changed = new CancellationTokenSource();
        }
    }

    public void Problem(string path, string kind, string detail) => Send("event", HomeMessages.ProblemOf(path, kind, detail));

    public void Finished(int files, int problems) => Send("event", HomeMessages.FinishedOf(files, problems));

    public void Folder(string root, string folder) => Send("folder", HomeMessages.FolderOf(root, folder));

    /// <summary>Something visible has changed; do not wait for the next interval.</summary>
    public void Refresh() => Send("state", []);

    private void Send(string kind, JsonObject content)
    {
        lock (_gate)
        {
            if (_settings.Connection == HomeConnection.None)
                return;
        }
        _news.Writer.TryWrite((kind, content));
    }

    public async Task RunAsync(CancellationToken stop)
    {
        var wait = TimeSpan.FromSeconds(5);
        while (!stop.IsCancellationRequested)
        {
            HomeAssistantSettings settings;
            CancellationToken changed;
            lock (_gate)
            {
                settings = _settings;
                changed = _changed.Token;
            }
            using var both = CancellationTokenSource.CreateLinkedTokenSource(stop, changed);
            try
            {
                switch (settings.Connection)
                {
                    case HomeConnection.Mqtt:
                        await MqttAsync(settings, () => wait = TimeSpan.FromSeconds(5), both.Token);
                        break;
                    case HomeConnection.Webhook:
                        await WebhookAsync(settings, () => wait = TimeSpan.FromSeconds(5), both.Token);
                        break;
                    default:
                        _error = null;
                        await Task.Delay(Timeout.Infinite, both.Token);
                        break;
                }
            }
            catch (OperationCanceledException) when (both.IsCancellationRequested)
            {
                wait = TimeSpan.FromSeconds(5);
                continue;
            }
            catch (Exception e)
            {
                var text = Reason(e);
                if (_error != text)
                    log.Warn($"Home Assistant: {text}"); // once, not at every attempt
                _error = text;
            }
            finally
            {
                _connected = false;
            }
            await Task.Delay(wait, both.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, LongestWait.Ticks));
        }
    }

    internal static string Reason(Exception e)
    {
        while (e.InnerException is { } inner)
            e = inner;
        return e is OperationCanceledException or TimeoutException ? Text.Get("ha.timeout") : e.Message;
    }

    // ---- MQTT -------------------------------------------------------------

    private MqttClientOptions Options(HomeAssistantSettings settings, HomeMessages messages, bool test)
    {
        var options = new MqttClientOptionsBuilder()
            .WithTcpServer(settings.Broker, settings.Port)
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithClientId($"mediawizz-{HomeMessages.Word(_host)}{(test ? "-test" : "")}")
            .WithTimeout(TimeSpan.FromSeconds(10))
            .WithCleanSession();
        if (settings.User.Length > 0)
            options.WithCredentials(settings.User, settings.Password.Length > 0 ? unprotect(settings.Password) : "");
        if (settings.Tls)
            options.WithTlsOptions(o => o.UseTls());
        if (!test)
            options.WithWillTopic(messages.Available).WithWillPayload("offline").WithWillRetain();
        return options.Build();
    }

    private static async Task ConnectAsync(IMqttClient client, MqttClientOptions options, CancellationToken stop)
    {
        var result = await client.ConnectAsync(options, stop);
        if (result.ResultCode != MqttClientConnectResultCode.Success)
            throw new IOException(result.ResultCode is MqttClientConnectResultCode.BadUserNameOrPassword or MqttClientConnectResultCode.NotAuthorized
                ? Text.Get("ha.refused") : result.ResultCode.ToString());
    }

    /// <summary>Tries the settings once. Null when they work, otherwise what went wrong.</summary>
    public async Task<string?> TestAsync(HomeAssistantSettings settings, CancellationToken stop)
    {
        try
        {
            if (settings.Connection == HomeConnection.Webhook)
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                await PostAsync(http, settings, new JsonObject { ["event_type"] = "test" }, stop);
                return null;
            }
            using var client = new MqttClientFactory().CreateMqttClient();
            await ConnectAsync(client, Options(settings, new HomeMessages(settings, _host), test: true), stop);
            await client.DisconnectAsync(new MqttClientDisconnectOptions(), stop);
            return null;
        }
        catch (Exception e)
        {
            return Reason(e);
        }
    }

    private async Task MqttAsync(HomeAssistantSettings settings, Action connected, CancellationToken stop)
    {
        var messages = new HomeMessages(settings, _host);
        using var client = new MqttClientFactory().CreateMqttClient();
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(stop);
        client.DisconnectedAsync += _ =>
        {
            try
            {
                lost.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            return Task.CompletedTask;
        };
        async Task Publish(string topic, string text, bool retain)
        {
            var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(text)
                .WithRetainFlag(retain).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build();
            await client.PublishAsync(message, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None);
        }
        client.ApplicationMessageReceivedAsync += e =>
        {
            // A retained command would be carried out again at every connection.
            if (e.ApplicationMessage.Retain || RemoteCommand.Parse(e.ApplicationMessage.ConvertPayloadToString() ?? "") is not { } command)
                return Task.CompletedTask;
            _ = Task.Run(async () =>
            {
                try
                {
                    var response = execute(command);
                    await Publish(messages.Result, HomeMessages.ResultOf(command, response).ToJsonString(), retain: false);
                    Refresh();
                }
                catch (Exception x)
                {
                    log.Error("MQTT command", x);
                }
            }, CancellationToken.None);
            return Task.CompletedTask;
        };

        await ConnectAsync(client, Options(settings, messages, test: false), stop);
        if (settings.Commands)
            await client.SubscribeAsync(messages.Command, MqttQualityOfServiceLevel.AtLeastOnce, stop);
        log.Info($"Home Assistant: connected to {settings.Broker}:{settings.Port}, topic {messages.State}");
        connected();
        _error = null;
        _connected = true;
        try
        {
            await Publish(messages.Available, "online", retain: true);
            string? device = null, state = null;
            while (true)
            {
                var now = status();
                var description = messages.DiscoveryOf(now).ToJsonString();
                if (description != device)
                    await Publish(messages.Discovery, device = description, retain: true);
                var numbers = HomeMessages.StateOf(now).ToJsonString();
                if (numbers != state)
                    await Publish(messages.State, state = numbers, retain: true);

                await PassOnAsync((kind, content) =>
                    Publish(kind == "folder" ? messages.Folder : messages.Event, content.ToJsonString(), retain: false), lost.Token);
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new IOException(Text.Get("ha.lost"));
        }
        finally
        {
            if (client.IsConnected)
            {
                try
                {
                    await Publish(messages.Available, "offline", retain: true);
                    HomeAssistantSettings next;
                    lock (_gate)
                        next = _settings;
                    if (next.Connection != HomeConnection.Mqtt || new HomeMessages(next, _host).Discovery != messages.Discovery)
                        await Publish(messages.Discovery, "", retain: true); // switched off: the device goes away
                    await client.DisconnectAsync(new MqttClientDisconnectOptions(), CancellationToken.None);
                }
                catch (Exception e)
                {
                    log.Warn($"Home Assistant: {Reason(e)}");
                }
            }
        }
    }

    /// <summary>Hands on what happens until it is time for fresh numbers.</summary>
    private async Task PassOnAsync(Func<string, JsonObject, Task> send, CancellationToken stop)
    {
        using var round = CancellationTokenSource.CreateLinkedTokenSource(stop);
        round.CancelAfter(Interval);
        try
        {
            while (true)
            {
                var (kind, content) = await _news.Reader.ReadAsync(round.Token);
                if (kind == "state")
                    return;
                await send(kind, content);
                if (kind == "event")
                    return; // the number of problems has changed with it
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
        }
    }

    // ---- webhook ----------------------------------------------------------

    private static async Task PostAsync(HttpClient http, HomeAssistantSettings settings, JsonObject content, CancellationToken stop)
    {
        using var answer = await http.PostAsJsonAsync(settings.WebhookUrl, content, stop);
        answer.EnsureSuccessStatusCode();
    }

    private async Task WebhookAsync(HomeAssistantSettings settings, Action connected, CancellationToken stop)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        string? last = null;
        while (true)
        {
            var now = HomeMessages.StateOf(status());
            now["event_type"] = "state";
            var text = now.ToJsonString();
            if (text != last)
                await PostAsync(http, settings, now, stop);
            last = text;
            if (!_connected)
                log.Info("Home Assistant: webhook answers");
            connected();
            _error = null;
            _connected = true;
            await PassOnAsync((kind, content) => kind == "event" ? PostAsync(http, settings, content, stop) : Task.CompletedTask, stop);
        }
    }
}
