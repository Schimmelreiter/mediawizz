using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MediaWizz.App;

/// <summary>The tray icon: shows what the service does, pauses and resumes it, opens log and settings.</summary>
[SupportedOSPlatform("windows")]
internal sealed class TrayContext : ApplicationContext
{
    private readonly NotifyIcon _icon = new();
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _state = new() { Enabled = false };
    private readonly ToolStripMenuItem _files = new() { Enabled = false };
    private readonly ToolStripMenuItem _volumes = new() { Enabled = false };
    private readonly ToolStripMenuItem _checks = new() { Enabled = false };
    private readonly ToolStripMenuItem _problems = new();
    private readonly ToolStripMenuItem _pause = new();
    private readonly ToolStripMenuItem _log = new();
    private readonly ToolStripMenuItem _settings = new();
    private readonly ToolStripMenuItem _exit = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 5000 };
    private ServiceStatus? _status;
    private string? _iconState;
    private SettingsForm? _settingsForm;
    private ProblemsForm? _problemsForm;
    private long? _lastNotice;

    public TrayContext()
    {
        _menu.Items.AddRange([_state, _files, _checks, _volumes, new ToolStripSeparator(), _problems, _pause, _log, _settings,
            new ToolStripSeparator(), _exit]);
        _pause.Click += async (_, _) => await Ask(_status?.UserPaused == true ? "resume" : "pause");
        _problems.Click += (_, _) => OpenProblems();
        _icon.BalloonTipClicked += (_, _) => OpenProblems();
        _log.Click += (_, _) => OpenLog();
        _settings.Click += (_, _) => OpenSettings();
        _exit.Click += (_, _) => ExitThread();
        _icon.ContextMenuStrip = _menu;
        _icon.DoubleClick += (_, _) => OpenSettings();
        _icon.Visible = true;
        _timer.Tick += async (_, _) => await Refresh();
        _timer.Start();
        Show(null);
        _ = Refresh();
    }

    private async Task Ask(string command)
    {
        var response = await Pipe.AskAsync(new PipeRequest(command), TimeSpan.FromSeconds(5));
        Show(response?.Status);
    }

    private bool _asking;

    private async Task Refresh()
    {
        if (_asking)
            return; // a slow answer must not pile up questions
        _asking = true;
        try
        {
            var response = await Pipe.AskAsync(new PipeRequest("status"), TimeSpan.FromSeconds(15));
            Show(response?.Status);
        }
        finally
        {
            _asking = false;
        }
    }

    private void Show(ServiceStatus? status)
    {
        _status = status;
        _pause.Text = Text.Get(status?.UserPaused == true ? "tray.resume" : "tray.pause");
        _pause.Enabled = status is not null;
        _log.Text = Text.Get("tray.log");
        _settings.Text = Text.Get("tray.settings");
        _exit.Text = Text.Get("tray.exit");

        if (status is null)
        {
            _state.Text = Text.Get("state.offline");
            _files.Visible = _checks.Visible = _problems.Visible = _volumes.Visible = false;
            SetIcon("offline");
            _icon.Text = "MediaWizz – " + Text.Get("state.offline");
            return;
        }
        _state.Text = status.StateText;
        _files.Visible = _checks.Visible = _problems.Visible = true;
        _checks.Text = status.Hint ?? Text.Get("status.tocheck", status.ToCheck, status.BytesToCheck / 1e12);
        _problems.Text = Text.Get("tray.problems", status.Problems);
        _problems.Enabled = status.Problems > 0;
        ShowNotices(status);
        _files.Text = Text.Get("status.files", status.Files) + " · " + Text.Get("status.queue", status.Waiting);
        _volumes.Text = string.Join("  ·  ", status.Volumes.Select(v => Text.Get("status.volume", v.Name, v.Text)));
        _volumes.Visible = status.Volumes.Count > 0;
        SetIcon(status.State);
        var tip = $"MediaWizz – {status.StateText}\n{Text.Get("status.queue", status.Waiting)}";
        _icon.Text = tip.Length > 127 ? tip[..127] : tip;
    }

    /// <summary>Tells what is new since this tray icon started. After a restart of the service its count begins anew.</summary>
    private void ShowNotices(ServiceStatus status)
    {
        var last = status.Notices.Count > 0 ? status.Notices[^1].Id : 0;
        var since = _lastNotice is { } known && known <= last ? known : _lastNotice is null ? last : 0;
        _lastNotice = last;
        if (status.Notices.LastOrDefault(n => n.Id > since) is { } notice)
            _icon.ShowBalloonTip(8000, "MediaWizz", notice.Text, notice.IsProblem ? ToolTipIcon.Warning : ToolTipIcon.Info);
    }

    private void OpenProblems()
    {
        if (_problemsForm is { IsDisposed: false })
        {
            _problemsForm.Activate();
            return;
        }
        _problemsForm = new ProblemsForm();
        _problemsForm.Show();
    }

    private void OpenLog()
    {
        var folder = _status is { } s
            ? DataLocation.LogDirectory(s.DataDirectory)
            : DataLocation.LogDirectory(DataLocation.Resolve(null, Windows.WindowsPlatform.RegistryDataDirectory));
        var today = Path.Combine(folder, $"mediawizz-{DateTime.Now:yyyyMMdd}.log");
        var target = File.Exists(today) ? today : folder;
        if (File.Exists(target) || Directory.Exists(target))
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }

    private void OpenSettings()
    {
        if (_settingsForm is { IsDisposed: false })
        {
            _settingsForm.Activate();
            return;
        }
        _settingsForm = new SettingsForm();
        _settingsForm.Show();
    }

    /// <summary>The program icon with a dot: green working, grey idle, amber paused, red service missing.</summary>
    private void SetIcon(string state)
    {
        if (_iconState == state)
            return;
        _iconState = state;
        var colour = state switch
        {
            "running" => Color.FromArgb(46, 190, 80),
            "paused" => Color.FromArgb(240, 170, 10),
            "offline" => Color.FromArgb(225, 45, 55),
            _ => Color.FromArgb(150, 158, 168),
        };
        var size = SystemInformation.SmallIconSize;
        using var bitmap = new Bitmap(size.Width, size.Height);
        using (var icon = AppIcon.Get(size))
        using (var g = Graphics.FromImage(bitmap))
        {
            g.DrawIcon(icon, new Rectangle(Point.Empty, size));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var d = size.Width * 0.46f;
            var dot = new RectangleF(size.Width - d - 0.5f, size.Height - d - 0.5f, d, d);
            using var edge = new SolidBrush(Color.FromArgb(25, 30, 60));
            using var fill = new SolidBrush(colour);
            g.FillEllipse(edge, dot);
            g.FillEllipse(fill, RectangleF.Inflate(dot, -size.Width / 16f, -size.Width / 16f));
        }
        var handle = bitmap.GetHicon();
        var old = _icon.Icon;
        _icon.Icon = (Icon)Icon.FromHandle(handle).Clone();
        DestroyIcon(handle);
        old?.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        _icon.Visible = false;
        _icon.Dispose();
        base.ExitThreadCore();
    }
}
