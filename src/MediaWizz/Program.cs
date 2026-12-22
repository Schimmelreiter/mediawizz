using System.Runtime.Versioning;
using MediaWizz.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace MediaWizz.App;

/// <summary>
/// MediaWizz.exe service   – the Windows service (started by Windows)
/// MediaWizz.exe tray      – the tray icon (default, started at sign-in)
/// MediaWizz.exe settings  – only the settings window
/// MediaWizz.exe check X   – asks the service to check a file or folder (Explorer menu)
/// MediaWizz.exe tags X    – window for the tags of the selected files (Explorer menu)
/// MediaWizz.exe measure   – helper of the service that reads technical data
/// The command line tool is mwz.exe.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var mode = args.FirstOrDefault()?.ToLowerInvariant() ?? "tray";
        var data = Option(args, "--data");
        switch (mode)
        {
            case "service":
                RunService(data);
                return 0;
            case "check":
                Text.Use(null);
                return Check(args.ElementAtOrDefault(1));
            case "tags":
                ApplicationConfiguration.Initialize();
                Text.Use(null);
                // "%1" of a drive root arrives as E:\" because the backslash escapes the quote.
                if (args.ElementAtOrDefault(1)?.TrimEnd('"') is { Length: > 0 } selected && Gather.Paths(selected) is { } paths)
                    Application.Run(new TagForm(paths));
                return 0;
            case "measure":
                return MeasureServer.Run();
            case "settings":
                ApplicationConfiguration.Initialize();
                Text.Use(null);
                Application.Run(new SettingsForm());
                return 0;
            default:
                ApplicationConfiguration.Initialize();
                Text.Use(null);
                using (var single = new Mutex(true, @"Local\MediaWizzTray", out var first))
                {
                    if (!first)
                        return 0;
                    Application.Run(new TrayContext());
                }
                return 0;
        }
    }

    private static string? Option(string[] args, string name)
    {
        var i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    /// <summary>Silent when all is well: the tray icon reports the result. Only a refusal is shown.</summary>
    private static int Check(string? path)
    {
        // "%1" of a drive root arrives as E:\" because the backslash escapes the quote.
        var response = Pipe.AskAsync(new PipeRequest("check", Path: path?.TrimEnd('"')), TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        if (response is { Ok: true })
            return 0;
        ApplicationConfiguration.Initialize();
        MessageBox.Show(response?.Error ?? Text.Get("cli.noservice"), "MediaWizz", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 1;
    }

    private static void RunService(string? data)
    {
        var dataDirectory = DataLocation.Resolve(data, WindowsPlatform.RegistryDataDirectory);
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddWindowsService(o => o.ServiceName = "MediaWizz");
        var log = new Log(DataLocation.LogDirectory(dataDirectory));
        try
        {
            if (ShellColumn.NeedsRepair())
            {
                ShellColumn.Enable(AppContext.BaseDirectory);
                log.Info("Explorer column registered again");
            }
        }
        catch (Exception e)
        {
            log.Error("Explorer column", e);
        }
        builder.Services.AddSingleton(new Engine(new WindowsPlatform(), dataDirectory, log));
        builder.Services.AddHostedService<Worker>();
        builder.Build().Run();
    }
}

[SupportedOSPlatform("windows")]
internal sealed class Worker(Engine engine) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => engine.RunAsync(stoppingToken);
}
