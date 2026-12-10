using System.Runtime.InteropServices;

namespace BinBack.Core.Msi;

/// <summary><see cref="IMsiApi"/> over <c>msi.dll</c> (Unicode entry points).</summary>
public sealed class WindowsMsiApi : IMsiApi
{
    private const int InstallStateUnknown = -1;
    private const int InstallStateAdvertised = 1;
    private const int InstallStateAbsent = 2;
    private const int InstallStateLocal = 3;
    private const int InstallStateDefault = 5;

    private const int InstallLevelDefault = 0;
    private const int ErrorSuccess = 0;
    private const int ErrorMoreData = 234;
    private const string InstallPropertyLocalPackage = "LocalPackage";
    private const string InstallPropertyProductState = "State";
    private const int MsiInstallContextUserManaged = 1;
    private const int MsiInstallContextUserUnmanaged = 2;

    public MsiProductState QueryProductState(string productCode)
    {
        ArgumentNullException.ThrowIfNull(productCode);
        return MsiQueryProductStateW(productCode) switch
        {
            InstallStateDefault or InstallStateLocal => MsiProductState.Installed,
            InstallStateAdvertised => MsiProductState.Advertised,
            InstallStateAbsent => MsiProductState.Absent,
            InstallStateUnknown => MsiProductState.Unknown,
            _ => MsiProductState.Unknown, // INSTALLSTATE_INVALIDARG and anything unexpected
        };
    }

    public string? GetLocalPackage(string productCode)
    {
        ArgumentNullException.ThrowIfNull(productCode);

        // Two-call pattern: the first call reports the required length (without the terminator) via ERROR_MORE_DATA.
        var length = 0u;
        var result = MsiGetProductInfoW(productCode, InstallPropertyLocalPackage, null, ref length);
        if (result is not (ErrorSuccess or ErrorMoreData))
            return null;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = new char[length + 1];
            var capacity = (uint)buffer.Length;
            result = MsiGetProductInfoW(productCode, InstallPropertyLocalPackage, buffer, ref capacity);
            if (result == ErrorSuccess)
                return capacity == 0 ? null : new string(buffer, 0, (int)capacity);
            if (result != ErrorMoreData)
                return null;
            length = capacity; // value grew between the calls
        }
        return null;
    }

    public int ConfigureProductAbsent(string productCode)
    {
        ArgumentNullException.ThrowIfNull(productCode);
        return (int)MsiConfigureProductExW(productCode, InstallLevelDefault, InstallStateAbsent, "REBOOT=ReallySuppress");
    }

    public MsiProductState QueryUserProductState(string productCode, string userSid)
    {
        ArgumentNullException.ThrowIfNull(productCode);
        ArgumentNullException.ThrowIfNull(userSid);

        // "State" is returned as text: "5" installed (INSTALLSTATE_DEFAULT), "1" advertised.
        return GetUserProductInfo(productCode, userSid, InstallPropertyProductState)?.Trim() switch
        {
            "5" or "3" => MsiProductState.Installed,
            "1" => MsiProductState.Advertised,
            "2" => MsiProductState.Absent,
            _ => MsiProductState.Unknown,
        };
    }

    public string? GetUserLocalPackage(string productCode, string userSid)
    {
        ArgumentNullException.ThrowIfNull(productCode);
        ArgumentNullException.ThrowIfNull(userSid);
        return GetUserProductInfo(productCode, userSid, InstallPropertyLocalPackage) is { Length: > 0 } value ? value : null;
    }

    /// <summary>The property from the user-managed, then the user-unmanaged context; never the machine context (C1).</summary>
    private static string? GetUserProductInfo(string productCode, string userSid, string property)
    {
        if (string.IsNullOrWhiteSpace(userSid) || userSid.Contains('*'))
            return null; // "s-1-1-0" / wildcards would widen the query beyond this one user
        foreach (var context in (int[])[MsiInstallContextUserManaged, MsiInstallContextUserUnmanaged])
        {
            if (GetProductInfoEx(productCode, userSid.Trim(), context, property) is { } value)
                return value;
        }
        return null;
    }

    private static string? GetProductInfoEx(string productCode, string userSid, int context, string property)
    {
        var length = 0u;
        var result = MsiGetProductInfoExW(productCode, userSid, context, property, null, ref length);
        if (result is not (ErrorSuccess or ErrorMoreData))
            return null; // ERROR_UNKNOWN_PRODUCT / _PROPERTY, invalid arguments, access denied

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = new char[length + 1];
            var capacity = (uint)buffer.Length;
            result = MsiGetProductInfoExW(productCode, userSid, context, property, buffer, ref capacity);
            if (result == ErrorSuccess)
                return new string(buffer, 0, (int)capacity);
            if (result != ErrorMoreData)
                return null;
            length = capacity;
        }
        return null;
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MsiQueryProductStateW(string product);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint MsiGetProductInfoW(string product, string property, [Out] char[]? valueBuffer,
        ref uint valueBufferLength);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint MsiGetProductInfoExW(string product, string userSid, int context, string property,
        [Out] char[]? valueBuffer, ref uint valueBufferLength);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint MsiConfigureProductExW(string product, int installLevel, int installState,
        string commandLine);
}
