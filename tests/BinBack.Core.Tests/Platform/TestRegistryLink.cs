using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BinBack.Core.Tests.Platform;

/// <summary>
/// Creates and removes registry symbolic links below HKCU (like a standard user could), for tests only. Links are
/// removed as links (opened with <c>REG_OPTION_OPEN_LINK</c>, deleted by handle), never through their target.
/// </summary>
internal static class TestRegistryLink
{
    private const uint RegOptionCreateLink = 0x2;
    private const uint RegOptionOpenLink = 0x8;
    private const uint RegOptionVolatile = 0x1;
    private const int KeyAllAccess = 0xF003F;
    private const int Delete = 0x10000;
    private const int RegLink = 6;
    private static readonly IntPtr CurrentUser = unchecked((IntPtr)(int)0x80000001);

    /// <summary>Creates <c>HKCU\<paramref name="link"/></c> pointing to <c>HKCU\<paramref name="target"/></c>.</summary>
    public static void Create(string link, string target)
    {
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        var error = RegCreateKeyExW(CurrentUser, link, 0, null, RegOptionCreateLink | RegOptionVolatile, KeyAllAccess,
            IntPtr.Zero, out var handle, out _);
        if (error != 0)
            throw new Win32Exception(error);
        using (handle)
        {
            var data = Encoding.Unicode.GetBytes($@"\REGISTRY\USER\{sid}\{target}"); // no terminating null
            error = RegSetValueExW(handle, "SymbolicLinkValue", 0, RegLink, data, data.Length);
            if (error != 0)
                throw new Win32Exception(error);
        }
    }

    /// <summary>Deletes the link key itself; missing is fine.</summary>
    public static void Remove(string link)
    {
        var error = RegOpenKeyExW(CurrentUser, link, RegOptionOpenLink, Delete, out var handle);
        using (handle)
        {
            if (error == 2)
                return;
            if (error != 0)
                throw new Win32Exception(error);
            var status = NtDeleteKey(handle);
            if (status < 0)
                throw new Win32Exception(RtlNtStatusToDosError(status));
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyExW(IntPtr key, string subKey, int reserved, string? className, uint options,
        int samDesired, IntPtr securityAttributes, out SafeRegistryHandle result, out int disposition);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(IntPtr key, string subKey, uint options, int samDesired, out SafeRegistryHandle result);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(SafeRegistryHandle key, string name, int reserved, int type, byte[] data, int size);

    [DllImport("ntdll.dll")]
    private static extern int NtDeleteKey(SafeRegistryHandle key);

    [DllImport("ntdll.dll")]
    private static extern int RtlNtStatusToDosError(int status);
}
