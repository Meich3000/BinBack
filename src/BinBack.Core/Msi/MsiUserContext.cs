using BinBack.Core.Model;

namespace BinBack.Core.Msi;

/// <summary>
/// C1: a per-user Uninstall entry (HKCU/HKU) is written by the user — at medium integrity, below the UAC boundary. Its
/// key name may be the product code of a MACHINE-wide MSI. Every elevated consumer (uninstall, forced removal, scan,
/// cached package, chained packages, broken detection) therefore accepts the product code of a
/// <see cref="ProgramScope.User"/> entry only if Windows Installer has the product registered in a per-user context of
/// the session user (<see cref="IMsiApi.QueryUserProductState"/>, never the machine context). Otherwise the entry is
/// treated as non-MSI.
/// </summary>
public static class MsiUserContext
{
    /// <summary>
    /// True if <paramref name="productCode"/> is installed or advertised in a per-user context of
    /// <paramref name="userSid"/>. Empty arguments or a failing query → false (fail closed).
    /// </summary>
    public static bool IsRegisteredForUser(IMsiApi msi, string? productCode, string? userSid)
    {
        ArgumentNullException.ThrowIfNull(msi);
        if (!MsiGuid.TryNormalize(productCode, out var code) || string.IsNullOrWhiteSpace(userSid))
            return false;
        try
        {
            return msi.QueryUserProductState(code, userSid.Trim()) is MsiProductState.Installed or MsiProductState.Advertised;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// The product code the elevated tool may act on for <paramref name="p"/>: for <see cref="ProgramKind.Msi"/> entries
    /// with a valid <see cref="InstalledProgram.ProductCode"/> — machine entries as they are, user entries only if
    /// <see cref="IsRegisteredForUser"/>; otherwise null (treat as non-MSI).
    /// </summary>
    public static string? TrustedProductCode(IMsiApi msi, InstalledProgram p, string? userSid)
    {
        ArgumentNullException.ThrowIfNull(msi);
        ArgumentNullException.ThrowIfNull(p);
        if (p.Kind != ProgramKind.Msi || !MsiGuid.TryNormalize(p.ProductCode, out var code))
            return null;
        return p.Scope == ProgramScope.Machine || IsRegisteredForUser(msi, code, userSid) ? code : null;
    }
}
