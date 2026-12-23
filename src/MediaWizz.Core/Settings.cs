using System.Globalization;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace MediaWizz;

/// <summary>Where MediaWizz keeps its database, settings, logs and backups.</summary>
public static class DataLocation
{
    public const string EnvironmentVariable = "MEDIAWIZZ_DATA";
    public const string RegistryKey = @"SOFTWARE\MediaWizz";
    public const string RegistryValue = "DataDirectory";

    public static string Default =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MediaWizz");

    /// <summary>
    /// Order: command line, environment variable, registry, default
    /// (C:\ProgramData\MediaWizz).
    /// </summary>
    public static string Resolve(string? fromCommandLine, Func<string?>? fromRegistry)
    {
        foreach (var candidate in new[]
                 {
                     fromCommandLine,
                     Environment.GetEnvironmentVariable(EnvironmentVariable),
                     fromRegistry?.Invoke(),
                 })
        {
            if (!string.IsNullOrWhiteSpace(candidate))
                return Path.GetFullPath(candidate.Trim());
        }
        return Default;
    }

    public static string SettingsFile(string dataDirectory) => Path.Combine(dataDirectory, "mediawizz.yaml");
    public static string DatabaseFile(string dataDirectory) => Path.Combine(dataDirectory, "mediawizz.db");
    public static string LogDirectory(string dataDirectory) => Path.Combine(dataDirectory, "logs");
    public static string BackupDirectory(string dataDirectory) => Path.Combine(dataDirectory, "backup");
}

public sealed class LoadSettings
{
    /// <summary>Total processor load (all programs) above which MediaWizz pauses.</summary>
    public int CpuLimitPercent { get; set; } = 60;

    /// <summary>
    /// Reads by other programs on a volume above which that volume is left alone. A film
    /// being played stays far below it; a copy or a backup lies above.
    /// </summary>
    public double ForeignReadLimitMbPerSecond { get; set; } = DefaultReadLimit;

    public const double DefaultReadLimit = 20;

    /// <summary>The limit of the first versions, at which already a film being played stopped the work.</summary>
    public const double FirstReadLimit = 1;

    /// <summary>How long things must stay calm before work goes on.</summary>
    public int ResumeAfterSeconds { get; set; } = 120;

    /// <summary>Times without any work, e.g. "18:00-23:30". May span midnight.</summary>
    public List<string> QuietHours { get; set; } = [];
}

public sealed class CheckSettings
{
    /// <summary>Play every file from start to end (without output) and note its faults.</summary>
    public bool Playback { get; set; } = true;

    /// <summary>Compute a CRC32 of every file and watch whether its content changes.</summary>
    public bool Checksums { get; set; } = true;

    /// <summary>Also store the checksum in the NTFS stream "CRC32" of the file, as RapidCRC does.</summary>
    public bool ChecksumStream { get; set; } = true;

    /// <summary>Also keep an .sfv list in every folder.</summary>
    public bool ChecksumSfv { get; set; } = true;

    /// <summary>Compare a file with its checksum again after this many days; 0: never.</summary>
    public int VerifyAfterDays { get; set; } = 180;

    /// <summary>Path of ffmpeg.exe; empty: search in PATH.</summary>
    public string Ffmpeg { get; set; } = "";

    /// <summary>Processor threads per file being played.</summary>
    public int Threads { get; set; } = 6;
}

public sealed class Settings
{
    public int Version { get; set; } = CurrentVersion;

    public const int CurrentVersion = 2;

    /// <summary>"auto", "de" or "en".</summary>
    public string Language { get; set; } = "auto";

    /// <summary>Folders to watch. Junctions inside them are followed.</summary>
    public List<string> Roots { get; set; } = [];

    /// <summary>Folder names that are skipped wherever they occur.</summary>
    public List<string> Exclude { get; set; } = [];

    public List<string> Extensions { get; set; } =
    [
        ".avi", ".divx", ".flv", ".m2ts", ".m4v", ".mkv", ".mov", ".mp4", ".mpeg", ".mpg",
        ".mts", ".ogm", ".rm", ".rmvb", ".ts", ".vob", ".webm", ".wmv", ".asf", ".3gp",
    ];

    /// <summary>
    /// How the folders below a root are organised, first match wins. Placeholders
    /// in angle brackets; Genre, Series and Movie have a meaning.
    /// </summary>
    public List<Layout> Layouts { get; set; } =
    [
        new() { Pattern = @"<Genre>\<Series>\<Movie>", Kind = ContentKind.Movie, GenreAsTag = true, SeriesAsTag = true },
        new() { Pattern = @"<Genre>\<Movie>", Kind = ContentKind.Movie, GenreAsTag = true },
    ];

    /// <summary>Folders inside a movie folder that hold parts of it (wildcards * and ?).</summary>
    public List<string> PartFolders { get; set; } =
    [
        "CD?", "CD??", "Disc?", "Disc ?", "Disc??", "Disc ??", "DVD?", "DVD ?", "Teil ?", "Part ?",
        "VIDEO_TS", "AUDIO_TS", "BDMV", "CERTIFICATE",
    ];

    /// <summary>
    /// Name of the hidden file with the results, one per folder. Empty: keep
    /// results in the database only.
    /// </summary>
    public string FolderFile { get; set; } = ".movie.yaml";

    public CheckSettings Check { get; set; } = new();

    public LoadSettings Load { get; set; } = new();

    public HomeAssistantSettings HomeAssistant { get; set; } = new();

    public TagSettings Tags { get; set; } = new();

    private static readonly IDeserializer Reader = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    private static readonly ISerializer Writer = new SerializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .WithDefaultScalarStyle(YamlDotNet.Core.ScalarStyle.Any)
        .Build();

    public static Settings Parse(string yaml)
    {
        var settings = string.IsNullOrWhiteSpace(yaml) ? new Settings() : Reader.Deserialize<Settings>(yaml) ?? new Settings();
        settings.Normalise();
        return settings;
    }

    public string ToYaml() =>
        "# MediaWizz settings. Edit through the tray (Settings…) or by hand while the service is stopped.\n"
        + Writer.Serialize(this);

    public Settings Copy() =>
        System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(this, Pipe.Json), Pipe.Json)!;

    /// <summary>A copy for tray and command line, which never get to see the stored password.</summary>
    public Settings WithoutSecrets()
    {
        var copy = Copy();
        if (copy.HomeAssistant.Password.Length > 0)
            copy.HomeAssistant.Password = HomeAssistantSettings.Hidden;
        return copy;
    }

    public static Settings LoadFrom(string file) =>
        File.Exists(file) ? Parse(File.ReadAllText(file)) : new Settings();

    /// <summary>Writes atomically: temporary file, then replace.</summary>
    public void SaveTo(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".tmp";
        File.WriteAllText(temp, ToYaml(), new System.Text.UTF8Encoding(false));
        File.Move(temp, file, overwrite: true);
    }

    /// <summary>Cleans the lists and returns the problems that stop the settings from being used.</summary>
    public List<string> Normalise()
    {
        if (Version < 2)
        {
            // The files of the first versions hold their default, which proved far too careful.
            if (Load.ForeignReadLimitMbPerSecond == LoadSettings.FirstReadLimit)
                Load.ForeignReadLimitMbPerSecond = LoadSettings.DefaultReadLimit;
            Version = CurrentVersion;
        }
        Roots = Clean(Roots, s => s.TrimEnd('\\', '/'));
        Exclude = Clean(Exclude, s => s.Trim('\\', '/'));
        Extensions = Clean(Extensions, s => (s.StartsWith('.') ? s : "." + s).ToLowerInvariant());
        Load.QuietHours = Clean(Load.QuietHours, s => s.Replace(" ", ""));
        PartFolders = Clean(PartFolders, s => s.Trim('\\', '/'));
        Layouts = (Layouts ?? []).Where(l => l is not null && !string.IsNullOrWhiteSpace(l.Pattern)).ToList();
        foreach (var layout in Layouts)
            layout.Pattern = layout.Pattern.Trim().Replace('/', '\\').Trim('\\');
        if (Language is not ("de" or "en"))
            Language = "auto";

        FolderFile = (FolderFile ?? "").Trim();
        Check ??= new CheckSettings();
        Check.Ffmpeg = (Check.Ffmpeg ?? "").Trim().Trim('"');

        HomeAssistant ??= new HomeAssistantSettings();

        var problems = new List<string>(HomeAssistant.Normalise());
        Tags ??= new TagSettings();
        problems.AddRange(Tags.Normalise());
        if (FolderFile.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0 || FolderFile is "." or "..")
            problems.Add($"'{FolderFile}' is not a file name");
        else if (IsMediaFile(FolderFile))
            problems.Add($"'{FolderFile}' looks like a media file");
        if (Check.Threads is < 1 or > 64)
            problems.Add("check.threads must be between 1 and 64");
        if (Check.VerifyAfterDays is < 0 or > 36500)
            problems.Add("check.verify_after_days must be between 0 and 36500");
        if (Load.CpuLimitPercent is < 5 or > 100)
            problems.Add("cpu_limit_percent must be between 5 and 100");
        if (Load.ForeignReadLimitMbPerSecond < 0)
            problems.Add("foreign_read_limit_mb_per_second must not be negative");
        if (Load.ResumeAfterSeconds is < 0 or > 86400)
            problems.Add("resume_after_seconds must be between 0 and 86400");
        foreach (var layout in Layouts)
        {
            if (MediaWizz.FolderLayout.Validate(layout) is { } problem)
                problems.Add(problem);
        }
        foreach (var range in Load.QuietHours)
        {
            if (!TimeRange.TryParse(range, out _))
                problems.Add($"quiet hours '{range}' is not like 18:00-23:30");
        }
        return problems;
    }

    private static List<string> Clean(IEnumerable<string>? items, Func<string, string> shape) =>
        (items ?? [])
            .Select(s => s?.Trim() ?? "")
            .Where(s => s.Length > 0)
            .Select(shape)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public IReadOnlyList<TimeRange> QuietRanges() =>
        Load.QuietHours.Select(r => TimeRange.TryParse(r, out var t) ? t : (TimeRange?)null)
            .OfType<TimeRange>().ToList();

    public FolderLayout CreateFolderLayout() => new(Layouts, PartFolders);

    public bool IsMediaFile(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}

/// <summary>A daily time window such as 18:00-23:30 or 22:00-06:00 (over midnight).</summary>
public readonly record struct TimeRange(TimeOnly Start, TimeOnly End)
{
    public static bool TryParse(string text, out TimeRange range)
    {
        range = default;
        var parts = text.Split('-', 2);
        if (parts.Length != 2)
            return false;
        if (!TimeOnly.TryParseExact(parts[0].Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            || !TimeOnly.TryParseExact(parts[1].Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            || start == end)
            return false;
        range = new TimeRange(start, end);
        return true;
    }

    public bool Contains(TimeOnly time) =>
        Start < End ? time >= Start && time < End : time >= Start || time < End;

    public override string ToString() => $"{Start:HH\\:mm}-{End:HH\\:mm}";
}
