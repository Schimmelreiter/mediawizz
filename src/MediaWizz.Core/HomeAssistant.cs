using System.Globalization;
using System.Text.Json.Nodes;

namespace MediaWizz;

public enum HomeConnection
{
    None,
    Mqtt,
    Webhook,
}

public sealed class HomeAssistantSettings
{
    /// <summary>What <see cref="Password"/> reads as outside the service: "there is one, and it stays".</summary>
    public const string Hidden = "********";

    /// <summary>How an encrypted password begins.</summary>
    public const string Encrypted = "dpapi:";

    public HomeConnection Connection { get; set; } = HomeConnection.None;

    /// <summary>Name or address of the MQTT broker, usually the Home Assistant machine.</summary>
    public string Broker { get; set; } = "";

    public int Port { get; set; } = 1883;

    public bool Tls { get; set; }

    public string User { get; set; } = "";

    /// <summary>Encrypted for this service. May be entered in plain text by hand; the service encrypts it at the next start.</summary>
    public string Password { get; set; } = "";

    /// <summary>First part of all MQTT topics.</summary>
    public string Topic { get; set; } = "mediawizz";

    /// <summary>Where Home Assistant looks for devices that announce themselves.</summary>
    public string DiscoveryPrefix { get; set; } = "homeassistant";

    /// <summary>Accept pause, resume and check over MQTT.</summary>
    public bool Commands { get; set; } = true;

    /// <summary>Address of a webhook trigger in Home Assistant, e.g. http://homeassistant.local:8123/api/webhook/some-id.</summary>
    public string WebhookUrl { get; set; } = "";

    internal IEnumerable<string> Normalise()
    {
        Broker = (Broker ?? "").Trim();
        User = (User ?? "").Trim();
        Password ??= "";
        Topic = (Topic ?? "").Trim().Trim('/');
        DiscoveryPrefix = (DiscoveryPrefix ?? "").Trim().Trim('/');
        WebhookUrl = (WebhookUrl ?? "").Trim();
        if (Port is < 1 or > 65535)
            yield return "home_assistant.port must be between 1 and 65535";
        foreach (var topic in new[] { Topic, DiscoveryPrefix })
        {
            if (topic.Length == 0 || topic.IndexOfAny(['#', '+', '\0']) >= 0)
                yield return $"'{topic}' is not an MQTT topic";
        }
        if (Connection == HomeConnection.Mqtt && Broker.Length == 0)
            yield return "home_assistant.broker is missing";
        if (Connection == HomeConnection.Webhook
            && !(Uri.TryCreate(WebhookUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https"))
            yield return "home_assistant.webhook_url is not a web address";
    }

    /// <summary>A stored password only ever goes to the place it was entered for.</summary>
    internal bool SamePlace(HomeAssistantSettings other) =>
        string.Equals(Broker, other.Broker, StringComparison.OrdinalIgnoreCase)
        && Port == other.Port && Tls == other.Tls && User == other.User;
}

/// <summary>A command that came over MQTT.</summary>
public sealed record RemoteCommand(string Command, string? Path, string? Id)
{
    /// <summary>A bare word (pause) or JSON: {"command": "check", "path": "...", "id": "..."}.</summary>
    public static RemoteCommand? Parse(string text)
    {
        text = text.Trim();
        if (!text.StartsWith('{'))
            return text.Length is > 0 and < 40 ? new RemoteCommand(text.ToLowerInvariant(), null, null) : null;
        try
        {
            var json = JsonNode.Parse(text);
            return (string?)json?["command"] is { Length: > 0 } command
                ? new RemoteCommand(command.ToLowerInvariant(), (string?)json["path"], json["id"]?.ToString())
                : null;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>Topics and contents of what MediaWizz tells Home Assistant. No connection here, so it can be tested as it is.</summary>
public sealed class HomeMessages
{
    private readonly HomeAssistantSettings _settings;
    private readonly string _node;
    private readonly string _host;

    public HomeMessages(HomeAssistantSettings settings, string host)
    {
        _settings = settings;
        _host = host;
        _node = Word(host);
        var root = $"{settings.Topic}/{_node}";
        State = root + "/state";
        Available = root + "/available";
        Command = root + "/command";
        Result = root + "/result";
        Event = root + "/event";
        Folder = root + "/folder";
        Discovery = $"{settings.DiscoveryPrefix}/device/mediawizz_{_node}/config";
    }

    public string State { get; }
    public string Available { get; }
    public string Command { get; }
    public string Result { get; }
    public string Event { get; }
    public string Folder { get; }
    public string Discovery { get; }

    internal static string Word(string text)
    {
        var word = new string(text.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
        return word.Length > 0 ? word : "pc";
    }

    private static string VolumeKey(VolumeStatus volume)
    {
        var word = Word(volume.Id ?? volume.Mount);
        return word.StartsWith("volume_", StringComparison.Ordinal) ? word : "volume_" + word;
    }

    /// <summary>File names stay out on purpose: Home Assistant keeps a history of every state.</summary>
    public static JsonObject StateOf(ServiceStatus s)
    {
        var volumes = new JsonObject();
        foreach (var v in s.Volumes)
            volumes[VolumeKey(v)] = v.Short;
        return new JsonObject
        {
            ["state"] = s.State,
            ["state_text"] = s.StateText,
            ["paused"] = s.UserPaused ? "ON" : "OFF",
            ["files"] = s.Files,
            ["to_measure"] = s.Waiting,
            ["to_check"] = s.ToCheck,
            ["to_check_tb"] = Math.Round(s.BytesToCheck / 1e12, 2),
            ["problems"] = s.Problems,
            ["hint"] = s.Hint,
            ["version"] = s.Version,
            ["volumes"] = volumes,
        };
    }

    /// <summary>Describes the device with all its entities (MQTT device discovery, Home Assistant 2024.12 or newer).</summary>
    public JsonObject DiscoveryOf(ServiceStatus s)
    {
        var parts = new JsonObject();
        JsonObject Add(string platform, string key, string name, string icon)
        {
            var part = new JsonObject
            {
                ["platform"] = platform,
                ["unique_id"] = $"mediawizz_{_node}_{key}",
                ["default_entity_id"] = $"{platform}.mediawizz_{key}",
                ["name"] = name,
                ["icon"] = icon,
            };
            parts[key] = part;
            return part;
        }
        void Number(string key, string icon, string? unit = null)
        {
            var part = Add("sensor", key, Text.Get("ha." + key), icon);
            part["value_template"] = $"{{{{ value_json.{key} }}}}";
            part["state_class"] = "measurement";
            if (unit is null)
                return;
            part["unit_of_measurement"] = unit;
            part["device_class"] = "data_size";
            part["suggested_display_precision"] = 2;
        }

        var state = Add("sensor", "state", Text.Get("ha.state"), "mdi:movie-check");
        state["value_template"] = "{{ value_json.state_text }}";
        state["json_attributes_topic"] = State;
        state["json_attributes_template"] = "{{ {'state': value_json.state, 'hint': value_json.hint} | tojson }}";
        Number("files", "mdi:filmstrip-box-multiple");
        Number("to_measure", "mdi:tape-measure");
        Number("to_check", "mdi:progress-check");
        Number("to_check_tb", "mdi:harddisk", "TB");
        Number("problems", "mdi:alert-circle-outline");
        foreach (var v in s.Volumes)
        {
            var part = Add("sensor", VolumeKey(v), Text.Get("ha.volume", v.Name), "mdi:harddisk");
            part["value_template"] = $"{{{{ value_json.volumes['{VolumeKey(v)}'] | default('') }}}}";
            // The long volume ID identifies it, the readable name is for people.
            part["default_entity_id"] = $"sensor.mediawizz_volume_{Word(v.Name)}";
        }

        // A volume without files gets no entity; one it had before is taken away like this.
        foreach (var v in s.Unused ?? [])
            parts[VolumeKey(v)] = new JsonObject { ["platform"] = "sensor" };

        var found = Add("event", "event", Text.Get("ha.event"), "mdi:file-alert-outline");
        found["state_topic"] = Event;
        found["event_types"] = new JsonArray("problem", "finished");
        if (_settings.Commands)
        {
            var pause = Add("switch", "paused", Text.Get("ha.paused"), "mdi:pause-circle-outline");
            pause["value_template"] = "{{ value_json.paused }}";
            pause["command_topic"] = Command;
            pause["payload_on"] = "pause";
            pause["payload_off"] = "resume";
            pause["state_on"] = "ON";
            pause["state_off"] = "OFF";
        }
        else
        {
            // Naming only the platform takes an entity away that was announced before.
            parts["paused"] = new JsonObject { ["platform"] = "switch" };
        }

        return new JsonObject
        {
            ["device"] = new JsonObject
            {
                ["identifiers"] = new JsonArray($"mediawizz_{_node}"),
                ["name"] = "MediaWizz",
                ["model"] = _host,
                ["manufacturer"] = "Schimmelreiter",
                ["sw_version"] = s.Version,
                ["configuration_url"] = "https://github.com/Schimmelreiter/mediawizz",
            },
            ["origin"] = new JsonObject
            {
                ["name"] = "MediaWizz",
                ["sw_version"] = s.Version,
                ["support_url"] = "https://github.com/Schimmelreiter/mediawizz",
            },
            ["availability_topic"] = Available,
            ["state_topic"] = State,
            ["components"] = parts,
        };
    }

    public static JsonObject ProblemOf(string path, string kind, string detail) => new()
    {
        ["event_type"] = "problem",
        ["path"] = path,
        ["name"] = path[(path.LastIndexOf('\\') + 1)..],
        ["kind"] = kind,
        ["text"] = Text.Get("problem." + kind),
        ["detail"] = detail,
    };

    public static JsonObject FinishedOf(int files, int problems) => new()
    {
        ["event_type"] = "finished",
        ["files"] = files,
        ["problems"] = problems,
        ["text"] = Text.Get("notice.done", files, problems),
    };

    /// <summary>A folder has new results, is new, was renamed or is gone; "folder" is relative to the watched folder "root".</summary>
    public static JsonObject FolderOf(string root, string folder) => new()
    {
        ["root"] = root,
        ["folder"] = folder.Replace('\\', '/'),
    };

    public static JsonObject ResultOf(RemoteCommand command, PipeResponse response) => new()
    {
        ["command"] = command.Command,
        ["id"] = command.Id,
        ["ok"] = response.Ok,
        ["count"] = response.Count,
        ["error"] = response.Error,
    };
}
