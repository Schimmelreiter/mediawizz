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
