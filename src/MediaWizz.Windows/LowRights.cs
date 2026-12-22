using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MediaWizz.Windows;

/// <summary>
/// The account ffmpeg runs under when MediaWizz is a service: LocalService
/// without any privileges and with low integrity. ffmpeg reads files from
/// anywhere, and its path is a setting that every user may change, so it must
/// not get the rights of the system.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class LowRights
{
    private const int LOGON32_LOGON_SERVICE = 5;
    private const uint DISABLE_MAX_PRIVILEGE = 1;
    private const int TokenIntegrityLevel = 25;
    private const uint SE_GROUP_INTEGRITY = 0x20;

    private static readonly Lazy<SafeAccessTokenHandle?> Cached = new(Create, LazyThreadSafetyMode.PublicationOnly);

    /// <summary>Null when MediaWizz itself does not run with the rights of the system.</summary>
    public static SafeAccessTokenHandle? Token => Cached.Value;

    private static SafeAccessTokenHandle? Create()
    {
        using (var own = WindowsIdentity.GetCurrent())
        {
            if (!own.IsSystem)
                return null;
        }
        // "LocalService" in one word works in every language; "LOCAL SERVICE" only on an English Windows.
        if (!LogonUserW("LocalService", "NT AUTHORITY", null, LOGON32_LOGON_SERVICE, 0, out var service))
            throw new Win32Exception();
        using (service)
        {
            if (!CreateRestrictedToken(service, DISABLE_MAX_PRIVILEGE, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, IntPtr.Zero, out var token))
                throw new Win32Exception();
            var low = new SecurityIdentifier(WellKnownSidType.WinLowLabelSid, null);
            var bytes = new byte[low.BinaryLength];
            low.GetBinaryForm(bytes, 0);
            var sid = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, sid, bytes.Length);
                var label = new SID_AND_ATTRIBUTES { Sid = sid, Attributes = SE_GROUP_INTEGRITY };
                if (!SetTokenInformation(token, TokenIntegrityLevel, ref label, Marshal.SizeOf<SID_AND_ATTRIBUTES>() + bytes.Length))
                    throw new Win32Exception();
            }
            catch
            {
                token.Dispose();
                throw;
            }
            finally
            {
                Marshal.FreeHGlobal(sid);
            }
            return token;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUserW(string user, string domain, string? password, int type, int provider, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle token, uint flags, int disable, IntPtr sidsToDisable,
        int delete, IntPtr privilegesToDelete, int restrict, IntPtr sidsToRestrict, out SafeAccessTokenHandle restricted);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int kind, ref SID_AND_ATTRIBUTES label, int size);
}
