using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json.Nodes;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;

namespace MediaWizz.Tests;

/// <summary>A platform of which only the encryption exists.</summary>
public class SecretsOnly : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
    {
        nameof(IPlatform.Protect) => HomeAssistantSettings.Encrypted + new string(((string)args![0]!).Reverse().ToArray()),
        nameof(IPlatform.Unprotect) => new string(((string)args![0]!)[HomeAssistantSettings.Encrypted.Length..].Reverse().ToArray()),
        nameof(IPlatform.FindProgram) => null,
        _ => throw new NotSupportedException(method.Name),
    };

    public static IPlatform New() => Create<IPlatform, SecretsOnly>();
}

public sealed class HomeAssistantTests : IDisposable
{
    private const string Root = @"E:\Media\Videos";
    private readonly string _folder = Directory.CreateTempSubdirectory("mediawizz").FullName;
    private readonly Log _log;

    public HomeAssistantTests()
    {
        _log = new Log(Path.Combine(_folder, "logs"));
        Text.Use("en");
    }

    public void Dispose()
    {
        Text.Use(null);
        Directory.Delete(_folder, true);
    }

    private static ServiceStatus Status(long problems = 3) => new("1.2.3", "running", "Working", false, 100, 10, "", "",
        [new("Films", @"F:\", true, "None", "checking (Secret title.avi)", "checking", @"\\?\Volume{12-ab}\")], [], 50, 2_500_000_000_000, problems, null, []);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition());
    }

    [Fact]
    public void A_volume_without_files_gets_no_entity()
    {
        // The watched folder lies there, with nothing but junctions to the other volumes.
        var status = Status() with { Unused = [new("Data", @"E:\", true, "None", "ready", "ready", @"\\?\Volume{34-cd}\")] };
        var messages = new HomeMessages(new HomeAssistantSettings(), "Media-PC");
        var parts = messages.DiscoveryOf(status)["components"]!.AsObject();
        // Only the platform: that is how an entity announced earlier is taken away.
        Assert.Equal("""{"platform":"sensor"}""", parts["volume_34_cd"]!.ToJsonString());
        Assert.NotNull(parts["volume_12_ab"]!["unique_id"]);
        var volumes = HomeMessages.StateOf(status)["volumes"]!.AsObject();
        Assert.Equal(["volume_12_ab"], volumes.Select(v => v.Key));
    }

    [Fact]
    public void State_holds_numbers_but_no_file_names()
    {
        var json = HomeMessages.StateOf(Status());
        Assert.Equal(2.5, (double)json["to_check_tb"]!);
        Assert.Equal("checking", (string)json["volumes"]!["volume_12_ab"]!);
        Assert.DoesNotContain("Secret", json.ToJsonString());
    }

    [Fact]
    public void Discovery_describes_every_entity()
    {
        var messages = new HomeMessages(new HomeAssistantSettings(), "Media-PC");
        Assert.Equal("homeassistant/device/mediawizz_media_pc/config", messages.Discovery);
        var parts = messages.DiscoveryOf(Status())["components"]!.AsObject();
        Assert.All(parts, p => Assert.NotNull(p.Value!["unique_id"]));
        Assert.Equal("sensor.mediawizz_volume_films", (string)parts["volume_12_ab"]!["default_entity_id"]!);
        Assert.Equal("mediawizz/media_pc/command", (string)parts["paused"]!["command_topic"]!);

        var deaf = new HomeMessages(new HomeAssistantSettings { Commands = false }, "Media-PC").DiscoveryOf(Status());
        Assert.Equal("""{"platform":"switch"}""", deaf["components"]!["paused"]!.ToJsonString());
    }

    [Theory]
    [InlineData("pause", "pause", null, null)]
    [InlineData("""{"command":"check","path":"Drama/One","id":7}""", "check", "Drama/One", "7")]
    public void Commands_are_words_or_json(string text, string command, string? path, string? id) =>
        Assert.Equal(new RemoteCommand(command, path, id), RemoteCommand.Parse(text));

    [Theory]
    [InlineData("")]
    [InlineData("{broken")]
    [InlineData("{}")]
    [InlineData("""{"command":{"a":1}}""")]
    [InlineData("""{"command":"check","path":["a"]}""")]
    public void Broken_commands_are_ignored(string text) => Assert.Null(RemoteCommand.Parse(text));

    private Engine EngineWith(Database db)
    {
        var engine = new Engine(SecretsOnly.New(), _folder, _log);
        var paths = new LibraryPaths(["Private"]);
        paths.Add(Root, @"F:\Videos");
        engine.Attach(db, new Settings
        {
            Roots = [Root],
            Exclude = ["Private"],
            HomeAssistant = new() { Broker = "broker", User = "me", Password = "dpapi:terces" },
        });
        engine.AttachPaths(paths);
        return engine;
    }

    [Fact]
    public void Remote_checks_stay_inside_the_collection()
    {
        using var db = new Database(Path.Combine(_folder, "test.db"));
        var volume = db.UpsertVolume("v", "Films", @"F:\", true);
        db.RecordSeen(Root + @"\Drama\One\a.avi", volume, 1, 10, 10);
        db.RecordSeen(Root + @"\Private\Two\b.avi", volume, 2, 10, 10);
        var engine = EngineWith(db);
        PipeResponse Check(string? path) => engine.Execute(new RemoteCommand("check", path, null));

        Assert.Equal(1, Check("Drama/One").Count);
        Assert.Equal(1, Check(Root + @"\Drama").Count);
        Assert.False(Check("Drama/Nothing").Ok);
        Assert.False(Check("Private/Two").Ok);
        Assert.False(Check("Drama/../Private/Two").Ok);
        Assert.False(Check(@"\\elsewhere\share\Drama").Ok);
        Assert.False(Check(@"C:\Windows").Ok);
        Assert.False(Check("").Ok);
        Assert.False(Check(null).Ok);
        Assert.False(engine.Execute(new RemoteCommand("settings.save", null, null)).Ok);

        Assert.True(engine.Execute(new RemoteCommand("pause", null, null)).Ok);
        Assert.True(engine.Status().UserPaused);
        Assert.Equal("paused by hand", Text.Get("held.User"));
    }

    [Fact]
    public void The_password_is_encrypted_hidden_and_bound_to_its_broker()
    {
        using var db = new Database(Path.Combine(_folder, "test.db"));
        var engine = EngineWith(db);
        HomeAssistantSettings Saved(string broker, string password)
        {
            var s = new HomeAssistantSettings { Broker = broker, User = "me", Password = password };
            engine.KeepPassword(s);
            return s;
        }
        Assert.Equal("dpapi:terces", Saved("Broker", HomeAssistantSettings.Hidden).Password);
        Assert.Equal("", Saved("other", HomeAssistantSettings.Hidden).Password);
        Assert.Equal("dpapi:wen", Saved("other", "new").Password);
        Assert.Equal("", Saved("broker", "").Password);

        var settings = new Settings { HomeAssistant = new() { Password = "dpapi:terces" } };
        Assert.Equal(HomeAssistantSettings.Hidden, settings.WithoutSecrets().HomeAssistant.Password);
        Assert.Equal("dpapi:terces", settings.HomeAssistant.Password);
    }

    [Fact]
    public void Settings_survive_the_file_and_are_validated()
    {
        var s = Settings.Parse(new Settings { HomeAssistant = new() { Connection = HomeConnection.Mqtt, Broker = " mqtt.local ", Topic = "/media/" } }.ToYaml());
        Assert.Equal((HomeConnection.Mqtt, "mqtt.local", "media"), (s.HomeAssistant.Connection, s.HomeAssistant.Broker, s.HomeAssistant.Topic));
        Assert.Empty(s.Normalise());
        s.HomeAssistant.Broker = "";
        s.HomeAssistant.Topic = "a/#";
        Assert.Equal(2, s.Normalise().Count);
        s.HomeAssistant = new() { Connection = HomeConnection.Webhook, WebhookUrl = "file:///etc" };
        Assert.Single(s.Normalise());
        Assert.Empty(Settings.Parse("language: de").Normalise()); // files from before
    }

    [Fact]
    public async Task Mqtt_announces_reports_and_obeys()
    {
        var port = FreePort();
        using var server = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder().WithDefaultEndpoint()
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointBoundIPV6Address(IPAddress.None).WithDefaultEndpointPort(port).Build());
        server.ValidatingConnectionAsync += e =>
        {
            if (e.ClientId.StartsWith("mediawizz") && (e.UserName, e.Password) != ("me", "secret"))
                e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
            return Task.CompletedTask;
        };
        await server.StartAsync();
        var seen = new ConcurrentDictionary<string, string>();
        using var home = new MqttClientFactory().CreateMqttClient();
        home.ApplicationMessageReceivedAsync += e =>
        {
            seen[e.ApplicationMessage.Topic] = e.ApplicationMessage.ConvertPayloadToString() ?? "";
            return Task.CompletedTask;
        };
        await home.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithClientId("home").Build());
        await home.SubscribeAsync("#");
        // Retained by mistake: must not be carried out when MediaWizz connects.
        await home.PublishStringAsync("mediawizz/media_pc/command", "pause", MqttQualityOfServiceLevel.AtLeastOnce, retain: true);

        var settings = new HomeAssistantSettings { Connection = HomeConnection.Mqtt, Broker = "127.0.0.1", Port = port, User = "me", Password = "secret" };
        var commands = new ConcurrentQueue<RemoteCommand>();
        var link = new HomeAssistantLink(() => Status(), c =>
        {
            commands.Enqueue(c);
            return new PipeResponse(true, Count: 4);
        }, text => text, _log, "Media-PC");
        Assert.Null(await link.TestAsync(settings, default));
        Assert.Equal("user or password refused", await link.TestAsync(new() { Connection = HomeConnection.Mqtt, Broker = "127.0.0.1", Port = port, User = "me", Password = "x" }, default));

        using var stop = new CancellationTokenSource();
        link.Configure(settings);
        var run = link.RunAsync(stop.Token);
        await Until(() => seen.ContainsKey("mediawizz/media_pc/state"));
        Assert.Equal("online", seen["mediawizz/media_pc/available"]);
        Assert.Contains("mdi:movie-check", seen["homeassistant/device/mediawizz_media_pc/config"]);

        await home.PublishStringAsync("mediawizz/media_pc/command", """{"command":"check","path":"Drama/One","id":"x1"}""");
        await Until(() => seen.ContainsKey("mediawizz/media_pc/result"));
        Assert.Equal(new RemoteCommand("check", "Drama/One", "x1"), Assert.Single(commands));
        Assert.Equal(4, (int)JsonNode.Parse(seen["mediawizz/media_pc/result"])!["count"]!);

        link.Problem(Root + @"\Drama\One\a.avi", "damaged", "faults in 3 places");
        link.Folder(Root, @"Drama\One");
        await Until(() => seen.ContainsKey("mediawizz/media_pc/folder"));
        Assert.Equal("a.avi", (string)JsonNode.Parse(seen["mediawizz/media_pc/event"])!["name"]!);
        Assert.Equal("Drama/One", (string)JsonNode.Parse(seen["mediawizz/media_pc/folder"])!["folder"]!);

        link.Configure(new HomeAssistantSettings()); // switched off: the device goes away
        await Until(() => seen["homeassistant/device/mediawizz_media_pc/config"] == "" && seen["mediawizz/media_pc/available"] == "offline");
        link.Configure(settings);
        await Until(() => link.Connected);
        await server.StopAsync();
        await Until(() => !link.Connected && link.Error is not null);
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Webhook_gets_state_and_problems()
    {
        var port = FreePort();
        using var web = new HttpListener();
        web.Prefixes.Add($"http://127.0.0.1:{port}/");
        web.Start();
        var kinds = new ConcurrentQueue<string>();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var c = await web.GetContextAsync();
                kinds.Enqueue((string)JsonNode.Parse(await new StreamReader(c.Request.InputStream).ReadToEndAsync())!["event_type"]!);
                c.Response.StatusCode = c.Request.Url!.AbsolutePath == "/hook" ? 200 : 404;
                c.Response.Close();
            }
        });
        var settings = new HomeAssistantSettings { Connection = HomeConnection.Webhook, WebhookUrl = $"http://127.0.0.1:{port}/hook" };
        var link = new HomeAssistantLink(() => Status(), _ => new PipeResponse(false), t => t, _log);
        Assert.Null(await link.TestAsync(settings, default));
        Assert.NotNull(await link.TestAsync(new() { Connection = HomeConnection.Webhook, WebhookUrl = $"http://127.0.0.1:{port}/wrong" }, default));
        using var stop = new CancellationTokenSource();
        link.Configure(settings);
        var run = link.RunAsync(stop.Token);
        link.Folder(Root, "Drama");
        link.Problem("a.avi", "damaged", "");
        await Until(() => kinds.Contains("problem"));
        Assert.Equal(["test", "test", "state", "problem"], kinds);
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
