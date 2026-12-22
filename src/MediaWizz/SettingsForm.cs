using System.Runtime.Versioning;
using MediaWizz.Windows;
using Word = MediaWizz.Tag; // every control has a Tag of its own

namespace MediaWizz.App;

/// <summary>
/// All settings in one window. The service owns the settings file: the window
/// asks it for the current settings and hands the changed ones back.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SettingsForm : Form
{
    private Settings _settings = new();
    private string _dataDirectory = "";

    private readonly ComboBox _language = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly TextBox _dataDir = new() { ReadOnly = true, Dock = DockStyle.Fill };
    private readonly ListBox _roots = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly TextBox _exclude = Lines();
    private readonly TextBox _extensions = new() { Dock = DockStyle.Fill };
    private readonly TextBox _folderFile = new() { Width = 260 };
    private readonly DataGridView _layouts = new()
    {
        Dock = DockStyle.Fill,
        AllowUserToResizeRows = false,
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
        RowHeadersWidth = 24,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
    };
    private readonly TextBox _parts = Lines();
    private readonly TextBox _testPath = new() { Dock = DockStyle.Fill };
    private readonly Label _testResult = new() { AutoSize = true, Dock = DockStyle.Fill };
    private readonly CheckBox _playback = Box("settings.check.playback");
    private readonly CheckBox _checksums = Box("settings.check.checksums");
    private readonly CheckBox _checksumStream = Box("settings.check.stream");
    private readonly CheckBox _checksumSfv = Box("settings.check.sfv");
    private readonly NumericUpDown _verify = Number(0, 36500);
    private readonly NumericUpDown _threads = Number(1, 64);
    private readonly TextBox _ffmpeg = new() { Dock = DockStyle.Fill };
    private readonly NumericUpDown _cpu = Number(5, 100);
    private readonly NumericUpDown _reads = Number(0, 1000, 1);
    private readonly NumericUpDown _resume = Number(0, 86400);
    private readonly TextBox _quiet = Lines();
    private readonly ComboBox _haConnection = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 340 };
    private readonly TextBox _haBroker = new() { Width = 340 };
    private readonly NumericUpDown _haPort = Number(1, 65535);
    private readonly CheckBox _haTls = Box("ha.tls");
    private readonly TextBox _haUser = new() { Width = 340 };
    private readonly TextBox _haPassword = new() { Width = 340, UseSystemPasswordChar = true };
    private readonly TextBox _haTopic = new() { Width = 340 };
    private readonly TextBox _haPrefix = new() { Width = 340 };
    private readonly CheckBox _haCommands = Box("ha.commands");
    private readonly TextBox _haUrl = new() { Dock = DockStyle.Fill };
    private readonly Label _haResult = new() { AutoSize = true, Anchor = AnchorStyles.Left, MaximumSize = new Size(600, 0) };
    private readonly DataGridView _words = new()
    {
        Dock = DockStyle.Fill,
        Height = 270,
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
        AllowUserToResizeRows = false,
        RowHeadersWidth = 24,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
    };
    private readonly CheckBox _column = Box("explorer.column");
    private readonly CheckBox _columnShown = Box("explorer.show");
    private readonly CheckBox _tagStream = Box("tags.stream");
    private readonly CheckBox _tagDescript = Box("tags.descript");
    private readonly ComboBox _nfo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 420 };
    private readonly Label _message = new() { AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Color.Firebrick };

    public SettingsForm()
    {
        Text = MediaWizz.Text.Get("settings.title");
        Icon = AppIcon.Window;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(760, 560);
        Size = new Size(900, 640);
        Font = SystemFonts.MessageBoxFont ?? Font;

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(Page("settings.general", General()));
        tabs.TabPages.Add(Page("settings.collection", Collection()));
        tabs.TabPages.Add(Page("layout.tab", Layouts()));
        tabs.TabPages.Add(Page("settings.check", CheckPage()));
        tabs.TabPages.Add(Page("settings.load", LoadPage()));
        tabs.TabPages.Add(Page("ha.tab", HomeAssistantPage()));
        tabs.TabPages.Add(Page("settings.tags", Tags()));
        tabs.TabPages.Add(Page("explorer.tab", ExplorerPage()));

        var save = new Button { Text = MediaWizz.Text.Get("settings.save"), AutoSize = true };
        var cancel = new Button { Text = MediaWizz.Text.Get("settings.cancel"), AutoSize = true, DialogResult = DialogResult.Cancel };
        save.Click += async (_, _) => await SaveAsync();
        cancel.Click += (_, _) => Close();
        AcceptButton = save;
        CancelButton = cancel;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        buttons.Controls.AddRange([cancel, save, _message]);

        Controls.Add(tabs);
        Controls.Add(buttons);
        Load += async (_, _) => await LoadAsync();
    }

    // ---- pages ------------------------------------------------------------

    private Control General()
    {
        _language.Items.AddRange([MediaWizz.Text.Get("settings.language.auto"), "Deutsch", "English"]);
        var grid = Grid(2);
        AddRow(grid, "settings.language", _language);
        AddRow(grid, "settings.datadir", _dataDir);
        return grid;
    }

    private Control Collection()
    {
        var grid = Grid(1);
        grid.Controls.Add(Caption("settings.roots"));
        var add = new Button { Text = MediaWizz.Text.Get("settings.add"), AutoSize = true };
        var remove = new Button { Text = MediaWizz.Text.Get("settings.remove"), AutoSize = true };
        add.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { UseDescriptionForTitle = true, Description = MediaWizz.Text.Get("settings.roots") };
            if (dialog.ShowDialog(this) == DialogResult.OK && !_roots.Items.Contains(dialog.SelectedPath))
                _roots.Items.Add(dialog.SelectedPath);
        };
        remove.Click += (_, _) =>
        {
            if (_roots.SelectedItem is { } item)
                _roots.Items.Remove(item);
        };
        var rootRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Height = 140 };
        rootRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        rootRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var rootButtons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };
        rootButtons.Controls.AddRange([add, remove]);
        rootRow.Controls.Add(_roots, 0, 0);
        rootRow.Controls.Add(rootButtons, 1, 0);
        grid.Controls.Add(rootRow);
        grid.Controls.Add(Caption("settings.exclude"));
        grid.Controls.Add(_exclude);
        grid.Controls.Add(Caption("settings.extensions"));
        grid.Controls.Add(_extensions);
        grid.Controls.Add(Caption("settings.folderfile"));
        grid.Controls.Add(_folderFile);
        return grid;
    }

    private Control Layouts()
    {
        _layouts.Columns.Add(new DataGridViewTextBoxColumn { Name = "pattern", HeaderText = MediaWizz.Text.Get("layout.pattern"), FillWeight = 60 });
        var kind = new DataGridViewComboBoxColumn
        {
            Name = "kind",
            HeaderText = MediaWizz.Text.Get("layout.kind"),
            FillWeight = 14,
            DisplayMember = "Text",
            ValueMember = "Value",
            DataSource = Enum.GetValues<ContentKind>().Select(k => new { Value = k, Text = MediaWizz.Text.Get("kind." + k) }).ToList(),
        };
        _layouts.Columns.Add(kind);
        _layouts.Columns.Add(new DataGridViewCheckBoxColumn { Name = "genre", HeaderText = MediaWizz.Text.Get("layout.genre"), FillWeight = 13 });
        _layouts.Columns.Add(new DataGridViewCheckBoxColumn { Name = "series", HeaderText = MediaWizz.Text.Get("layout.series"), FillWeight = 13 });
        _layouts.DataError += (_, e) => e.ThrowException = false;

        var up = new Button { Text = MediaWizz.Text.Get("layout.up"), AutoSize = true };
        var down = new Button { Text = MediaWizz.Text.Get("layout.down"), AutoSize = true };
        up.Click += (_, _) => MoveRow(-1);
        down.Click += (_, _) => MoveRow(1);

        var grid = Grid(1);
        grid.Controls.Add(new Label { Text = MediaWizz.Text.Get("layout.help"), AutoSize = true, MaximumSize = new Size(820, 0) });
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Height = 170 };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var moves = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };
        moves.Controls.AddRange([up, down]);
        table.Controls.Add(_layouts, 0, 0);
        table.Controls.Add(moves, 1, 0);
        grid.Controls.Add(table);
        grid.Controls.Add(Caption("layout.parts"));
        _parts.Height = 80;
        grid.Controls.Add(_parts);
        grid.Controls.Add(Caption("layout.test"));
        grid.Controls.Add(_testPath);
        grid.Controls.Add(_testResult);
        _testPath.TextChanged += (_, _) => TryLayout();
        _layouts.CellValueChanged += (_, _) => TryLayout();
        _parts.TextChanged += (_, _) => TryLayout();
        return grid;
    }

    private Control CheckPage()
    {
        var grid = Grid(2);
        foreach (var box in new[] { _playback, _checksums, _checksumStream, _checksumSfv })
        {
            if (box == _checksumStream || box == _checksumSfv)
                box.Margin = new Padding(24, 3, 3, 3);
            grid.Controls.Add(box);
            grid.SetColumnSpan(box, 2);
        }
        _checksums.CheckedChanged += (_, _) =>
            _checksumStream.Enabled = _checksumSfv.Enabled = _verify.Enabled = _checksums.Checked;
        _playback.CheckedChanged += (_, _) => _ffmpeg.Enabled = _threads.Enabled = _playback.Checked;
        AddRow(grid, "settings.check.verify", _verify);
        AddRow(grid, "settings.check.threads", _threads);
        var browse = new Button { Text = MediaWizz.Text.Get("settings.browse"), AutoSize = true };
        browse.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = "ffmpeg.exe|ffmpeg.exe", FileName = _ffmpeg.Text };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                _ffmpeg.Text = dialog.FileName;
        };
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.Controls.Add(_ffmpeg);
        row.Controls.Add(browse);
        AddRow(grid, "settings.check.ffmpeg", row);
        return grid;
    }

    private Control LoadPage()
    {
        var grid = Grid(2);
        AddRow(grid, "settings.cpu", _cpu);
        AddRow(grid, "settings.reads", _reads);
        AddRow(grid, "settings.resume", _resume);
        grid.Controls.Add(Caption("settings.quiet"));
        grid.SetColumnSpan(grid.Controls[^1], 2);
        _quiet.Height = 100;
        grid.Controls.Add(_quiet);
        grid.SetColumnSpan(_quiet, 2);
        return grid;
    }

    private Control HomeAssistantPage()
    {
        _haConnection.Items.AddRange([MediaWizz.Text.Get("ha.none"), MediaWizz.Text.Get("ha.mqtt"), MediaWizz.Text.Get("ha.webhook")]);
        var grid = Grid(2);
        AddRow(grid, "ha.connection", _haConnection);
        AddRow(grid, "ha.broker", _haBroker);
        AddRow(grid, "ha.port", _haPort);
        grid.Controls.Add(new Label());
        grid.Controls.Add(_haTls);
        AddRow(grid, "ha.user", _haUser);
        AddRow(grid, "ha.password", _haPassword);
        AddRow(grid, "ha.topic", _haTopic);
        AddRow(grid, "ha.prefix", _haPrefix);
        grid.Controls.Add(new Label());
        grid.Controls.Add(_haCommands);
        AddRow(grid, "ha.url", _haUrl);
        var test = new Button { Text = MediaWizz.Text.Get("ha.test"), AutoSize = true };
        test.Click += async (_, _) => await TestHomeAsync(test);
        grid.Controls.Add(test);
        grid.Controls.Add(_haResult);
        _haConnection.SelectedIndexChanged += (_, _) => ShowHomeFields();
        // The stored password never comes here. A click into the field starts a new one.
        _haPassword.Enter += (_, _) => _haPassword.SelectAll();
        foreach (var box in new[] { _haBroker, _haUser })
            box.TextChanged += (_, _) => AskPasswordAgain();
        _haPort.ValueChanged += (_, _) => AskPasswordAgain();
        _haTls.CheckedChanged += (_, _) => AskPasswordAgain();
        return grid;
    }

    private void ShowHomeFields()
    {
        var mqtt = _haConnection.SelectedIndex == 1;
        foreach (var control in new Control[] { _haBroker, _haPort, _haTls, _haUser, _haPassword, _haTopic, _haPrefix, _haCommands })
            control.Enabled = mqtt;
        _haUrl.Enabled = _haConnection.SelectedIndex == 2;
        _haResult.Text = "";
    }

    /// <summary>The service gives a stored password only to the broker and user it was entered for.</summary>
    private void AskPasswordAgain()
    {
        if (_filling || _haPassword.Text != HomeAssistantSettings.Hidden)
            return;
        _haPassword.Text = "";
        _haResult.Text = MediaWizz.Text.Get("ha.password.again");
    }

    private async Task TestHomeAsync(Button button)
    {
        if (_haConnection.SelectedIndex <= 0)
            return;
        button.Enabled = false;
        _haResult.ForeColor = SystemColors.ControlText;
        _haResult.Text = MediaWizz.Text.Get("ha.testing");
        var response = await Pipe.AskAsync(new PipeRequest("homeassistant.test", Collect()), TimeSpan.FromSeconds(25));
        _haResult.ForeColor = response is { Ok: true } ? Color.DarkGreen : Color.Firebrick;
        _haResult.Text = response is null ? MediaWizz.Text.Get("ha.timeout")
            : response.Ok ? MediaWizz.Text.Get("ha.works") : response.Error ?? "";
        button.Enabled = true;
    }

    private Control Tags()
    {
        _words.Columns.Add(new DataGridViewTextBoxColumn { Name = "name", HeaderText = MediaWizz.Text.Get("tags.name"), FillWeight = 30 });
        _words.Columns.Add(new DataGridViewComboBoxColumn
        {
            Name = "kind",
            HeaderText = MediaWizz.Text.Get("tags.kind"),
            FillWeight = 20,
            DisplayMember = "Text",
            ValueMember = "Value",
            DataSource = Enum.GetValues<TagKind>().Select(k => new { Value = k, Text = MediaWizz.Text.Get("kind." + k) }).ToList(),
        });
        _words.Columns.Add(new DataGridViewTextBoxColumn { Name = "parent", HeaderText = MediaWizz.Text.Get("tags.parent"), FillWeight = 22 });
        _words.Columns.Add(new DataGridViewTextBoxColumn { Name = "synonyms", HeaderText = MediaWizz.Text.Get("tags.synonyms"), FillWeight = 32 });
        _words.Columns.Add(new DataGridViewTextBoxColumn { Name = "files", HeaderText = MediaWizz.Text.Get("tags.count"), FillWeight = 10, ReadOnly = true, ValueType = typeof(long) });
        _words.DataError += (_, e) => e.ThrowException = false;
        _words.DefaultValuesNeeded += (_, e) => e.Row.Cells["kind"].Value = TagKind.Free;
        _nfo.Items.AddRange([MediaWizz.Text.Get("nfo.off"), MediaWizz.Text.Get("nfo.update"), MediaWizz.Text.Get("nfo.create")]);

        var grid = Grid(1);
        grid.Controls.Add(new Label { Text = MediaWizz.Text.Get("tags.help"), AutoSize = true, MaximumSize = new Size(820, 0) });
        grid.Controls.Add(_words);
        var suggest = new Button { Text = MediaWizz.Text.Get("tags.suggest"), AutoSize = true };
        suggest.Click += async (_, _) => await SuggestAsync();
        grid.Controls.Add(suggest);
        grid.Controls.Add(_tagStream);
        grid.Controls.Add(_tagDescript);
        grid.Controls.Add(Caption("tags.nfo"));
        grid.Controls.Add(_nfo);
        return grid;
    }

    private Control ExplorerPage()
    {
        var grid = Grid(1);
        grid.Controls.Add(new Label { Text = MediaWizz.Text.Get("explorer.help"), AutoSize = true, MaximumSize = new Size(820, 0), Margin = new Padding(3, 3, 3, 10) });
        grid.Controls.Add(_column);
        _columnShown.Margin = new Padding(24, 3, 3, 3);
        grid.Controls.Add(_columnShown);
        _column.Checked = ShellColumn.IsEnabled;
        _columnShown.Checked = ExplorerView.IsEnabled;
        _columnShown.Enabled = _column.Checked;
        _column.CheckedChanged += (_, _) =>
        {
            _columnShown.Enabled = _column.Checked;
            if (!_column.Checked)
                _columnShown.Checked = false;
        };
        return grid;
    }

    /// <summary>The column is for all users and needs an administrator, so mwz does that with a prompt of Windows. Null when all went well.</summary>
    private async Task<string?> ApplyExplorerAsync(IReadOnlyCollection<string> roots)
    {
        var changed = false;
        try
        {
            if (_column.Checked != ShellColumn.IsEnabled)
            {
                var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "mwz.exe"), ["explorer", _column.Checked ? "on" : "off"])
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                };
                using var process = System.Diagnostics.Process.Start(start)!;
                await process.WaitForExitAsync();
                if (_column.Checked != ShellColumn.IsEnabled)
                    return MediaWizz.Text.Get("explorer.failed", process.ExitCode);
                changed = true;
            }
            if (_columnShown.Checked != ExplorerView.IsEnabled)
            {
                if (_columnShown.Checked)
                    await Task.Run(() => ExplorerView.Enable(roots));
                else
                    ExplorerView.Disable();
                changed = true;
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return MediaWizz.Text.Get("explorer.failed", e.Message);
        }
        if (changed && MessageBox.Show(this, MediaWizz.Text.Get("explorer.restart.ask"), "MediaWizz", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            await Task.Run(ExplorerView.RestartExplorer);
        return null;
    }

    private async Task SuggestAsync()
    {
        var response = await Pipe.AskAsync(new PipeRequest("tags.suggest"), TimeSpan.FromSeconds(60));
        var known = new Vocabulary(CollectWords());
        foreach (var genre in (response?.TagCounts ?? []).Where(g => known.Find(g.Tag) is null))
            _words.Rows.Add(genre.Tag, TagKind.Genre, "", "", 0L);
    }

    private List<TagEntry> CollectWords() =>
        _words.Rows.Cast<DataGridViewRow>().Where(r => !r.IsNewRow)
            .Select(r =>
            {
                var entry = new TagEntry
                {
                    Name = Word.Clean(r.Cells["name"].Value as string),
                    Kind = r.Cells["kind"].Value is TagKind k ? k : TagKind.Free,
                    Parent = Word.Clean(r.Cells["parent"].Value as string),
                    Synonyms = Word.Split(r.Cells["synonyms"].Value as string),
                };
                if (r.Tag is string old && !Word.Same(old, entry.Name))
                    entry.Synonyms.Add(old); // renamed: whoever types the old name still finds it
                return entry;
            })
            .Where(e => e.Name.Length > 0).ToList();

    /// <summary>Rows whose name was changed; the files have to follow.</summary>
    private IEnumerable<(string Old, string New)> Renamed() =>
        _words.Rows.Cast<DataGridViewRow>().Where(r => !r.IsNewRow && r.Tag is string)
            .Select(r => ((string)r.Tag!, Word.Clean(r.Cells["name"].Value as string)))
            .Where(r => r.Item2.Length > 0 && r.Item1 != r.Item2);

    // ---- data -------------------------------------------------------------

    private async Task LoadAsync()
    {
        var response = await Pipe.AskAsync(new PipeRequest("settings.get"), TimeSpan.FromSeconds(5));
        var status = await Pipe.AskAsync(new PipeRequest("status"), TimeSpan.FromSeconds(5));
        if (response?.Settings is null)
        {
            _message.Text = MediaWizz.Text.Get("settings.noservice");
            AcceptButton = null;
            return;
        }
        _settings = response.Settings;
        var used = await Pipe.AskAsync(new PipeRequest("tags.list"), TimeSpan.FromSeconds(30));
        _used = (used?.TagCounts ?? []).ToDictionary(t => t.Tag, t => t.Files, StringComparer.OrdinalIgnoreCase);
        _dataDirectory = status?.Status?.DataDirectory ?? "";
        Fill();
    }

    private bool _filling;
    private Dictionary<string, long> _used = [];

    private void Fill()
    {
        _filling = true;
        _language.SelectedIndex = _settings.Language switch { "de" => 1, "en" => 2, _ => 0 };
        _dataDir.Text = _dataDirectory;
        _roots.Items.Clear();
        _roots.Items.AddRange(_settings.Roots.Cast<object>().ToArray());
        _exclude.Lines = _settings.Exclude.ToArray();
        _extensions.Text = string.Join(" ", _settings.Extensions);
        _folderFile.Text = _settings.FolderFile;
        _layouts.Rows.Clear();
        foreach (var l in _settings.Layouts)
            _layouts.Rows.Add(l.Pattern, l.Kind, l.GenreAsTag, l.SeriesAsTag);
        _parts.Lines = _settings.PartFolders.ToArray();
        _playback.Checked = _settings.Check.Playback;
        _checksums.Checked = _settings.Check.Checksums;
        _checksumStream.Checked = _settings.Check.ChecksumStream;
        _checksumSfv.Checked = _settings.Check.ChecksumSfv;
        _verify.Value = Math.Clamp(_settings.Check.VerifyAfterDays, 0, 36500);
        _threads.Value = Math.Clamp(_settings.Check.Threads, 1, 64);
        _ffmpeg.Text = _settings.Check.Ffmpeg;
        _checksumStream.Enabled = _checksumSfv.Enabled = _verify.Enabled = _checksums.Checked;
        _ffmpeg.Enabled = _threads.Enabled = _playback.Checked;
        _cpu.Value = Math.Clamp(_settings.Load.CpuLimitPercent, 5, 100);
        _reads.Value = (decimal)Math.Clamp(_settings.Load.ForeignReadLimitMbPerSecond, 0, 1000);
        _resume.Value = Math.Clamp(_settings.Load.ResumeAfterSeconds, 0, 86400);
        _quiet.Lines = _settings.Load.QuietHours.ToArray();
        var home = _settings.HomeAssistant;
        _haConnection.SelectedIndex = (int)home.Connection;
        _haBroker.Text = home.Broker;
        _haPort.Value = Math.Clamp(home.Port, 1, 65535);
        _haTls.Checked = home.Tls;
        _haUser.Text = home.User;
        _haPassword.Text = home.Password;
        _haTopic.Text = home.Topic;
        _haPrefix.Text = home.DiscoveryPrefix;
        _haCommands.Checked = home.Commands;
        _haUrl.Text = home.WebhookUrl;
        ShowHomeFields();
        _words.Rows.Clear();
        foreach (var e in _settings.Tags.Vocabulary)
            _words.Rows[_words.Rows.Add(e.Name, e.Kind, e.Parent, string.Join(", ", e.Synonyms), _used.GetValueOrDefault(e.Name))].Tag = e.Name;
        _tagStream.Checked = _settings.Tags.Stream;
        _tagDescript.Checked = _settings.Tags.Descript;
        _nfo.SelectedIndex = (int)_settings.Tags.Nfo;
        _filling = false;
    }

    private Settings Collect()
    {
        // A copy, so that a failed save leaves the loaded settings untouched.
        var s = System.Text.Json.JsonSerializer.Deserialize<Settings>(
            System.Text.Json.JsonSerializer.Serialize(_settings, Pipe.Json), Pipe.Json) ?? new Settings();
        s.Language = _language.SelectedIndex switch { 1 => "de", 2 => "en", _ => "auto" };
        s.Roots = _roots.Items.Cast<string>().ToList();
        s.Exclude = _exclude.Lines.ToList();
        s.Extensions = _extensions.Text.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries).ToList();
        s.FolderFile = _folderFile.Text;
        s.Layouts = CollectLayouts();
        s.PartFolders = _parts.Lines.ToList();
        s.Check.Playback = _playback.Checked;
        s.Check.Checksums = _checksums.Checked;
        s.Check.ChecksumStream = _checksumStream.Checked;
        s.Check.ChecksumSfv = _checksumSfv.Checked;
        s.Check.VerifyAfterDays = (int)_verify.Value;
        s.Check.Threads = (int)_threads.Value;
        s.Check.Ffmpeg = _ffmpeg.Text;
        s.Load.CpuLimitPercent = (int)_cpu.Value;
        s.Load.ForeignReadLimitMbPerSecond = (double)_reads.Value;
        s.Load.ResumeAfterSeconds = (int)_resume.Value;
        s.Load.QuietHours = _quiet.Lines.ToList();
        s.Tags = new TagSettings
        {
            Vocabulary = CollectWords(),
            Stream = _tagStream.Checked,
            Descript = _tagDescript.Checked,
            Nfo = (NfoMode)Math.Max(0, _nfo.SelectedIndex),
        };
        s.HomeAssistant = new HomeAssistantSettings
        {
            Connection = (HomeConnection)Math.Max(0, _haConnection.SelectedIndex),
            Broker = _haBroker.Text,
            Port = (int)_haPort.Value,
            Tls = _haTls.Checked,
            User = _haUser.Text,
            Password = _haPassword.Text,
            Topic = _haTopic.Text,
            DiscoveryPrefix = _haPrefix.Text,
            Commands = _haCommands.Checked,
            WebhookUrl = _haUrl.Text,
        };
        return s;
    }

    private List<Layout> CollectLayouts() =>
        _layouts.Rows.Cast<DataGridViewRow>()
            .Where(r => !r.IsNewRow && r.Cells["pattern"].Value is string p && p.Trim().Length > 0)
            .Select(r => new Layout
            {
                Pattern = (r.Cells["pattern"].Value as string ?? "").Trim(),
                Kind = r.Cells["kind"].Value is ContentKind k ? k : ContentKind.Movie,
                GenreAsTag = r.Cells["genre"].Value is true,
                SeriesAsTag = r.Cells["series"].Value is true,
            })
            .ToList();

    private async Task SaveAsync()
    {
        var settings = Collect();
        var problems = settings.Normalise();
        if (problems.Count > 0)
        {
            _message.Text = MediaWizz.Text.Get("settings.invalid", string.Join("; ", problems));
            return;
        }
        // Words that came in while this window was open must not get lost.
        var current = await Pipe.AskAsync(new PipeRequest("settings.get"), TimeSpan.FromSeconds(10));
        var before = new Vocabulary(_settings.Tags.Vocabulary);
        var mine = new Vocabulary(settings.Tags.Vocabulary);
        settings.Tags.Vocabulary.AddRange((current?.Settings?.Tags.Vocabulary ?? [])
            .Where(e => before.Find(e.Name) is null && mine.Find(e.Name) is null));
        foreach (var (old, name) in Renamed())
        {
            var renamed = await Pipe.AskAsync(new PipeRequest("tags.rename", Remove: [old], Add: [name]), TimeSpan.FromMinutes(5));
            if (renamed is not { Ok: true })
            {
                _message.Text = renamed?.Error ?? MediaWizz.Text.Get("settings.noservice");
                return;
            }
        }
        foreach (var row in _words.Rows.Cast<DataGridViewRow>().Where(r => r.Tag is string))
            row.Tag = Word.Clean(row.Cells["name"].Value as string); // a second attempt must not rename again
        var response = await Pipe.AskAsync(new PipeRequest("settings.save", settings), TimeSpan.FromSeconds(10));
        if (response is null)
        {
            _message.Text = MediaWizz.Text.Get("settings.noservice");
            return;
        }
        if (!response.Ok)
        {
            _message.Text = MediaWizz.Text.Get("settings.invalid", response.Error ?? "");
            return;
        }
        MediaWizz.Text.Use(settings.Language);
        if (await ApplyExplorerAsync(settings.Roots) is { } problem)
        {
            _message.Text = problem;
            return;
        }
        Close();
    }

    private void TryLayout()
    {
        var path = _testPath.Text.Trim();
        if (path.Length == 0)
        {
            _testResult.Text = "";
            return;
        }
        var layouts = CollectLayouts();
        var invalid = layouts.Select(FolderLayout.Validate).OfType<string>().FirstOrDefault();
        if (invalid is not null)
        {
            _testResult.Text = invalid;
            return;
        }
        var match = new FolderLayout(layouts, _parts.Lines).Match(path);
        if (match is null)
        {
            _testResult.Text = MediaWizz.Text.Get("layout.none");
            return;
        }
        var values = string.Join(", ", match.Values.Select(v => $"<{v.Key}> = {v.Value}"));
        if (match.PartFolder is not null)
            values += $", part = {match.PartFolder}";
        var tags = string.Join(", ", match.AutomaticTags());
        if (tags.Length > 0)
            values += $"; tags: {tags}";
        _testResult.Text = MediaWizz.Text.Get("layout.match", match.Layout.Pattern, values);
    }

    private void MoveRow(int step)
    {
        if (_layouts.CurrentRow is not { IsNewRow: false } row)
            return;
        var index = row.Index;
        var target = index + step;
        if (target < 0 || target >= _layouts.Rows.Count - (_layouts.AllowUserToAddRows ? 1 : 0))
            return;
        _layouts.Rows.RemoveAt(index);
        _layouts.Rows.Insert(target, row);
        _layouts.CurrentCell = _layouts.Rows[target].Cells[0];
    }

    // ---- helpers ----------------------------------------------------------

    private static TabPage Page(string key, Control content)
    {
        var page = new TabPage(MediaWizz.Text.Get(key)) { Padding = new Padding(10), AutoScroll = true };
        page.Controls.Add(content);
        return page;
    }

    private static TableLayoutPanel Grid(int columns)
    {
        var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = columns };
        for (var i = 0; i < columns; i++)
            grid.ColumnStyles.Add(new ColumnStyle(i == columns - 1 ? SizeType.Percent : SizeType.AutoSize, 100));
        return grid;
    }

    private static void AddRow(TableLayoutPanel grid, string key, Control control)
    {
        grid.Controls.Add(Caption(key));
        grid.Controls.Add(control);
    }

    private static Label Caption(string key) =>
        new() { Text = MediaWizz.Text.Get(key), AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 3, 3) };

    private static TextBox Lines() =>
        new() { Multiline = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Height = 90, AcceptsReturn = true };

    private static CheckBox Box(string key) => new() { Text = MediaWizz.Text.Get(key), AutoSize = true };

    private static NumericUpDown Number(int min, int max, int decimals = 0) =>
        new() { Minimum = min, Maximum = max, DecimalPlaces = decimals, Width = 100, Increment = decimals > 0 ? 0.5m : 1 };
}
