using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaWizz;

/// <summary>Verdicts on playing a file from start to end.</summary>
public static class PlayState
{
    public const string Ok = "ok";

    /// <summary>A few short faults; the file is watchable.</summary>
    public const string Minor = "minor";
    public const string Damaged = "damaged";
    public const string Unplayable = "unplayable";

    /// <summary>Holds nothing to play, e.g. a navigation stream of a Blu-ray.</summary>
    public const string Empty = "empty";

    public static bool IsProblem(string? state) => state is Damaged or Unplayable;
}

/// <summary>
/// Collects what ffmpeg says while it decodes a file and judges it. Many of its
/// messages concern oddities of the container that no viewer notices; those do
/// not count. The rest is counted by place: a fault that yields a hundred lines
/// within the same ten seconds is one spot.
/// </summary>
public sealed partial class DecodeLog
{
    public const int MinorSpots = 3;
    private const int SpotSeconds = 10;
    private const int MaxMessages = 20;

    // Containers whose stated duration is a guess.
    private static readonly string[] VagueDuration = ["MPEG-PS", "MPEG-TS", "BDAV", "CDXA/MPEG-PS", "MPEG Audio", "MPEG Video"];

    private readonly HashSet<long> _spots = [];
    private readonly HashSet<long> _hardSpots = [];
    private readonly List<string> _messages = [];
    private readonly HashSet<string> _known = [];
    private readonly Lock _gate = new();
    private bool _lastCounted;
    private int _errors;

    public double Seconds { get; private set; }
    public long Frames { get; private set; }

    [GeneratedRegex(@"\[([^\]]*?) @ [0-9a-fA-Fx]+\]")]
    private static partial Regex Address();

    [GeneratedRegex(@"^\s*Last message repeated (\d+) times")]
    private static partial Regex Repeated();

    [GeneratedRegex(@"-?\d+(\.\d+)?")]
    private static partial Regex Number();

    private static readonly Regex Harmless = new(string.Join('|',
        "monoton", "Application provided invalid", "dts to muxer", "pts has no value", "Invalid (DTS|timestamps)", "DTS .* out of order",
        "Timestamps are unset", "timescale not set", "start time for stream", "Could not find codec parameters",
        "unspecified (size|pixel format)", "mmco: unref short", "low_delay flag", "number of reference frames", "co located POCs", "Reinit context",
        "reference picture missing during reorder", "Header missing", "invalid new backstep", "Estimating duration", "deprecated",
        "Consider increasing", "up to date", "Operation not permitted", "Failed to parse extradata",
        "does not contain any stream", "Error opening output file", "Nothing was written"),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Small overshoots the decoder limits by itself; the file plays through. Never more than "minor".
    private static readonly Regex Soft = new("dc overflow|ignoring overflow|overflow .*ignoring",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool IsHarmless(string line) => Harmless.IsMatch(line);

    /// <summary>A line of "-progress" output.</summary>
    public void Progress(string line)
    {
        lock (_gate)
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                && long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us > 0)
                Seconds = Math.Max(Seconds, us / 1e6);
            else if (line.StartsWith("frame=", StringComparison.Ordinal)
                     && long.TryParse(line.AsSpan(6), NumberStyles.Integer | NumberStyles.AllowLeadingWhite, CultureInfo.InvariantCulture, out var frames))
                Frames = Math.Max(Frames, frames);
        }
    }

    /// <summary>A line of error output.</summary>
    public void Message(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        lock (_gate)
        {
            if (Repeated().Match(line) is { Success: true } again)
            {
                if (_lastCounted)
                    _errors += int.TryParse(again.Groups[1].Value, out var n) ? n : 1;
                return;
            }
            line = Address().Replace(line, "[$1]").Trim();
            _lastCounted = !Harmless.IsMatch(line);
            if (!_lastCounted)
                return;
            _errors++;
            _spots.Add((long)Seconds / SpotSeconds);
            if (!Soft.IsMatch(line))
                _hardSpots.Add((long)Seconds / SpotSeconds);
            if (_messages.Count < MaxMessages && _known.Add(Number().Replace(line, "#")))
                _messages.Add($"{TimeSpan.FromSeconds((long)Seconds):hh\\:mm\\:ss} {(line.Length > 200 ? line[..200] : line)}");
        }
    }

    public CheckReport Judge(FileReport file, int exitCode, string time)
    {
        lock (_gate)
        {
            var report = new CheckReport
            {
                Time = time,
                Errors = _errors,
                Spots = _spots.Count,
                Decoded = Math.Round(Seconds, 1),
                Messages = [.. _messages],
            };
            var expected = file.Duration ?? 0;
            var ends = expected > 0 && Seconds < expected * 0.9 && expected - Seconds > 10
                       && !VagueDuration.Contains(file.Container, StringComparer.OrdinalIgnoreCase);
            report.Result =
                file.Error is null && file.Video is null && file.Audio.Count == 0 ? PlayState.Empty
                : (file.Video is not null || file.Error is not null) && Frames == 0 || Seconds <= 0 && Frames == 0 ? PlayState.Unplayable
                : ends || _hardSpots.Count > MinorSpots ? PlayState.Damaged
                : _spots.Count > 0 ? PlayState.Minor
                : PlayState.Ok;
            if (ends && report.Result == PlayState.Damaged)
                report.EndsEarly = true;
            if (report.Result == PlayState.Unplayable && report.Messages.Count == 0 && exitCode != 0)
                report.Messages.Add($"ffmpeg exit code {exitCode}");
            return report;
        }
    }
}
