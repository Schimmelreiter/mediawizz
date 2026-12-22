using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using MediaWizz.Windows;
using Microsoft.Win32;

namespace MediaWizz.Cli;

/// <summary>mwz – the MediaWizz command line. Commands and options are English; output follows the Windows language.</summary>
[SupportedOSPlatform("windows")]
internal static class Program
{
    private const string ServiceName = "MediaWizz";
    private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    private static async Task<int> Main(string[] args)
    {
        Text.Use(null);
        var command = args.FirstOrDefault()?.ToLowerInvariant();
        try
        {
            return command switch
            {
                null or "help" or "-h" or "--help" or "/?" => Usage(),
                "version" or "--version" => Print(Engine.Version),
                "status" => await Status(),
                "pause" => await Simple("pause", "cli.paused"),
                "resume" => await Simple("resume", "cli.resumed"),
                "check" => await Send("check", args.ElementAtOrDefault(1), r => Text.Get("check.requested", r.Count)),
                "accept" => await Send("accept", args.ElementAtOrDefault(1), _ => Text.Get("check.accepted")),
                "problems" => await Problems(),
                "tags" => await ShowTags(args.ElementAtOrDefault(1)),
                "tag" or "untag" => await ChangeTags(command, args),
                "retag" => await Tags(new PipeRequest("tags.rename", Remove: args.Skip(1).Take(1).ToList(), Add: args.Skip(2).Take(1).ToList())),
                "find" => await List(new PipeRequest("tags.find", Path: args.ElementAtOrDefault(1) ?? "")),
                "import-tags" => await Tags(new PipeRequest("tags.import", Path: Path.GetFullPath(args.ElementAtOrDefault(1) ?? "."))),
                "write-tags" => await Tags(new PipeRequest("tags.write", Path: Path.GetFullPath(args.ElementAtOrDefault(1) ?? "."))),
                "explorer" => await Explorer(args.Skip(1).Select(a => a.ToLowerInvariant()).ToArray(), args.ElementAtOrDefault(2)),
                "settings" => Print(DataLocation.SettingsFile(DataLocation.Resolve(Option(args, "--data"), WindowsPlatform.RegistryDataDirectory))),
                "install" => Install(args, Option(args, "--data")),
                "uninstall" => Uninstall(),
                _ => Fail(Text.Get("cli.unknown", command) + Environment.NewLine + Environment.NewLine + Text.Get("cli.usage")),
            };
        }
        catch (Exception e)
        {
            return Fail(Text.Get("cli.failed", e.Message));
        }
    }

    private static int Usage() => Print(Text.Get("cli.usage"));

    private static int Print(string text)
    {
        Console.WriteLine(text);
        return 0;
    }

    private static int Fail(string text)
    {
        Console.Error.WriteLine(text);
        return 1;
    }

    private static string? Option(string[] args, string name)
    {
        var i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static async Task<int> Status()
    {
        var response = await Pipe.AskAsync(new PipeRequest("status"), TimeSpan.FromSeconds(15));
        if (response?.Status is not { } s)
            return Fail(Text.Get("cli.noservice"));
        Console.WriteLine($"MediaWizz {s.Version}: {s.StateText}");
        Console.WriteLine(Text.Get("status.files", s.Files));
        Console.WriteLine(Text.Get("status.queue", s.Waiting));
        Console.WriteLine(Text.Get("status.tocheck", s.ToCheck, s.BytesToCheck / 1e12));
        Console.WriteLine(Text.Get("status.problems", s.Problems));
        if (s.Hint is { } hint)
            Console.WriteLine(hint);
        foreach (var v in s.Volumes)
            Console.WriteLine("  " + Text.Get("status.volume", $"{v.Name} ({v.Mount})", v.Text));
        if (s.HomeAssistant is { } home)
            Console.WriteLine($"Home Assistant: {home}");
        Console.WriteLine($"{Text.Get("settings.datadir")}: {s.DataDirectory}");
        if (s.RecentEvents.Count > 0)
        {
            Console.WriteLine();
            foreach (var e in s.RecentEvents)
                Console.WriteLine("  " + e);
        }
        return 0;
    }

    private static async Task<int> Send(string command, string? path, Func<PipeResponse, string> done)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Fail(Text.Get("cli.usage"));
        var response = await Pipe.AskAsync(new PipeRequest(command, Path: Path.GetFullPath(path)), TimeSpan.FromSeconds(30));
        if (response is null)
            return Fail(Text.Get("cli.noservice"));
        return response.Ok ? Print(done(response)) : Fail(response.Error ?? "");
    }

    private static async Task<int> Problems()
    {
        var response = await Pipe.AskAsync(new PipeRequest("problems"), TimeSpan.FromSeconds(30));
        if (response?.Problems is not { } list)
            return Fail(Text.Get("cli.noservice"));
        foreach (var p in list)
            Console.WriteLine($"{Text.Get("problem." + p.Kind)}\t{p.Path}\t{p.Detail}");
        if (list.Count == 0)
            Console.WriteLine(Text.Get("problems.none"));
        return 0;
    }

    private static async Task<int> ShowTags(string? path)
    {
        if (path is not null)
        {
            path = Path.GetFullPath(path);
            var edit = await Pipe.AskAsync(new PipeRequest("tags.edit", Paths: [path]), TimeSpan.FromSeconds(30));
            if (edit is not { Ok: true, Outside.Count: > 0 })
                return await List(new PipeRequest("tags.show", Path: path));
            var found = (await TagClient.OutsideAsync([path])).Where(f => f.Tags.Count > 0).ToList();
            foreach (var (file, tags) in found)
                Console.WriteLine($"{file}  [{string.Join("; ", tags)}]");
            return found.Count > 0 ? 0 : Print(Text.Get("tags.none"));
        }
        var response = await Pipe.AskAsync(new PipeRequest("tags.list"), TimeSpan.FromSeconds(30));
        if (response?.TagCounts is not { } list)
            return Fail(Text.Get("cli.noservice"));
        foreach (var t in list)
            Console.WriteLine($"{t.Files,8:N0}  {t.Tag}  ({(t.Kind is { } kind ? Text.Get("kind." + kind) : Text.Get("tags.free"))})");
        return list.Count > 0 ? 0 : Print(Text.Get("tags.none"));
    }

    private static async Task<int> ChangeTags(string command, string[] args)
    {
        var words = args.Skip(1).Where(a => !string.Equals(a, "--new", StringComparison.OrdinalIgnoreCase)).ToList();
        if (words.Count < 2)
            return Fail(Text.Get("cli.usage"));
        var tags = words.Skip(1).SelectMany(Tag.Split).ToList();
        var (files, error) = await TagClient.ChangeAsync([Path.GetFullPath(words[0])],
            command == "tag" ? tags : [], command == "untag" ? tags : [], words.Count < args.Length - 1);
        if (files > 0 || error is null)
            Print(Text.Get("tags.changed", files));
        return error is null ? 0 : Fail(error);
    }

    private static async Task<int> Tags(PipeRequest request)
    {
        var response = await Pipe.AskAsync(request, TimeSpan.FromMinutes(10));
        if (response is null)
            return Fail(Text.Get("cli.noservice"));
        return response.Ok ? Print(Text.Get("tags.changed", response.Count)) : Fail(response.Error ?? "");
    }

    private static async Task<int> List(PipeRequest request)
    {
        var response = await Pipe.AskAsync(request, TimeSpan.FromSeconds(30));
        if (response is null)
            return Fail(Text.Get("cli.noservice"));
        if (!response.Ok)
            return Fail(response.Error ?? "");
        foreach (var f in response.Files ?? [])
            Console.WriteLine($"{f.Path}  [{string.Join("; ", f.Tags)}]{(f.Automatic.Count > 0 ? "  " + Text.Get("tags.automatic", string.Join("; ", f.Automatic)) : "")}");
        return response.Files is { Count: > 0 } ? 0 : Print(Text.Get("tags.none"));
    }

    /// <summary>
    /// explorer            state
    /// explorer on|off     the column (administrator, for all users)
    /// explorer show|hide  whether the details view shows it by itself (current user)
    /// explorer test FILE  what the shell reports for a file
    /// explorer restart    restart Explorer
    /// </summary>
    private static async Task<int> Explorer(string[] args, string? file)
    {
        switch (args.FirstOrDefault())
        {
            case null:
                Print(Text.Get(ShellColumn.IsEnabled ? "explorer.on" : "explorer.off"));
                return Print(Text.Get(ExplorerView.IsEnabled ? "explorer.shown" : "explorer.hidden"));
            case "on" or "off" when !IsAdministrator():
                return Fail(Text.Get("cli.admin"));
            case "on":
                ShellColumn.Enable(AppContext.BaseDirectory);
                return Print(Text.Get("explorer.on") + Environment.NewLine + Text.Get("explorer.restart"));
            case "off":
                ShellColumn.Disable(AppContext.BaseDirectory);
                return Print(Text.Get("explorer.off") + Environment.NewLine + Text.Get("explorer.restart"));
            case "show":
                var response = await Pipe.AskAsync(new PipeRequest("settings.get"), TimeSpan.FromSeconds(15));
                if (response?.Settings is not { } settings)
                    return Fail(Text.Get("cli.noservice"));
                var (views, backup) = ExplorerView.Enable(settings.Roots);
                return Print(Text.Get("explorer.views", views, backup) + Environment.NewLine + Text.Get("explorer.restart"));
            case "hide":
                ExplorerView.Disable();
                return Print(Text.Get("explorer.hidden") + Environment.NewLine + Text.Get("explorer.restart"));
            case "test" when file is not null:
                var (tags, duration) = ShellColumn.Ask(Path.GetFullPath(file));
                Print($"System.Keywords: {tags ?? "–"}");
                return Print($"System.Media.Duration: {duration ?? "–"}");
            case "restart":
                ExplorerView.RestartExplorer();
                return 0;
            default:
                return Fail(Text.Get("cli.usage"));
        }
    }

    private static readonly (string Verb, string Text, string Mode)[] ShellVerbs =
    [
        ("MediaWizz.Check", "shell.check", "check"),
        ("MediaWizz.Tags", "shell.tags", "tags"),
    ];

    private static IEnumerable<string> ShellPlaces() =>
        TagClient.VideoExtensions.Select(e => $@"SOFTWARE\Classes\SystemFileAssociations\{e}\shell")
            .Append(@"SOFTWARE\Classes\Directory\shell");

    /// <summary>The entries of MediaWizz in the Explorer menu of media files and folders.</summary>
    private static void AddShellMenu(string exe)
    {
        foreach (var place in ShellPlaces())
        {
            foreach (var (verb, text, mode) in ShellVerbs)
            {
                using var key = Registry.LocalMachine.CreateSubKey($@"{place}\{verb}");
                key.SetValue(null, Text.Get(text));
                key.SetValue("Icon", $"\"{exe}\",0");
                key.SetValue("MultiSelectModel", "Player"); // no limit of 15 files
                using var command = key.CreateSubKey("command");
                command.SetValue(null, $"\"{exe}\" {mode} \"%1\"");
            }
        }
    }

    private static void RemoveShellMenu()
    {
        foreach (var place in ShellPlaces())
        {
            foreach (var (verb, _, _) in ShellVerbs)
                Registry.LocalMachine.DeleteSubKeyTree($@"{place}\{verb}", throwOnMissingSubKey: false);
        }
    }

    private static async Task<int> Simple(string command, string doneKey)
    {
        var response = await Pipe.AskAsync(new PipeRequest(command), TimeSpan.FromSeconds(15));
        if (response is null)
            return Fail(Text.Get("cli.noservice"));
        return response.Ok ? Print(Text.Get(doneKey)) : Fail(Text.Get("cli.failed", response.Error ?? ""));
    }

    private static bool IsAdministrator() =>
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    /// <summary>
    /// Registers MediaWizz.exe (next to mwz.exe) as a service that starts
    /// automatically, delayed, and restarts after a crash; adds the tray to
    /// everyone's sign-in. --data sets the data folder (default C:\ProgramData\MediaWizz),
    /// --protect leaves only administrators the right to change the program folder.
    /// </summary>
    private static int Install(string[] args, string? data)
    {
        if (!IsAdministrator())
            return Fail(Text.Get("cli.admin"));
        var folder = AppContext.BaseDirectory;
        var exe = Path.Combine(folder, "MediaWizz.exe");
        if (!File.Exists(exe))
            return Fail(Text.Get("cli.failed", exe));

        using (var key = Registry.LocalMachine.CreateSubKey(DataLocation.RegistryKey))
        {
            if (!string.IsNullOrWhiteSpace(data))
                key.SetValue(DataLocation.RegistryValue, Path.GetFullPath(data));
        }
        var dataDirectory = DataLocation.Resolve(null, WindowsPlatform.RegistryDataDirectory);
        Directory.CreateDirectory(dataDirectory);

        if (args.Contains("--protect", StringComparer.OrdinalIgnoreCase) && !Protect(folder))
            Console.Error.WriteLine(Text.Get("cli.unprotected", folder));

        if (Sc("query", ServiceName) != 0)
            Must(Sc("create", ServiceName, "binPath=", $"\"{exe}\" service", "start=", "delayed-auto", "DisplayName=", "MediaWizz"));
        else
            Must(Sc("config", ServiceName, "binPath=", $"\"{exe}\" service", "start=", "delayed-auto"));
        Sc("description", ServiceName, "Checks, measures and tags media files in the background.");
        Sc("failure", ServiceName, "reset=", "86400", "actions=", "restart/60000/restart/60000/restart/600000");
        if (ShellColumn.IsEnabled)
            ShellColumn.Enable(folder); // with the library of this version
        Sc("start", ServiceName);

        AddShellMenu(exe);
        using (var run = Registry.LocalMachine.CreateSubKey(RunKey))
            run.SetValue("MediaWizz", $"\"{exe}\" tray");
        // Over SSH there is no desktop; the tray then starts at the next sign-in.
        if (Process.GetCurrentProcess().SessionId != 0)
            Process.Start(new ProcessStartInfo(exe, "tray") { UseShellExecute = true });
        return Print(Text.Get("cli.installed", dataDirectory));
    }

    private static int Uninstall()
    {
        if (!IsAdministrator())
            return Fail(Text.Get("cli.admin"));
        Sc("stop", ServiceName);
        Sc("delete", ServiceName);
        RemoveShellMenu();
        ShellColumn.Disable(AppContext.BaseDirectory);
        using (var run = Registry.LocalMachine.OpenSubKey(RunKey, writable: true))
            run?.DeleteValue("MediaWizz", throwOnMissingValue: false);
        return Print(Text.Get("cli.uninstalled", DataLocation.Resolve(null, WindowsPlatform.RegistryDataDirectory)));
    }

    private static void Must(int exitCode)
    {
        if (exitCode != 0)
            throw new InvalidOperationException($"sc.exe exit code {exitCode}");
    }

    /// <summary>
    /// Only administrators may change the program from now on; whoever can
    /// replace MediaWizz.exe would otherwise have the rights of the system. On
    /// drives other than C: Windows lets every user write by default.
    /// </summary>
    private static bool Protect(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(folder);
        if (Path.GetPathRoot(folder) == folder)
            return false; // unpacked right into a drive: not ours to close
        return Run("icacls.exe", folder, "/setowner", "*S-1-5-32-544", "/T", "/C", "/Q") == 0
            && Run("icacls.exe", folder, "/inheritance:r", "/grant:r", "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F", "*S-1-5-32-545:(OI)(CI)RX", "/Q") == 0
            && Run("icacls.exe", folder, "/remove", "*S-1-5-11", "/Q") == 0
            && Run("icacls.exe", Path.Combine(folder, "*"), "/reset", "/T", "/C", "/Q") == 0;
    }

    private static int Sc(params string[] args) => Run("sc.exe", args);

    private static int Run(string program, params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, program)) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
            info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }
}
