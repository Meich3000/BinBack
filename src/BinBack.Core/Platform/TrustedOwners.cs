using System.Security.Principal;

namespace BinBack.Core.Platform;

/// <summary>
/// R38/R41: who may own the tool's data folders and everything inside them (backup folders, manifests, ZIPs, exports):
/// BUILTIN\Administrators and NT AUTHORITY\SYSTEM only. The app creates all of these with explicit owner
/// Administrators (<see cref="ISecureFolder"/>), so the creating user is never needed as owner — accepting it would let
/// a same-user medium-integrity process plant a backup that an elevated restore then replays (R39 withdrawn).
/// </summary>
public static class TrustedOwners
{
    public static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    public static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);

    public static bool IsTrusted(IdentityReference? owner) =>
        owner is SecurityIdentifier sid && (sid == Administrators || sid == LocalSystem);
}
