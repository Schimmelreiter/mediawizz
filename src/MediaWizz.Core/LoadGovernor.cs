namespace MediaWizz;

public enum PauseReason
{
    None,
    User,
    QuietHours,
    Cpu,
    ForeignReads,
    Offline,

    /// <summary>Holding still for a moment to see whether others are reading.</summary>
    Listening,

    /// <summary>The others are done; waiting whether it stays calm. The value is the seconds left.</summary>
    Settling,
}

/// <summary>One measurement of the machine, taken every few seconds.</summary>
public sealed record LoadSample(
    DateTime Time,
    double CpuPercent, // of other programs
    IReadOnlyDictionary<string, VolumeLoad> Volumes);

/// <summary>Read rate of one volume: everything, and the part MediaWizz itself caused.</summary>
public sealed record VolumeLoad(bool Online, double ReadBytesPerSecond, double OwnReadBytesPerSecond)
{
    public double ForeignBytesPerSecond => Math.Max(0, ReadBytesPerSecond - OwnReadBytesPerSecond);
}

public sealed record VolumeDecision(string Volume, PauseReason Reason, double Value)
{
    public bool MayWork => Reason == PauseReason.None;
}

/// <summary>
/// Decides, per volume, whether MediaWizz may touch it right now. Free capacity
/// is what counts, not whether somebody sits at the computer: a volume is left
/// alone while other programs read a lot from it (a copy, a backup), all work
/// stops while the processor is busy or during quiet hours, and work only
/// resumes after things have stayed calm for a while. A film being played
/// needs a few megabytes per second and is no reason to stop: MediaWizz reads
/// with the lowest priority, so the player gets its data first anyway.
///
/// While MediaWizz reads, the volume's counter also holds what Windows reads
/// ahead for it, so the difference says little about others. When it looks
/// suspicious, and otherwise at regular intervals, MediaWizz therefore stops
/// for a moment and listens: what is read then comes from somebody else.
/// </summary>
public sealed class LoadGovernor
{
    private readonly Dictionary<string, DateTime> _volumeCalmSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _volumeBusy = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _lastClean = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _listening = new(StringComparer.OrdinalIgnoreCase);
    private DateTime? _cpuCalmSince;
    private bool _cpuBusy;

    public static readonly TimeSpan ListenInterval = TimeSpan.FromSeconds(90);

    public LoadGovernor(LoadSettings settings, IReadOnlyList<TimeRange> quietHours)
    {
        Settings = settings;
        QuietHours = quietHours;
    }

    public LoadSettings Settings { get; set; }
    public IReadOnlyList<TimeRange> QuietHours { get; set; }
    public bool UserPaused { get; set; }

    public IReadOnlyList<VolumeDecision> Decide(LoadSample sample)
    {
        var resume = TimeSpan.FromSeconds(Settings.ResumeAfterSeconds);
        var now = sample.Time;

        // Processor: busy at once, calm only after the resume period.
        if (sample.CpuPercent > Settings.CpuLimitPercent)
        {
            _cpuBusy = true;
            _cpuCalmSince = null;
        }
        else if (_cpuBusy)
        {
            _cpuCalmSince ??= now;
            if (now - _cpuCalmSince >= resume)
                _cpuBusy = false;
        }

        // Calm again, but not for long enough yet: how many seconds are left.
        double Left(DateTime? since) => Math.Max(0, (resume - (now - (since ?? now))).TotalSeconds);
        var cpu = !_cpuBusy ? null
            : sample.CpuPercent > Settings.CpuLimitPercent ? new VolumeDecision("", PauseReason.Cpu, sample.CpuPercent)
            : new VolumeDecision("", PauseReason.Settling, Left(_cpuCalmSince));
        var quiet = QuietHours.Any(q => q.Contains(TimeOnly.FromDateTime(now)));
        var limit = Settings.ForeignReadLimitMbPerSecond * 1024 * 1024;
        var result = new List<VolumeDecision>();

        foreach (var (name, load) in sample.Volumes.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase))
        {
            // Track every volume, also while everything is paused, so that a
            // volume that was busy a minute ago is not hit the moment a pause ends.
            var busy = _volumeBusy.GetValueOrDefault(name);
            var clean = load.OwnReadBytesPerSecond <= 0;
            if (clean)
            {
                _lastClean[name] = now;
                _listening.Remove(name);
            }
            else if (load.ForeignBytesPerSecond > Math.Max(limit, load.OwnReadBytesPerSecond)
                     || now - _lastClean.GetValueOrDefault(name, now) >= ListenInterval)
            {
                _listening.Add(name);
            }
            _lastClean.TryAdd(name, now);

            if (load.Online && clean && load.ReadBytesPerSecond > limit)
            {
                busy = true;
                _volumeCalmSince.Remove(name);
            }
            else if (busy && clean)
            {
                if (!_volumeCalmSince.TryGetValue(name, out var since))
                    _volumeCalmSince[name] = since = now;
                if (now - since >= resume)
                {
                    busy = false;
                    _volumeCalmSince.Remove(name);
                }
            }
            _volumeBusy[name] = busy;

            var decision = !load.Online ? new VolumeDecision(name, PauseReason.Offline, 0)
                : UserPaused ? new VolumeDecision(name, PauseReason.User, 0)
                : quiet ? new VolumeDecision(name, PauseReason.QuietHours, 0)
                : cpu is not null ? cpu with { Volume = name }
                : busy && load.ReadBytesPerSecond > limit
                    ? new VolumeDecision(name, PauseReason.ForeignReads, load.ForeignBytesPerSecond / 1024 / 1024)
                : busy ? new VolumeDecision(name, PauseReason.Settling,
                    Left(_volumeCalmSince.TryGetValue(name, out var calm) ? calm : null))
                : _listening.Contains(name) ? new VolumeDecision(name, PauseReason.Listening, 0)
                : new VolumeDecision(name, PauseReason.None, 0);
            result.Add(decision);
        }
        return result;
    }

    public static string Describe(VolumeDecision d) => d.Reason switch
    {
        PauseReason.None => Text.Get("state.running"),
        PauseReason.User => Text.Get("reason.user"),
        PauseReason.QuietHours => Text.Get("reason.quiet"),
        PauseReason.Cpu => Text.Get("reason.cpu", d.Value),
        PauseReason.ForeignReads => Text.Get("reason.reads", d.Value),
        PauseReason.Offline => Text.Get("reason.offline"),
        PauseReason.Settling => Text.Get("reason.settling", d.Value),
        _ => d.Reason.ToString(),
    };
}
