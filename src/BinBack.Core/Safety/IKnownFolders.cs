namespace BinBack.Core.Safety;

/// <summary>
/// Well-known folders the protection rules are built from. Every value is an absolute local path
/// (e.g. <c>C:\Windows</c>); <see cref="ProtectionRules"/> normalizes them and rejects empty or relative values.
/// "Session" folders belong to the interactive session user, which may differ from the account the tool runs
/// under (the tool runs elevated, possibly as another administrator).
/// </summary>
public interface IKnownFolders
{
    /// <summary>Windows directory, e.g. <c>C:\Windows</c>. Its whole subtree is protected.</summary>
    string Windows { get; }

    /// <summary>64-bit system directory, e.g. <c>C:\Windows\System32</c>.</summary>
    string System32 { get; }

    /// <summary>32-bit system directory, e.g. <c>C:\Windows\SysWOW64</c>.</summary>
    string SysWOW64 { get; }

    /// <summary>64-bit Program Files, e.g. <c>C:\Program Files</c>.</summary>
    string ProgramFiles { get; }

    /// <summary>32-bit Program Files, e.g. <c>C:\Program Files (x86)</c>.</summary>
    string ProgramFilesX86 { get; }

    /// <summary>Machine-wide application data, e.g. <c>C:\ProgramData</c>.</summary>
    string ProgramData { get; }

    /// <summary>64-bit Common Files, e.g. <c>C:\Program Files\Common Files</c>.</summary>
    string CommonFiles { get; }

    /// <summary>32-bit Common Files, e.g. <c>C:\Program Files (x86)\Common Files</c>.</summary>
    string CommonFilesX86 { get; }

    /// <summary>Parent of all user profiles, e.g. <c>C:\Users</c>.</summary>
    string UsersRoot { get; }

    /// <summary>Public profile, e.g. <c>C:\Users\Public</c>.</summary>
    string PublicProfile { get; }

    /// <summary>Desktop shown to all users, e.g. <c>C:\Users\Public\Desktop</c>.</summary>
    string PublicDesktop { get; }

    /// <summary>Start menu of all users, e.g. <c>C:\ProgramData\Microsoft\Windows\Start Menu</c>.</summary>
    string CommonStartMenu { get; }

    /// <summary>Profile root of the session user, e.g. <c>C:\Users\anna</c>.</summary>
    string SessionProfile { get; }

    /// <summary><c>&lt;SessionProfile&gt;\AppData\Roaming</c>.</summary>
    string SessionRoamingAppData { get; }

    /// <summary><c>&lt;SessionProfile&gt;\AppData\Local</c>.</summary>
    string SessionLocalAppData { get; }

    /// <summary><c>&lt;SessionProfile&gt;\AppData\LocalLow</c>.</summary>
    string SessionLocalLow { get; }

    /// <summary>Start menu of the session user, <c>&lt;SessionRoamingAppData&gt;\Microsoft\Windows\Start Menu</c>.</summary>
    string SessionStartMenu { get; }

    /// <summary>Desktop of the session user, <c>&lt;SessionProfile&gt;\Desktop</c>.</summary>
    string SessionDesktop { get; }
}
