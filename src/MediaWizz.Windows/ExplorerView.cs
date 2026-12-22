using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace MediaWizz.Windows;

/// <summary>
/// Shows the tags column without anyone having to switch it on, for the current
/// user: as a default for folders that have no view of their own yet, and in the
/// saved views of the collection and of video folders. All other views and
/// everything else in them stay as they are.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ExplorerView
{
    private const string Own = @"Software\MediaWizz\Explorer";
    private const string FolderTypes = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FolderTypes";
    private const string Shell = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell";
    private const string VideoType = "{5fa96407-7e77-483c-ac93-691d05850de8}";
    private static readonly string[] Types =
        ["Generic", "Videos", "Downloads", "Generic.Library", "Videos.Library", "Generic.SearchResults", "Videos.SearchResults"];

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Own);
            return key?.GetValue("Columns") is 1;
        }
    }

    /// <summary>Returns the number of saved views that got the column, and the file with their previous state.</summary>
    public static (int Views, string Backup) Enable(IReadOnlyCollection<string> roots)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaWizz");
        Directory.CreateDirectory(folder);
        var backup = Path.Combine(folder, $"Explorer-{DateTime.Now:yyyyMMdd-HHmmss}.reg");
        using (var export = Process.Start(new ProcessStartInfo("reg.exe", ["export", $@"HKCU\{Shell}\Bags", backup, "/y"])
               {
                   UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
               })!)
        {
            export.WaitForExit();
            if (export.ExitCode != 0 || !File.Exists(backup))
                throw new IOException($"reg export: {export.ExitCode}");
        }
        using var own = Registry.CurrentUser.CreateSubKey(Own);
        SetDefaults(own);
        var views = AddToViews(own, roots);
        own.SetValue("Columns", 1);
        return (views, backup);
    }

    public static void Disable()
    {
        using var own = Registry.CurrentUser.OpenSubKey(Own, writable: true);
        if (own is null)
            return;
        if (own.GetValue("OwnFolderTypes") is 1)
        {
            Registry.CurrentUser.DeleteSubKeyTree(FolderTypes, throwOnMissingSubKey: false);
        }
        else
        {
            using var saved = own.OpenSubKey("SavedColumns");
            foreach (var path in saved?.GetValueNames() ?? [])
            {
                using var key = Registry.CurrentUser.OpenSubKey($@"{FolderTypes}\{path}", writable: true);
                if (key?.GetValue("ColumnList") as string == ExplorerColumns.AddTo((string)saved!.GetValue(path)!))
                    key.SetValue("ColumnList", saved.GetValue(path)!);
            }
        }
        foreach (var path in own.GetValue("Views") as string[] ?? [])
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"{Shell}\Bags\{path}", writable: true);
            if (key?.GetValue("ColInfo") is byte[] view && ExplorerColumns.RemoveFrom(view) is { } without)
                key.SetValue("ColInfo", without, RegistryValueKind.Binary);
        }
        own.Close();
        Registry.CurrentUser.DeleteSubKeyTree(Own, throwOnMissingSubKey: false);
    }

    /// <summary>Explorer takes the folder types of the user as a whole when there are any, so all of them are copied.</summary>
    private static void SetDefaults(RegistryKey own)
    {
        using (var present = Registry.CurrentUser.OpenSubKey(FolderTypes))
        {
            if (present is null)
            {
                using var source = Registry.LocalMachine.OpenSubKey(FolderTypes) ?? throw new IOException(FolderTypes);
                own.SetValue("OwnFolderTypes", 1);
                using var target = Registry.CurrentUser.CreateSubKey(FolderTypes);
                Copy(source, target);
            }
        }
        using var types = Registry.CurrentUser.OpenSubKey(FolderTypes)!;
        using var saved = own.CreateSubKey("SavedColumns");
        foreach (var type in types.GetSubKeyNames())
        {
            using var description = types.OpenSubKey(type);
            if (!Types.Contains(description?.GetValue("CanonicalName") as string, StringComparer.OrdinalIgnoreCase))
                continue;
            using var views = description!.OpenSubKey("TopViews");
            foreach (var view in views?.GetSubKeyNames() ?? [])
            {
                var path = $@"{type}\TopViews\{view}";
                using var key = Registry.CurrentUser.OpenSubKey($@"{FolderTypes}\{path}", writable: true);
                if (key?.GetValue("ColumnList") is not string list || ExplorerColumns.AddTo(list) is var now && now == list)
                    continue;
                saved.SetValue(path, list);
                key.SetValue("ColumnList", now);
            }
        }
    }

    private static void Copy(RegistryKey from, RegistryKey to)
    {
        foreach (var name in from.GetValueNames())
            to.SetValue(name, from.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)!, from.GetValueKind(name));
        foreach (var name in from.GetSubKeyNames())
        {
            using var source = from.OpenSubKey(name);
            using var target = to.CreateSubKey(name);
            if (source is not null)
                Copy(source, target);
        }
    }

    private static int AddToViews(RegistryKey own, IReadOnlyCollection<string> roots)
    {
        var folders = new Dictionary<int, string>();
        using (var tree = Registry.CurrentUser.OpenSubKey(Shell + @"\BagMRU"))
        {
            if (tree is not null)
                Walk(tree, [], folders);
        }
        var changed = new HashSet<string>(own.GetValue("Views") as string[] ?? [], StringComparer.OrdinalIgnoreCase);
        var count = 0;
        using var bags = Registry.CurrentUser.OpenSubKey(Shell + @"\Bags");
        foreach (var number in bags?.GetSubKeyNames() ?? [])
        {
            var inside = int.TryParse(number, out var n) && folders.TryGetValue(n, out var folder)
                && roots.Any(r => LibraryPaths.IsUnder(folder, r) || LibraryPaths.Same(folder, r));
            using var shell = bags!.OpenSubKey($@"{number}\Shell");
            foreach (var type in shell?.GetSubKeyNames() ?? [])
            {
                if (!inside && !type.Equals(VideoType, StringComparison.OrdinalIgnoreCase))
                    continue;
                var path = $@"{number}\Shell\{type}";
                using var key = Registry.CurrentUser.OpenSubKey($@"{Shell}\Bags\{path}", writable: true);
                if (key?.GetValue("ColInfo") is not byte[] view || ExplorerColumns.AddTo(view) is not { } now)
                    continue;
                key.SetValue("ColInfo", now, RegistryValueKind.Binary);
                changed.Add(path);
                count++;
            }
        }
        own.SetValue("Views", changed.ToArray(), RegistryValueKind.MultiString);
        return count;
    }

    /// <summary>BagMRU mirrors the folders as a tree of item IDs; NodeSlot is the number of the saved view.</summary>
    private static void Walk(RegistryKey key, byte[] list, Dictionary<int, string> folders)
    {
        if (key.GetValue("NodeSlot") is int slot && PathOf(list) is { } path)
            folders[slot] = path;
        foreach (var name in key.GetSubKeyNames())
        {
            if (key.GetValue(name) is not byte[] item || item.Length < 2 || BitConverter.ToUInt16(item) is var size && (size < 2 || size > item.Length))
                continue;
            using var below = key.OpenSubKey(name);
            if (below is not null)
                Walk(below, [.. list, .. item[..BitConverter.ToUInt16(item)]], folders);
        }
    }

    private static string? PathOf(byte[] list)
    {
        byte[] all = [.. list, 0, 0];
        var memory = Marshal.AllocHGlobal(all.Length);
        try
        {
            Marshal.Copy(all, 0, memory, all.Length);
            var path = new StringBuilder(2048);
            return SHGetPathFromIDListEx(memory, path, path.Capacity, 0) && path.Length > 0 ? path.ToString() : null;
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    /// <summary>Explorer reads handlers and folder types only when it starts. Its open windows close.</summary>
    public static void RestartExplorer()
    {
        var session = Process.GetCurrentProcess().SessionId;
        foreach (var process in Process.GetProcessesByName("explorer").Where(p => p.SessionId == session))
        {
            process.Kill();
            process.WaitForExit(5000);
        }
        // Windows starts the desktop again by itself; if it does not, this does.
        Thread.Sleep(3000);
        if (!Process.GetProcessesByName("explorer").Any(p => p.SessionId == session))
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = true });
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SHGetPathFromIDListEx(IntPtr list, StringBuilder path, int length, int options);
}
