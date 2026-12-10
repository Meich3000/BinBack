using BinBack.Core.Safety;

namespace BinBack.Core.Tests.Safety;

/// <summary>Read-only checks against the real machine's folder layout.</summary>
public class WindowsKnownFoldersTests
{
    private const string SessionProfile = @"C:\Users\SomeoneElse";

    [Fact]
    public void Machine_folders_match_the_running_system()
    {
        var folders = new WindowsKnownFolders(SessionProfile);
        string Special(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

        Assert.Equal(Special(Environment.SpecialFolder.Windows), folders.Windows, ignoreCase: true);
        Assert.Equal(Special(Environment.SpecialFolder.System), folders.System32, ignoreCase: true);
        Assert.Equal(Special(Environment.SpecialFolder.SystemX86), folders.SysWOW64, ignoreCase: true);
        Assert.Equal(Special(Environment.SpecialFolder.ProgramFiles), folders.ProgramFiles, ignoreCase: true);
        Assert.Equal(Special(Environment.SpecialFolder.ProgramFilesX86), folders.ProgramFilesX86, ignoreCase: true);
        Assert.Equal(Special(Environment.SpecialFolder.CommonApplicationData), folders.ProgramData, ignoreCase: true);
        Assert.Equal(Special(Environment.SpecialFolder.CommonProgramFiles), folders.CommonFiles, ignoreCase: true);
        Assert.Equal(Special(Environment.SpecialFolder.CommonProgramFilesX86), folders.CommonFilesX86, ignoreCase: true);
        Assert.Equal(Special(Environment.SpecialFolder.CommonDesktopDirectory), folders.PublicDesktop, ignoreCase: true);
        Assert.Equal(Special(Environment.SpecialFolder.CommonStartMenu), folders.CommonStartMenu, ignoreCase: true);

        var ownProfile = Special(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.GetDirectoryName(ownProfile), folders.UsersRoot, ignoreCase: true);
        Assert.Equal(Path.Combine(folders.UsersRoot, "Public"), folders.PublicProfile, ignoreCase: true);
        Assert.NotEqual(folders.ProgramFiles, folders.ProgramFilesX86, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Session_folders_derive_from_the_given_profile_not_the_process_user()
    {
        var folders = new WindowsKnownFolders(SessionProfile + @"\");

        Assert.Equal(SessionProfile, folders.SessionProfile);
        Assert.Equal($@"{SessionProfile}\AppData\Roaming", folders.SessionRoamingAppData);
        Assert.Equal($@"{SessionProfile}\AppData\Local", folders.SessionLocalAppData);
        Assert.Equal($@"{SessionProfile}\AppData\LocalLow", folders.SessionLocalLow);
        Assert.Equal($@"{SessionProfile}\AppData\Roaming\Microsoft\Windows\Start Menu", folders.SessionStartMenu);
        Assert.Equal($@"{SessionProfile}\Desktop", folders.SessionDesktop);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"relative\profile")]
    [InlineData(@"C:\")]
    public void Rejects_invalid_session_profile(string profile)
    {
        Assert.Throws<ArgumentException>(() => new WindowsKnownFolders(profile));
    }

    [Fact]
    public void Works_with_ProtectionRules()
    {
        var rules = new ProtectionRules(new WindowsKnownFolders(SessionProfile));

        Assert.True(rules.IsProtectedPath(Environment.GetFolderPath(Environment.SpecialFolder.System)));
        Assert.True(rules.IsProtectedPath($@"{SessionProfile}\AppData\Local"));
        Assert.False(rules.IsProtectedPath($@"{Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)}\BinBack-Test"));
    }

    [Fact]
    public void Windows_compatibility_junction_All_Users_cannot_reach_ProgramData_containers()
    {
        var folders = new WindowsKnownFolders(SessionProfile);
        var allUsers = Path.Join(folders.UsersRoot, "All Users");
        if (!Directory.Exists(allUsers))
            return; // junction not present on this system

        var rules = new ProtectionRules(folders);

        Assert.True(rules.IsProtectedPath(Path.Join(allUsers, "Microsoft")));
        Assert.True(rules.IsProtectedPath(Path.Join(allUsers, "Package Cache")));
        Assert.False(rules.IsProtectedPath(Path.Join(allUsers, "BinBack-Test-Vendor")));
    }
}
