using System.Runtime.InteropServices;
using System.Security.Principal;
using BinBack.Core.Model;
using BinBack.Core.Safety;

namespace BinBack.Core.Platform;

/// <summary>
/// The interactively logged-on user whose programs are listed (spec §7.1): the owner of the Windows session this tool
/// runs in, which may differ from the account this elevated process runs under.
/// </summary>
/// <param name="Sid">SID of the session user, e.g. <c>S-1-5-21-…-1001</c> (hive <c>HKU\&lt;Sid&gt;</c>).</param>
/// <param name="AccountName"><c>DOMAIN\user</c>.</param>
/// <param name="ProfilePath">
/// Profile root, e.g. <c>C:\Users\anna</c> (normalized). <c>""</c> means UNKNOWN (R28): callers must not derive
/// folders from it (e.g. must not construct <c>WindowsKnownFolders</c> with it) and must treat profile-dependent
/// results as unknown.
/// </param>
/// <param name="IsForeignAdmin">
/// True if this process runs under a different account (SID) than the session user ("Fremd-Admin-Fall": per-user
/// programs are shown, but uninstall/forced removal is blocked for them).
/// </param>
public sealed record SessionUser(string Sid, string AccountName, string ProfilePath, bool IsForeignAdmin)
{
    private const string ProfileListKey = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

    /// <summary>Detects the session user of this process (see <see cref="Detect(IRegistryView, ISessionUserSource)"/>).</summary>
    public static SessionUser Detect(IRegistryView reg) => Detect(reg, new WindowsSessionUserSource());

    /// <summary>
    /// Session user (R27): the account of this process's OWN session (a UAC-elevated process runs in the session of
    /// the user who launched it — correct for RDP and fast user switching); only if that session cannot be determined,
    /// is session 0 or has no user, the account of the active console session. If no session user can be determined at
    /// all (no account, or it cannot be translated to a SID), the process identity is used
    /// (<see cref="IsForeignAdmin"/> = false).
    /// <para>
    /// <see cref="IsForeignAdmin"/> = session SID ≠ process SID (case-insensitive), independent of the profile (R28).
    /// Profile (R28): <c>ProfileList\&lt;SID&gt;\ProfileImagePath</c> → if unreadable and the SIDs are equal, this
    /// process's profile → otherwise <c>""</c> (unknown). R29: the folder is never guessed (e.g. from
    /// <c>ProfilesDirectory</c> + user name) — a wrong folder would point the leftover scan into another user's data.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">The process identity has no SID (anonymous token).</exception>
    public static SessionUser Detect(IRegistryView reg, ISessionUserSource source)
    {
        ArgumentNullException.ThrowIfNull(reg);
        ArgumentNullException.ThrowIfNull(source);

        var (currentSid, currentAccount) = source.GetCurrentIdentity();

        var account = SessionAccountName(source);
        var sid = account is null ? null : source.TranslateToSid(account);
        if (account is null || string.IsNullOrWhiteSpace(sid))
        {
            return new SessionUser(
                currentSid, currentAccount, ReadProfilePath(reg, currentSid) ?? source.GetCurrentProfilePath(), false);
        }

        var isForeign = !string.Equals(sid, currentSid, StringComparison.OrdinalIgnoreCase);
        var profile = ReadProfilePath(reg, sid)
                      ?? (isForeign ? "" : source.GetCurrentProfilePath()); // R29: never guess another user's folder
        return new SessionUser(sid, account, profile, isForeign);
    }

    /// <summary>Own session first (unless unknown or session 0), then the active console session.</summary>
    private static string? SessionAccountName(ISessionUserSource source)
    {
        if (source.GetOwnSessionId() is { } own and not 0
            && NonBlank(source.GetSessionAccountName(own)) is { } ownAccount)
            return ownAccount;

        return source.GetActiveConsoleSessionId() is { } console
            ? NonBlank(source.GetSessionAccountName(console))
            : null;
    }

    private static string? ReadProfilePath(IRegistryView reg, string sid) =>
        sid.Contains('\\') ? null : ReadExpandedPath(reg, $@"{ProfileListKey}\{sid}", "ProfileImagePath");

    /// <summary>
    /// REG_EXPAND_SZ path value (e.g. <c>%SystemDrive%\Users\x</c>) expanded and normalized; null if missing,
    /// unreadable or not a valid absolute path.
    /// </summary>
    private static string? ReadExpandedPath(IRegistryView reg, string key, string valueName)
    {
        if (!reg.CanRead(key, RegArch.X64)
            || !reg.GetValues(key, RegArch.X64).TryGetValue(valueName, out var value)
            || value is not string text
            || string.IsNullOrWhiteSpace(text))
            return null;

        try
        {
            return PathNormalizer.Normalize(text); // expands machine variables (%SystemDrive%)
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string? NonBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

/// <summary>Native seam of <see cref="SessionUser.Detect(IRegistryView, ISessionUserSource)"/> (replaced in tests).</summary>
public interface ISessionUserSource
{
    /// <summary>Session id of this process (<c>ProcessIdToSessionId</c>); null on failure.</summary>
    uint? GetOwnSessionId();

    /// <summary>Id of the active console session (<c>WTSGetActiveConsoleSessionId</c>); null if there is none.</summary>
    uint? GetActiveConsoleSessionId();

    /// <summary><c>DOMAIN\user</c> logged on in the session; null if unknown or nobody is logged on.</summary>
    string? GetSessionAccountName(uint sessionId);

    /// <summary>SID string of an account; null if it cannot be translated.</summary>
    string? TranslateToSid(string accountName);

    /// <summary>SID and <c>DOMAIN\user</c> of this process.</summary>
    (string Sid, string AccountName) GetCurrentIdentity();

    /// <summary>Profile folder of this process's user (fallback if the ProfileList has none).</summary>
    string GetCurrentProfilePath();
}

/// <summary>
/// <see cref="ISessionUserSource"/> over <c>ProcessIdToSessionId</c>, <c>WTSGetActiveConsoleSessionId</c>,
/// <c>WTSQuerySessionInformationW(WTSUserName/WTSDomainName)</c> and <see cref="NTAccount"/>/<see cref="WindowsIdentity"/>.
/// </summary>
internal sealed class WindowsSessionUserSource : ISessionUserSource
{
    private const uint NoConsoleSession = 0xFFFFFFFF;
    private const int WtsUserName = 5;
    private const int WtsDomainName = 7;
    private static readonly IntPtr CurrentServer = IntPtr.Zero;

    public uint? GetOwnSessionId() =>
        ProcessIdToSessionId((uint)Environment.ProcessId, out var session) ? session : null;

    public uint? GetActiveConsoleSessionId()
    {
        var session = WTSGetActiveConsoleSessionId();
        return session == NoConsoleSession ? null : session;
    }

    public string? GetSessionAccountName(uint sessionId)
    {
        var user = QuerySessionString(sessionId, WtsUserName);
        if (string.IsNullOrWhiteSpace(user))
            return null;

        var domain = QuerySessionString(sessionId, WtsDomainName);
        return string.IsNullOrWhiteSpace(domain) ? user : $@"{domain}\{user}";
    }

    public string? TranslateToSid(string accountName)
    {
        try
        {
            return new NTAccount(accountName).Translate(typeof(SecurityIdentifier)).Value;
        }
        catch (SystemException) // IdentityNotMappedException, ArgumentException, translation errors
        {
            return null;
        }
    }

    public (string Sid, string AccountName) GetCurrentIdentity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new InvalidOperationException("The process identity has no SID.");
        return (sid, identity.Name);
    }

    public string GetCurrentProfilePath() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string? QuerySessionString(uint session, int infoClass)
    {
        if (!WTSQuerySessionInformationW(CurrentServer, session, infoClass, out var buffer, out _))
            return null;

        try
        {
            return buffer == IntPtr.Zero ? null : Marshal.PtrToStringUni(buffer)?.Trim();
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                WTSFreeMemory(buffer);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(
        IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out uint bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
