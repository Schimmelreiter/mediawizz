using System.Runtime.Versioning;
using Word = MediaWizz.Tag; // every control has a Tag of its own

namespace MediaWizz.App;

/// <summary>
/// Tags of the selected files. Type to filter the vocabulary, Enter ticks the
/// first match. A filled box means that only some of the files have the tag.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class TagForm : Form
{
    private readonly IReadOnlyList<string> _paths;
    private readonly Dictionary<string, CheckState> _before = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CheckState> _now = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _fresh = new(StringComparer.OrdinalIgnoreCase);
    private List<TagEntry> _vocabulary = [];
    private Dictionary<string, long> _used = new(StringComparer.OrdinalIgnoreCase);
    private bool _filling;

    private readonly Label _files = new() { AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(3, 3, 3, 8) };
    private readonly Label _automatic = new() { AutoSize = true, MaximumSize = new Size(560, 0), ForeColor = SystemColors.GrayText };
    private readonly TextBox _filter = new() { Dock = DockStyle.Fill, PlaceholderText = MediaWizz.Text.Get("tags.filter") };
    private readonly CheckedListBox _list = new() { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false };
    private readonly Label _chosen = new() { AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(3, 8, 3, 3) };
    private readonly Button _add = new() { AutoSize = true, Visible = false };
    private readonly Button _save = new() { Text = MediaWizz.Text.Get("settings.save"), AutoSize = true, Enabled = false };
    private readonly Label _message = new() { AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Color.Firebrick, MaximumSize = new Size(360, 0) };

    private sealed record Row(string Tag, string Text)
    {
        public override string ToString() => Text;
    }

    public TagForm(IReadOnlyList<string> paths)
    {
        _paths = paths;
        Text = MediaWizz.Text.Get("tags.title");
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(480, 460);
        Size = new Size(620, 680);
        Font = SystemFonts.MessageBoxFont ?? Font;
        KeyPreview = true;

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(10) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var control in new Control[] { _files, _automatic, _filter, _add, _list, _chosen })
        {
            grid.RowStyles.Add(control == _list ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            // Each in a row of its own: a hidden control would otherwise shift the rows below it.
            grid.Controls.Add(control, 0, grid.RowStyles.Count - 1);
        }
        var cancel = new Button { Text = MediaWizz.Text.Get("settings.cancel"), AutoSize = true, DialogResult = DialogResult.Cancel };
        cancel.Click += (_, _) => Close();
        CancelButton = cancel;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        buttons.Controls.AddRange([cancel, _save, _message]);
        Controls.Add(grid);
        Controls.Add(buttons);

        _filter.TextChanged += (_, _) => ShowList();
        _filter.KeyDown += FilterKey;
        _list.ItemCheck += (_, e) =>
        {
            if (_filling)
                return;
            _now[((Row)_list.Items[e.Index]).Tag] = e.NewValue;
            ShowChosen();
        };
        _add.Click += (_, _) => AddWord();
        _save.Click += async (_, _) => await SaveAsync();
        KeyDown += async (_, e) =>
        {
            if (e is { Control: true, KeyCode: Keys.S } or { Control: true, KeyCode: Keys.Enter } && _save.Enabled)
            {
                e.SuppressKeyPress = true;
                await SaveAsync();
            }
        };
        Load += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        _files.Text = _paths.Count == 1 ? _paths[0] : MediaWizz.Text.Get("tags.selected", _paths.Count);
        var edit = await Pipe.AskAsync(new PipeRequest("tags.edit", Paths: _paths), TimeSpan.FromSeconds(60));
        var settings = await Pipe.AskAsync(new PipeRequest("settings.get"), TimeSpan.FromSeconds(15));
        var used = await Pipe.AskAsync(new PipeRequest("tags.list"), TimeSpan.FromSeconds(30));
        if (edit is not { Ok: true, TagCounts: { } counts } || settings?.Settings is null)
        {
            _message.Text = edit?.Error ?? MediaWizz.Text.Get("cli.noservice");
            _filter.Enabled = _list.Enabled = false;
            return;
        }
        _vocabulary = settings.Settings.Tags.Vocabulary;
        _used = (used?.TagCounts ?? []).ToDictionary(t => t.Tag, t => t.Files, StringComparer.OrdinalIgnoreCase);
        if (_paths.Count > 1 || edit.Count > 1)
            _files.Text += "  –  " + MediaWizz.Text.Get("tags.files", edit.Count);
        var automatic = edit.Files?.FirstOrDefault()?.Automatic ?? [];
        _automatic.Text = automatic.Count > 0 ? MediaWizz.Text.Get("tags.automatic", string.Join(", ", automatic)) : "";
        _automatic.Visible = automatic.Count > 0;
        foreach (var t in counts)
            _before[t.Tag] = _now[t.Tag] = t.Files == edit.Count ? CheckState.Checked : CheckState.Indeterminate;
        _save.Enabled = true;
        ShowList();
        ShowChosen();
        _filter.Focus();
    }

    /// <summary>Everything that can be ticked: those of the files first, then the most used.</summary>
    private void ShowList()
    {
        var word = Word.Clean(_filter.Text);
        var entries = _vocabulary.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
        bool Fits(string tag) => word.Length == 0 || tag.Contains(word, StringComparison.CurrentCultureIgnoreCase)
            || (entries.TryGetValue(tag, out var e) && e.Synonyms.Any(s => s.Contains(word, StringComparison.CurrentCultureIgnoreCase)));
        string Describe(string tag)
        {
            if (_fresh.Contains(tag))
                return $"{tag}   ({MediaWizz.Text.Get("tags.new")})";
            if (!entries.TryGetValue(tag, out var e))
                return $"{tag}   ({MediaWizz.Text.Get("tags.free")})";
            var more = new List<string>();
            if (e.Kind != TagKind.Free)
                more.Add(MediaWizz.Text.Get("kind." + e.Kind));
            if (e.Parent.Length > 0)
                more.Add(e.Parent);
            if (e.Synonyms.Count > 0)
                more.Add("= " + string.Join(", ", e.Synonyms));
            return more.Count > 0 ? $"{tag}   ({string.Join("; ", more)})" : tag;
        }
        var tags = Word.Distinct(_before.Keys.Concat(_fresh).Concat(entries.Keys)).Where(Fits)
            .OrderByDescending(t => word.Length > 0 && t.StartsWith(word, StringComparison.CurrentCultureIgnoreCase))
            .ThenByDescending(t => word.Length == 0 && (_before.ContainsKey(t) || _fresh.Contains(t)))
            .ThenByDescending(t => _used.GetValueOrDefault(t))
            .ThenBy(t => t, StringComparer.CurrentCultureIgnoreCase);
        _filling = true;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var tag in tags)
            _list.Items.Add(new Row(tag, Describe(tag)), _now.GetValueOrDefault(tag));
        _list.EndUpdate();
        _filling = false;
        _add.Visible = word.Length > 0 && new Vocabulary(_vocabulary).Find(word) is null && !_fresh.Contains(word) && !_before.ContainsKey(word);
        _add.Text = MediaWizz.Text.Get("tags.add", word);
    }

    private void ShowChosen()
    {
        var on = _now.Where(t => t.Value != CheckState.Unchecked).Select(t => t.Value == CheckState.Checked ? t.Key : $"({t.Key})").ToList();
        _chosen.Text = MediaWizz.Text.Get("tags.chosen", on.Count > 0 ? string.Join(", ", on) : "–");
    }

    private void FilterKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Down && _list.Items.Count > 0)
        {
            _list.Focus();
            _list.SelectedIndex = 0;
            e.SuppressKeyPress = true;
        }
        else if (e is { KeyCode: Keys.Enter, Control: false })
        {
            e.SuppressKeyPress = true;
            if (Word.Clean(_filter.Text).Length == 0)
                return;
            // Never create a tag by Enter alone: that is how typing errors came in.
            if (_list.Items.Count == 0)
            {
                _add.Focus();
                return;
            }
            var tag = ((Row)_list.Items[0]).Tag;
            _now[tag] = _now.GetValueOrDefault(tag) == CheckState.Checked ? CheckState.Unchecked : CheckState.Checked;
            _filter.Clear();
            ShowList();
            ShowChosen();
        }
    }

    private void AddWord()
    {
        var word = Word.Clean(_filter.Text);
        if (word.Length == 0)
            return;
        _fresh.Add(word);
        _now[word] = CheckState.Checked;
        _filter.Clear();
        ShowList();
        ShowChosen();
        _filter.Focus();
    }

    private async Task SaveAsync()
    {
        var add = _now.Where(t => t.Value == CheckState.Checked && _before.GetValueOrDefault(t.Key) != CheckState.Checked).Select(t => t.Key).ToList();
        var remove = _now.Where(t => t.Value == CheckState.Unchecked && _before.ContainsKey(t.Key)).Select(t => t.Key).ToList();
        if (add.Count + remove.Count > 0)
        {
            _save.Enabled = false;
            var response = await Pipe.AskAsync(new PipeRequest("tags.change", Paths: _paths, Add: add, Remove: remove, New: add.Any(_fresh.Contains)), TimeSpan.FromMinutes(5));
            if (response is not { Ok: true })
            {
                _message.Text = response?.Error ?? MediaWizz.Text.Get("cli.noservice");
                _save.Enabled = true;
                return;
            }
        }
        Close();
    }
}
