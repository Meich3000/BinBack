using System.Runtime.InteropServices;

namespace BinBack.Core.Safety;

/// <summary>
/// <see cref="IKnownFolders"/> of the running Windows system. Machine folders come from
/// <see cref="Environment.GetFolderPath(Environment.SpecialFolder)"/> (64-bit process: <c>ProgramFiles</c> is the
/// 64-bit folder) and, where no <see cref="Environment.SpecialFolder"/> exists (<c>UserProfiles</c>, <c>Public</c>),
/// from <c>SHGetKnownFolderPath</c>. Session folders are derived from the session user's profile path given to the
/// constructor — never from this process's own profile, because the tool may run elevated under another account.
/// </summary>
/// <remarks>
/// Session folders are the default locations below the profile (<c>AppData\Roaming</c>, <c>AppData\Local</c>,
/// <c>AppData\LocalLow</c>, <c>Desktop</c>, <c>AppData\Roaming\Microsoft\Windows\Start Menu</c>); folder
/// redirection (e.g. Desktop moved to OneDrive) is not reflected. All values are normalized
/// (<see cref="PathNormalizer.Normalize"/>).
/// </remarks>
public sealed class WindowsKnownFolders : IKnownFolders
{
    private static readonly Guid FolderIdUserProfiles = new("0762D272-C50A-4BB0-A382-697DCD729B80");
    private static readonly Guid FolderIdPublic = new("DFDF76A2-C82A-4D63-906A-5644AC457385");

    /// <param name="sessionProfilePath">Profile root of the interactive session user, e.g. <c>C:\Users\anna</c>.</param>
    /// <exception cref="ArgumentException">The profile path is empty, relative or a drive root.</exception>
    /// <exception cref="InvalidOperationException">A machine folder cannot be resolved.</exception>
    public WindowsKnownFolders(string sessionProfilePath)
    {
        ArgumentNullException.ThrowIfNull(sessionProfilePath);
        string profile;
        try
        {
            profile = PathNormalizer.Normalize(sessionProfilePath);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"Invalid session profile path: '{sessionProfilePath}'.", nameof(sessionProfilePath), ex);
        }
        if (Path.GetPathRoot(profile)?.Length == profile.Length)
            throw new ArgumentException($"Session profile must not be a drive root: '{sessionProfilePath}'.", nameof(sessionProfilePath));

        Windows = Special(Environment.SpecialFolder.Windows);
        System32 = Special(Environment.SpecialFolder.System);
        SysWOW64 = Special(Environment.SpecialFolder.SystemX86);
        ProgramFiles = Special(Environment.SpecialFolder.ProgramFiles);
        ProgramFilesX86 = Special(Environment.SpecialFolder.ProgramFilesX86);
        ProgramData = Special(Environment.SpecialFolder.CommonApplicationData);
        CommonFiles = Special(Environment.SpecialFolder.CommonProgramFiles);
        CommonFilesX86 = Special(Environment.SpecialFolder.CommonProgramFilesX86);
        PublicDesktop = Special(Environment.SpecialFolder.CommonDesktopDirectory);
        CommonStartMenu = Special(Environment.SpecialFolder.CommonStartMenu);
        UsersRoot = KnownFolder(FolderIdUserProfiles, "UserProfiles");
        PublicProfile = KnownFolder(FolderIdPublic, "Public");

        SessionProfile = profile;
        SessionRoamingAppData = Path.Join(profile, "AppData", "Roaming");
        SessionLocalAppData = Path.Join(profile, "AppData", "Local");
        SessionLocalLow = Path.Join(profile, "AppData", "LocalLow");
        SessionStartMenu = Path.Join(SessionRoamingAppData, "Microsoft", "Windows", "Start Menu");
        SessionDesktop = Path.Join(profile, "Desktop");
    }

    public string Windows { get; }
    public string System32 { get; }
    public string SysWOW64 { get; }
    public string ProgramFiles { get; }
    public string ProgramFilesX86 { get; }
    public string ProgramData { get; }
    public string CommonFiles { get; }
    public string CommonFilesX86 { get; }
    public string UsersRoot { get; }
    public string PublicProfile { get; }
    public string PublicDesktop { get; }
    public string CommonStartMenu { get; }
    public string SessionProfile { get; }
    public string SessionRoamingAppData { get; }
    public string SessionLocalAppData { get; }
    public string SessionLocalLow { get; }
    public string SessionStartMenu { get; }
    public string SessionDesktop { get; }

    private static string Special(Environment.SpecialFolder folder)
    {
        var path = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(path))
            throw new InvalidOperationException($"Known folder {folder} cannot be resolved.");
        return PathNormalizer.Normalize(path);
    }

    private static string KnownFolder(Guid id, string name)
    {
        var hr = SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var pointer);
        try
        {
            var path = hr == 0 ? Marshal.PtrToStringUni(pointer) : null;
            if (string.IsNullOrEmpty(path))
                throw new InvalidOperationException($"Known folder {name} cannot be resolved (HRESULT 0x{hr:X8}).");
            return PathNormalizer.Normalize(path);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer); // documented: free even on failure; no-op for IntPtr.Zero
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folderId, uint flags, IntPtr token, out IntPtr path);
}
