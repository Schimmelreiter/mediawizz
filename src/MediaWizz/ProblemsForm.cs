using System.Diagnostics;
using System.Runtime.Versioning;

namespace MediaWizz.App;

/// <summary>The files with faults, with what can be done about them.</summary>
[SupportedOSPlatform("windows")]
internal sealed class ProblemsForm : Form
{
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false };
    private readonly Button _show = Button("problems.show");
    private readonly Button _again = Button("problems.again");
    private readonly Button _accept = Button("problems.accept");
    private readonly Label _message = new() { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(8) };

    public ProblemsForm()
    {
        Text = MediaWizz.Text.Get("problems.title");
        Icon = AppIcon.Window;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1100, 600);
        Font = SystemFonts.MessageBoxFont ?? Font;
        _list.Columns.Add(MediaWizz.Text.Get("problems.kind"), 200);
        _list.Columns.Add(MediaWizz.Text.Get("problems.file"), 520);
        _list.Columns.Add(MediaWizz.Text.Get("problems.detail"), 340);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8) };
        buttons.Controls.AddRange([_show, _again, _accept, _message]);
        Controls.Add(_list);
        Controls.Add(buttons);

        _list.SelectedIndexChanged += (_, _) => Enable();
        _list.DoubleClick += (_, _) => ShowFile();
        _show.Click += (_, _) => ShowFile();
        _again.Click += async (_, _) => await ForSelected("check", _ => true);
        _accept.Click += async (_, _) => await ForSelected("accept", CanAccept);
        Load += async (_, _) => await Fill();
        Enable();
    }

    private static Button Button(string key) => new() { Text = MediaWizz.Text.Get(key), AutoSize = true };

    private static bool CanAccept(Problem p) => p.Kind is "mismatch" or "corrupt";

    private IEnumerable<Problem> Selected => _list.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<Problem>();

    private void Enable()
    {
        _show.Enabled = _list.SelectedItems.Count == 1;
        _again.Enabled = _list.SelectedItems.Count > 0;
        _accept.Enabled = Selected.Any(CanAccept);
    }

    private async Task Fill()
    {
        var response = await Pipe.AskAsync(new PipeRequest("problems"), TimeSpan.FromSeconds(30));
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var p in response?.Problems ?? [])
            _list.Items.Add(new ListViewItem([MediaWizz.Text.Get("problem." + p.Kind), p.Path, p.Detail]) { Tag = p });
        _list.EndUpdate();
        _message.Text = response?.Problems is null ? MediaWizz.Text.Get("cli.noservice")
            : _list.Items.Count == 0 ? MediaWizz.Text.Get("problems.none") : "";
        Enable();
    }

    private void ShowFile()
    {
        if (Selected.FirstOrDefault() is { } p)
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{p.Path}\"") { UseShellExecute = true });
    }

    private async Task ForSelected(string command, Func<Problem, bool> suits)
    {
        string? error = null;
        var count = 0;
        foreach (var p in Selected.Where(suits).ToList())
        {
            var response = await Pipe.AskAsync(new PipeRequest(command, Path: p.Path), TimeSpan.FromSeconds(20));
            if (response is { Ok: true })
                count += response.Count;
            else
                error = response?.Error ?? MediaWizz.Text.Get("cli.noservice");
        }
        await Fill();
        _message.Text = error ?? MediaWizz.Text.Get(command == "check" ? "check.requested" : "check.accepted", count);
    }
}
