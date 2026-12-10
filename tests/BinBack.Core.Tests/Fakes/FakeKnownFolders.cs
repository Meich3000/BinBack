using BinBack.Core.Safety;

namespace BinBack.Core.Tests.Fakes;

/// <summary>
/// <see cref="IKnownFolders"/> with the default Windows 11 layout on drive C:. Session folders are derived
/// from the profile passed to the constructor (default <c>C:\Users\TestUser</c>); every property can be overridden.
/// </summary>
public sealed class FakeKnownFolders : IKnownFolders
{
    public FakeKnownFolders(string sessionProfile = @"C:\Users\TestUser")
    {
        SessionProfile = sessionProfile;
        SessionRoamingAppData = $@"{sessionProfile}\AppData\Roaming";
        SessionLocalAppData = $@"{sessionProfile}\AppData\Local";
        SessionLocalLow = $@"{sessionProfile}\AppData\LocalLow";
        SessionStartMenu = $@"{sessionProfile}\AppData\Roaming\Microsoft\Windows\Start Menu";
        SessionDesktop = $@"{sessionProfile}\Desktop";
    }

    public string Windows { get; set; } = @"C:\Windows";
    public string System32 { get; set; } = @"C:\Windows\System32";
    public string SysWOW64 { get; set; } = @"C:\Windows\SysWOW64";
    public string ProgramFiles { get; set; } = @"C:\Program Files";
    public string ProgramFilesX86 { get; set; } = @"C:\Program Files (x86)";
    public string ProgramData { get; set; } = @"C:\ProgramData";
    public string CommonFiles { get; set; } = @"C:\Program Files\Common Files";
    public string CommonFilesX86 { get; set; } = @"C:\Program Files (x86)\Common Files";
    public string UsersRoot { get; set; } = @"C:\Users";
    public string PublicProfile { get; set; } = @"C:\Users\Public";
    public string PublicDesktop { get; set; } = @"C:\Users\Public\Desktop";
    public string CommonStartMenu { get; set; } = @"C:\ProgramData\Microsoft\Windows\Start Menu";
    public string SessionProfile { get; set; }
    public string SessionRoamingAppData { get; set; }
    public string SessionLocalAppData { get; set; }
    public string SessionLocalLow { get; set; }
    public string SessionStartMenu { get; set; }
    public string SessionDesktop { get; set; }
}
