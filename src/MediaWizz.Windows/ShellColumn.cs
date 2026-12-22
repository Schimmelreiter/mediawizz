using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace MediaWizz.Windows;

/// <summary>
/// Registers MediaWizzShell.dll as property handler of video files, so that
/// Explorer shows the tags. What was registered before is kept: the handler
/// passes everything but the tags on to it, and it comes back when the column is
/// switched off. Needs administrator rights.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ShellColumn
{
    public const string Library = "MediaWizzShell.dll";

    /// <summary>Also in Shell.h.</summary>
    private const string Clsid = "{8B7E57CF-B03E-4917-AD1B-B2045F0C11D4}";
    private const string Title = "MediaWizz tags";
    private const string Own = @"SOFTWARE\MediaWizz\Explorer";
    private const string Chained = Own + @"\Chained";
    private const string SavedHandlers = Own + @"\SavedHandlers";
    private const string SavedSystem = Own + @"\SavedSystemHandlers";
    private const string SavedDetails = Own + @"\SavedDetails";
    private const string PropertySystem = @"SOFTWARE\Microsoft\Windows\CurrentVersion\PropertySystem\";
    private const string Handlers = PropertySystem + "PropertyHandlers";
    private const string SystemHandlers = PropertySystem + "SystemPropertyHandlers";
    private const string Approved = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved";
    private const string ClassKey = @"SOFTWARE\Classes\CLSID\" + Clsid;
    private const string Associations = @"SOFTWARE\Classes\SystemFileAssociations\";
    private const string None = "<none>", NoKey = "<nokey>";

    private static readonly (string Name, string Fallback)[] DetailLists =
    [
        ("PreviewDetails", "prop:System.Keywords;System.Media.Duration;System.Video.FrameWidth;System.Video.FrameHeight;System.Size;System.DateModified"),
        ("FullDetails", "prop:System.PropGroup.Description;System.Title;System.Keywords;System.Comment;System.PropGroup.Video;"
            + "System.Media.Duration;System.Video.FrameWidth;System.Video.FrameHeight;System.Video.FrameRate;System.PropGroup.FileSystem;"
            + "System.ItemNameDisplay;System.ItemTypeText;System.ItemFolderPathDisplay;System.Size;System.DateCreated;System.DateModified"),
        ("InfoTip", "prop:System.ItemTypeText;System.Keywords;System.Media.Duration;System.Size"),
    ];

    private static bool IsOurs(object? clsid) => string.Equals(clsid as string, Clsid, StringComparison.OrdinalIgnoreCase);

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(Own);
            return key?.GetValue("Dll") is string;
        }
    }

    /// <summary>An update of Windows may bring its own handlers back; then the column stays empty.</summary>
    public static bool NeedsRepair()
    {
        using var key = Registry.LocalMachine.OpenSubKey(Own);
        if (key?.GetValue("Dll") is not string dll)
            return false;
        using var system = Registry.LocalMachine.OpenSubKey(SystemHandlers);
        return !File.Exists(dll) || TagClient.VideoExtensions.Any(e =>
        {
            using var handler = Registry.LocalMachine.OpenSubKey($@"{Handlers}\{e}");
            return !IsOurs(handler?.GetValue(null)) || system?.GetValue(e) is not null;
        });
    }

    /// <summary>
    /// Explorer keeps a loaded library locked. So a copy is registered whose name
    /// depends on its content, and the next version can be unpacked at any time.
    /// </summary>
    private static string Deploy(string folder)
    {
        var source = Path.Combine(folder, Library);
        var name = Path.GetFileNameWithoutExtension(Library);
        var copy = Path.Combine(folder, $"{name}-{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)))[..8]}.dll");
        if (!File.Exists(copy))
            File.Copy(source, copy);
        Clean(folder, copy);
        return copy;
    }

    private static void Clean(string folder, string? keep)
    {
        foreach (var old in Directory.EnumerateFiles(folder, Path.GetFileNameWithoutExtension(Library) + "-*.dll"))
        {
            if (string.Equals(old, keep, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                File.Delete(old);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Still loaded somewhere; next time.
            }
        }
    }

    /// <summary>Switches the column on, or repairs it.</summary>
    public static void Enable(string folder)
    {
        using (var old = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\VideoTags"))
        {
            if (old is not null)
                throw new InvalidOperationException(Text.Get("explorer.videotags"));
        }
        var dll = Deploy(folder);
        Set(ClassKey, null, Title);
        using (var key = Registry.LocalMachine.CreateSubKey(ClassKey))
            key.SetValue("DisableProcessIsolation", 1); // it needs the path of the file, not a stream
        Set(ClassKey + @"\InprocServer32", null, dll);
        Set(ClassKey + @"\InprocServer32", "ThreadingModel", "Both");
        Set(Approved, Clsid, Title);
        Set(Own, "Dll", dll);

        using var system = OpenSystemHandlers();
        using var chained = Registry.LocalMachine.CreateSubKey(Chained);
        using var savedHandlers = Registry.LocalMachine.CreateSubKey(SavedHandlers);
        using var savedSystem = Registry.LocalMachine.CreateSubKey(SavedSystem);
        foreach (var extension in TagClient.VideoExtensions)
        {
            // Since Windows 8 this protected list goes before PropertyHandlers.
            var before = system.GetValue(extension, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (before is not null && !IsOurs(before))
            {
                savedSystem.SetValue(extension, before, system.GetValueKind(extension));
                savedSystem.Flush();
            }
            if (before is not null)
                system.DeleteValue(extension, throwOnMissingValue: false);

            string? current;
            bool existed;
            using (var key = Registry.LocalMachine.OpenSubKey($@"{Handlers}\{extension}"))
                (existed, current) = (key is not null, key?.GetValue(null) as string);
            if (!IsOurs(current))
                savedHandlers.SetValue(extension, current ?? (existed ? None : NoKey));
            if ((before as string ?? current) is { } other && !IsOurs(other))
                chained.SetValue(extension, other);
            Set($@"{Handlers}\{extension}", null, Clsid);
            AddDetails(extension);
        }
        SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
    }

    public static void Disable(string folder)
    {
        if (!IsEnabled)
            return;
        using (var saved = Registry.LocalMachine.OpenSubKey(SavedHandlers))
        {
            foreach (var extension in saved?.GetValueNames() ?? [])
            {
                var path = $@"{Handlers}\{extension}";
                using var key = Registry.LocalMachine.OpenSubKey(path, writable: true);
                if (key is null || !IsOurs(key.GetValue(null)))
                    continue; // changed by someone else meanwhile
                var before = saved!.GetValue(extension) as string;
                if (before is None or NoKey or null)
                    key.DeleteValue("", throwOnMissingValue: false);
                else
                    key.SetValue(null, before);
                if (before == NoKey && key is { SubKeyCount: 0, ValueCount: 0 })
                {
                    key.Close();
                    Registry.LocalMachine.DeleteSubKey(path, throwOnMissingSubKey: false);
                }
            }
        }
        using (var saved = Registry.LocalMachine.OpenSubKey(SavedSystem))
        {
            if (saved is { ValueCount: > 0 })
            {
                using var system = OpenSystemHandlers();
                foreach (var extension in saved.GetValueNames())
                {
                    if (system.GetValue(extension) is null)
                        system.SetValue(extension, saved.GetValue(extension, null, RegistryValueOptions.DoNotExpandEnvironmentNames)!, saved.GetValueKind(extension));
                }
            }
        }
        RemoveDetails();
        Registry.LocalMachine.DeleteSubKeyTree(ClassKey, throwOnMissingSubKey: false);
        using (var approved = Registry.LocalMachine.OpenSubKey(Approved, writable: true))
            approved?.DeleteValue(Clsid, throwOnMissingValue: false);
        Registry.LocalMachine.DeleteSubKeyTree(Own, throwOnMissingSubKey: false);
        Clean(folder, null);
        SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
    }

    private static void Set(string path, string? name, string value)
    {
        using var key = Registry.LocalMachine.CreateSubKey(path);
        key.SetValue(name, value);
    }

    // ---- details pane, properties, tool tip -------------------------------

    private static void AddDetails(string extension)
    {
        using var target = Registry.LocalMachine.CreateSubKey(Associations + extension);
        using var video = Registry.LocalMachine.OpenSubKey(Associations + "video");
        using var saved = Registry.LocalMachine.CreateSubKey($@"{SavedDetails}\{extension}");
        foreach (var (name, fallback) in DetailLists)
        {
            var own = target.GetValue(name) as string;
            var list = own ?? video?.GetValue(name) as string;
            var now = string.IsNullOrEmpty(list) ? fallback : ExplorerColumns.AddToDetails(list, name == "FullDetails");
            if (now == own)
                continue;
            saved.SetValue(name, own ?? None);
            saved.SetValue(name + ".New", now);
            target.SetValue(name, now);
        }
    }

    private static void RemoveDetails()
    {
        using var all = Registry.LocalMachine.OpenSubKey(SavedDetails);
        foreach (var extension in all?.GetSubKeyNames() ?? [])
        {
            using var saved = all!.OpenSubKey(extension);
            using var target = Registry.LocalMachine.OpenSubKey(Associations + extension, writable: true);
            if (saved is null || target is null)
                continue;
            foreach (var (name, _) in DetailLists)
            {
                if (saved.GetValue(name) is not string before || target.GetValue(name) as string != saved.GetValue(name + ".New") as string)
                    continue;
                if (before == None)
                    target.DeleteValue(name, throwOnMissingValue: false);
                else
                    target.SetValue(name, before);
            }
        }
    }

    // ---- what Explorer sees -----------------------------------------------

    /// <summary>Asks the shell for tags and duration of a file, the way Explorer does. For "mwz explorer test".</summary>
    public static (string? Tags, string? Duration) Ask(string file)
    {
        var id = typeof(IPropertyStore).GUID;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreFromParsingName(file, IntPtr.Zero, 0, ref id, out var store));
        try
        {
            string? Value(Guid set, int number)
            {
                var key = new PROPERTYKEY { Set = set, Number = number };
                Marshal.ThrowExceptionForHR(store.GetValue(ref key, out var value));
                try
                {
                    if (value.Type == 0 || PSFormatForDisplayAlloc(ref key, ref value, 0, out var text) != 0)
                        return null;
                    var result = Marshal.PtrToStringUni(text);
                    Marshal.FreeCoTaskMem(text);
                    return result;
                }
                finally
                {
                    PropVariantClear(ref value);
                }
            }
            return (Value(new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), 5), Value(new Guid("64440490-4C8B-11D1-8B70-080036B11A03"), 3));
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    /// <summary>Lets open Explorer windows read these files again.</summary>
    public static void Refresh(IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            var path = Marshal.StringToHGlobalUni(file);
            SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, path, IntPtr.Zero);
            Marshal.FreeHGlobal(path);
        }
    }

    // ---- interop ----------------------------------------------------------

    /// <summary>
    /// The list belongs to TrustedInstaller. The backup and restore privileges of
    /// an administrator open it without changing its owner or its permissions.
    /// </summary>
    private static RegistryKey OpenSystemHandlers()
    {
        EnablePrivilege("SeBackupPrivilege");
        EnablePrivilege("SeRestorePrivilege");
        const uint backupRestore = 4, all = 0xF003F | 0x100;
        var error = RegCreateKeyExW(unchecked((IntPtr)(int)0x80000002), SystemHandlers, 0, null, backupRestore, all, IntPtr.Zero, out var handle, out _);
        return error == 0 ? RegistryKey.FromHandle(handle, RegistryView.Registry64) : throw new Win32Exception(error);
    }

    private static void EnablePrivilege(string name)
    {
        if (!OpenProcessToken(Native.GetCurrentProcess(), 0x28, out var token))
            throw new Win32Exception();
        using (token)
        {
            var privilege = new TOKEN_PRIVILEGES { Count = 1, Attributes = 2 };
            if (!LookupPrivilegeValueW(null, name, out privilege.Luid)
                || !AdjustTokenPrivileges(token, false, ref privilege, 0, IntPtr.Zero, IntPtr.Zero) || Marshal.GetLastWin32Error() != 0)
                throw new Win32Exception();
        }
    }

    private const int SHCNE_ASSOCCHANGED = 0x08000000, SHCNE_UPDATEITEM = 0x2000;
    private const uint SHCNF_PATHW = 5, SHCNF_FLUSHNOWAIT = 0x3000;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TOKEN_PRIVILEGES
    {
        public int Count;
        public long Luid;
        public int Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid Set;
        public int Number;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort Type, Reserved1, Reserved2, Reserved3;
        public IntPtr Value1, Value2;
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr context, int flags, ref Guid id, out IPropertyStore store);

    [DllImport("propsys.dll")]
    private static extern int PSFormatForDisplayAlloc(ref PROPERTYKEY key, ref PROPVARIANT value, int flags, out IntPtr text);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT value);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int change, uint flags, IntPtr item1, IntPtr item2);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyExW(IntPtr root, string path, int reserved, string? type, uint options, uint access,
        IntPtr security, out SafeRegistryHandle key, out int disposition);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll, ref TOKEN_PRIVILEGES state,
        int length, IntPtr previous, IntPtr returned);
}
