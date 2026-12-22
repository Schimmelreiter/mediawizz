using System.Globalization;
using System.Text.Json;

namespace MediaWizz;

/// <summary>What MediaWizz knows about one media file, as kept in the database and the folder file.</summary>
public sealed class FileReport
{
    public string Name { get; set; } = "";
    public long Size { get; set; }

    /// <summary>Last write time of the measured file, UTC, whole seconds.</summary>
    public string Modified { get; set; } = "";
    public string? Measured { get; set; }

    /// <summary>Set when the file could not be measured.</summary>
    public string? Error { get; set; }

    /// <summary>The file ends before its header says it should.</summary>
    public bool Truncated { get; set; }
    public string? Container { get; set; }
    public double? Duration { get; set; }
    public long? BitrateKbit { get; set; }
    public VideoReport? Video { get; set; }
    public List<AudioReport> Audio { get; set; } = [];
    public CheckReport? Check { get; set; }

    /// <summary>CRC32 of the whole file, eight upper case hex digits.</summary>
    public string? Crc32 { get; set; }

    /// <summary>When the checksum was last compared with the file's content.</summary>
    public string? Verified { get; set; }

    /// <summary>"mismatch" (an older checksum differs) or "corrupt" (content changed though size and date did not).</summary>
    public string? CrcProblem { get; set; }

    /// <summary>Tags given by hand. Kept in a table of their own; here only for the folder file.</summary>
    public List<string> Tags { get; set; } = [];

    public static string Stamp(long ticks) =>
        new DateTime(ticks, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    /// <summary>True when the report was made from exactly this state of the file.</summary>
    public bool Fits(long size, long modifiedTicks) => Size == size && Modified == Stamp(modifiedTicks);

    /// <summary>
    /// Something to play was found: sound, or a picture with a size. MediaInfo also
    /// names what it merely recognises: an archive, or a container without tracks.
    /// </summary>
    public bool HasTracks() => Audio.Count > 0 || Video is { Width: > 0, Height: > 0 };

    /// <summary>Tracks and a duration: nothing a second opinion could add.</summary>
    public bool IsComplete() => Error is null && HasTracks() && Duration > 0;
}

public sealed class VideoReport
{
    public string? Codec { get; set; }
    public string? Profile { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>Display aspect ratio, e.g. 1.778.</summary>
    public double? Aspect { get; set; }
    public double? Fps { get; set; }

    /// <summary>progressive, interlaced or mbaff.</summary>
    public string? Scan { get; set; }
    public long? BitrateKbit { get; set; }

    /// <summary>True when the bitrate is the file's bitrate minus the audio, not a value of the stream itself.</summary>
    public bool BitrateEstimated { get; set; }

    /// <summary>cbr or vbr.</summary>
    public string? BitrateMode { get; set; }

    /// <summary>Bits per pixel and frame: comparable across resolutions.</summary>
    public double? BitsPerPixel { get; set; }
    public string? Encoder { get; set; }
}

public sealed class AudioReport
{
    public string? Codec { get; set; }
    public int? Channels { get; set; }
    public long? BitrateKbit { get; set; }
    public string? Language { get; set; }
}

/// <summary>Result of a complete decode.</summary>
public sealed class CheckReport
{
    public string Time { get; set; } = "";

    /// <summary>One of <see cref="PlayState"/>.</summary>
    public string Result { get; set; } = PlayState.Ok;

    /// <summary>Error messages that count.</summary>
    public int Errors { get; set; }

    /// <summary>Places with errors, ten seconds each.</summary>
    public int Spots { get; set; }

    /// <summary>Seconds that could be played.</summary>
    public double? Decoded { get; set; }

    /// <summary>The file stops well before the duration its header states.</summary>
    public bool EndsEarly { get; set; }
    public List<string> Messages { get; set; } = [];
}

/// <summary>Turns MediaInfo's JSON output into a report. Codec names follow ffmpeg.</summary>
public static class MediaInfoReport
{
    public static FileReport Parse(string json)
    {
        var report = new FileReport();
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("media", out var media) || media.ValueKind != JsonValueKind.Object
            || !media.TryGetProperty("track", out var tracks) || tracks.ValueKind != JsonValueKind.Array)
        {
            report.Error = "not readable";
            return report;
        }

        JsonElement? general = null, video = null;
        foreach (var track in tracks.EnumerateArray())
        {
            switch (Str(track, "@type"))
            {
                case "General":
                    general ??= track;
                    break;
                case "Video":
                    video ??= track;
                    break;
                case "Audio":
                    report.Audio.Add(new AudioReport
                    {
                        Codec = AudioCodec(track),
                        Channels = (int?)Num(track, "Channels"),
                        BitrateKbit = Kbit(Num(track, "BitRate")),
                        Language = Str(track, "Language"),
                    });
                    break;
            }
        }

        if (general is { } g)
        {
            report.Container = Str(g, "Format");
            report.Duration = Round(Num(g, "Duration"), 1);
            report.BitrateKbit = Kbit(Num(g, "OverallBitRate"));
            if (report.BitrateKbit > 1_000_000)
                report.BitrateKbit = null; // worked out over a duration of next to nothing
            report.Truncated = IsTruncated(g);
        }
        if (video is { } v)
        {
            report.Truncated |= IsTruncated(v);
            var bits = Num(v, "BitRate");
            if (bits > 500_000_000)
                bits = null; // a DVD menu of a single picture, "played" in no time
            var estimated = false;
            if (bits is null or <= 0 && report.BitrateKbit is { } total)
            {
                bits = Math.Max(0, total - report.Audio.Sum(a => a.BitrateKbit ?? 0)) * 1000.0;
                estimated = bits > 0;
            }
            var info = new VideoReport
            {
                Codec = VideoCodec(v),
                Profile = Str(v, "Format_Profile"),
                Width = (int)(Num(v, "Width") ?? 0),
                Height = (int)(Num(v, "Height") ?? 0),
                Aspect = Round(Num(v, "DisplayAspectRatio"), 3),
                Fps = Round(Num(v, "FrameRate") ?? Num(v, "FrameRate_Nominal") ?? Num(v, "FrameRate_Original"), 3),
                Scan = Str(v, "ScanType")?.ToLowerInvariant(),
                BitrateKbit = Kbit(bits),
                BitrateEstimated = estimated,
                BitrateMode = Str(v, "BitRate_Mode")?.ToLowerInvariant(),
                Encoder = Str(v, "Encoded_Library_Name") ?? Str(v, "Encoded_Library"),
            };
            if (bits > 0 && info is { Width: > 0, Height: > 0, Fps: > 0 })
                info.BitsPerPixel = Round(bits / ((double)info.Width * info.Height * info.Fps.Value), 3);
            report.Video = info;
        }
        if (report.Container is null && report.Video is null && report.Audio.Count == 0)
            report.Error = "not a known media format";
        return report;
    }

    internal static string? VideoCodec(JsonElement v)
    {
        var format = Str(v, "Format") ?? "";
        var version = Str(v, "Format_Version") ?? "";
        var id = (Str(v, "CodecID") ?? "").ToUpperInvariant();
        return format.ToUpperInvariant() switch
        {
            "" => null,
            "AVC" => "h264",
            "HEVC" => "hevc",
            "AV1" => "av1",
            "VP8" => "vp8",
            "VP9" => "vp9",
            "VP6" => "vp6f",
            "H.263" => "h263",
            "SORENSON SPARK" => "flv1",
            "SORENSON 1" => "svq1",
            "SORENSON 3" => "svq3",
            "THEORA" => "theora",
            "XVID" => "mpeg4",
            "MPEG VIDEO" => version.Contains('1') ? "mpeg1video" : "mpeg2video",
            "VC-1" => id.Contains("WMV3") ? "wmv3" : "vc1",
            "REALVIDEO 1" => "rv10",
            "REALVIDEO 2" => "rv20",
            "REALVIDEO 3" => "rv30",
            "REALVIDEO 4" => "rv40",
            "MPEG-4 VISUAL" => id switch
            {
                "MPG4" or "MP41" or "DIV1" => "msmpeg4v1",
                "MP42" or "DIV2" => "msmpeg4v2",
                "MP43" or "DIV3" or "DIV4" or "DIV5" or "DIV6" or "AP41" or "COL1" => "msmpeg4v3",
                _ => "mpeg4",
            },
            _ => format.ToLowerInvariant(),
        };
    }

    internal static string? AudioCodec(JsonElement a)
    {
        var format = Str(a, "Format") ?? "";
        var version = Str(a, "Format_Version") ?? "";
        var profile = Str(a, "Format_Profile") ?? "";
        return format.ToUpperInvariant() switch
        {
            "" => null,
            "MPEG AUDIO" => profile.EndsWith('2') ? "mp2" : profile.EndsWith('1') ? "mp1" : "mp3",
            "WMA" => profile.Contains("Pro") ? "wmapro" : version.Contains('1') ? "wmav1" : "wmav2",
            "AC-3" => "ac3",
            "E-AC-3" => "eac3",
            "MLP FBA" => "truehd",
            "COOKER" => "cook",
            "AMR" => profile.Contains("Wide") ? "amr_wb" : "amr_nb",
            _ => format.ToLowerInvariant(),
        };
    }

    private static bool IsTruncated(JsonElement track) =>
        track.TryGetProperty("extra", out var extra) && extra.ValueKind == JsonValueKind.Object
        && Str(extra, "IsTruncated") is { } t && !t.Equals("No", StringComparison.OrdinalIgnoreCase);

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind is JsonValueKind.String or JsonValueKind.Number
        && p.ToString().Trim() is { Length: > 0 } s ? s : null;

    private static double? Num(JsonElement e, string name) =>
        double.TryParse(Str(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static double? Round(double? d, int digits) => d is { } x ? Math.Round(x, digits) : null;
    private static long? Kbit(double? bits) => bits > 0 ? (long)Math.Round(bits.Value / 1000) : null;
}

/// <summary>
/// Turns the JSON output of ffprobe into a report: the second opinion for files
/// that MediaInfo cannot read or never finishes with.
/// </summary>
public static class ProbeReport
{
    /// <summary>What ffprobe is asked for; the answer is one JSON document.</summary>
    public const string Arguments = "-v error -show_format -show_streams -of json=c=1";

    public static FileReport Parse(string json)
    {
        var report = new FileReport();
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            report.Error = "not readable";
            return report;
        }
        double? totalBits = null;
        if (root.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.Object)
        {
            report.Container = Container(Str(format, "format_name"));
            report.Duration = Num(format, "duration") is { } d and > 0 ? Math.Round(d, 1) : null;
            totalBits = Num(format, "bit_rate");
            report.BitrateKbit = Kbit(totalBits);
        }
        JsonElement? video = null;
        // A picture is no film, whatever the name of the file says.
        var picture = report.Container is "image2" or "gif" || report.Container?.EndsWith("_pipe", StringComparison.Ordinal) == true;
        if (!picture && root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var stream in streams.EnumerateArray())
            {
                switch (Str(stream, "codec_type"))
                {
                    case "video" when video is null && !IsPicture(stream):
                        video = stream;
                        break;
                    case "audio":
                        report.Audio.Add(new AudioReport
                        {
                            Codec = Str(stream, "codec_name"),
                            Channels = (int?)Num(stream, "channels"),
                            BitrateKbit = Kbit(Num(stream, "bit_rate")),
                            Language = stream.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object
                                ? Str(tags, "language") : null,
                        });
                        break;
                }
            }
        }
        if (video is { } v)
        {
            var bits = Num(v, "bit_rate");
            var estimated = false;
            if (bits is null or <= 0 && totalBits > 0)
            {
                bits = Math.Max(0, totalBits.Value - report.Audio.Sum(a => a.BitrateKbit ?? 0) * 1000.0);
                estimated = bits > 0;
            }
            var info = new VideoReport
            {
                Codec = Str(v, "codec_name"),
                Profile = Str(v, "profile"),
                Width = (int)(Num(v, "width") ?? 0),
                Height = (int)(Num(v, "height") ?? 0),
                Aspect = Ratio(Str(v, "display_aspect_ratio"), ':') is { } a ? Math.Round(a, 3) : null,
                Fps = (Ratio(Str(v, "avg_frame_rate"), '/') ?? Ratio(Str(v, "r_frame_rate"), '/')) is { } f ? Math.Round(f, 3) : null,
                Scan = Str(v, "field_order") switch
                {
                    null or "unknown" => null,
                    "progressive" => "progressive",
                    _ => "interlaced",
                },
                BitrateKbit = Kbit(bits),
                BitrateEstimated = estimated,
            };
            if (info.Aspect is null && info is { Width: > 0, Height: > 0 })
                info.Aspect = Math.Round((double)info.Width / info.Height, 3);
            if (bits > 0 && info is { Width: > 0, Height: > 0, Fps: > 0 })
                info.BitsPerPixel = Math.Round(bits.Value / ((double)info.Width * info.Height * info.Fps.Value), 3);
            report.Video = info;
        }
        if (report.Video is null && report.Audio.Count == 0)
            report.Error = "not a known media format";
        return report;
    }

    /// <summary>
    /// Whether the duration ffprobe gives for a container can be relied on. Where the
    /// container states none, ffprobe takes the first and the last time stamp, or
    /// guesses from the bitrate. A duration that is too long would make every later
    /// check call the file cut short, so a doubtful one is better not known.
    /// </summary>
    public static bool TrustsDuration(string? container, double? duration, long size) => container switch
    {
        _ when !(duration > 0) => false,
        // The stamps start anew between the parts of a DVD.
        "MPEG-PS" => false,
        // One recording without a break as a rule; a stamp that runs over makes it a day longer.
        "MPEG-TS" => size * 8.0 / duration!.Value >= 64_000,
        // Bare streams know no time at all.
        "mpegvideo" or "m4v" or "h263" or "h264" or "hevc" or "vc1" or "avs2" or "avs3" => false,
        _ => true,
    };

    /// <summary>A cover picture inside the file is no video.</summary>
    private static bool IsPicture(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var d) && d.ValueKind == JsonValueKind.Object && Num(d, "attached_pic") == 1;

    /// <summary>ffprobe names its readers; the report uses the names MediaInfo gives the same containers.</summary>
    internal static string? Container(string? name) => name?.Split(',')[0] switch
    {
        null or "" => null,
        "mov" or "mp4" or "m4a" or "3gp" => "MPEG-4",
        "matroska" or "webm" => "Matroska",
        "avi" => "AVI",
        "asf" => "Windows Media",
        "mpegts" => "MPEG-TS",
        "mpeg" => "MPEG-PS",
        "flv" => "Flash Video",
        "rm" => "RealMedia",
        "ogg" => "Ogg",
        var other => other,
    };

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind is JsonValueKind.String or JsonValueKind.Number
        && p.ToString().Trim() is { Length: > 0 } s ? s : null;

    private static double? Num(JsonElement e, string name) =>
        double.TryParse(Str(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>"30000/1001" or "16:9" as a number; null for "0/0" and the like.</summary>
    private static double? Ratio(string? text, char separator)
    {
        if (text?.Split(separator) is not [var a, var b]
            || !double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
            || !double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var y) || x <= 0 || y <= 0)
            return null;
        return x / y;
    }

    private static long? Kbit(double? bits) => bits > 0 ? (long)Math.Round(bits.Value / 1000) : null;
}
