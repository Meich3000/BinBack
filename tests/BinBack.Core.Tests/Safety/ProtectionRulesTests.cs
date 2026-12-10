using BinBack.Core.Safety;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Safety;

public class ProtectionRulesTests
{
    private const string CachedMsi = @"C:\Windows\Installer\1a2b3.msi";

    private readonly ProtectionRules _rules = new(new FakeKnownFolders(), new FakePathResolver());

    public static TheoryData<string> KnownFolderRoots()
    {
        var f = new FakeKnownFolders();
        return new TheoryData<string>(
            f.Windows, f.System32, f.SysWOW64, f.ProgramFiles, f.ProgramFilesX86, f.ProgramData, f.CommonFiles,
            f.CommonFilesX86, f.UsersRoot, f.PublicProfile, f.PublicDesktop, f.CommonStartMenu, f.SessionProfile,
            f.SessionRoamingAppData, f.SessionLocalAppData, f.SessionLocalLow, f.SessionStartMenu, f.SessionDesktop);
    }

    [Fact]
    public void Non_machine_variables_in_paths_are_not_expanded_R51()
    {
        var name = $"BINBACK_EVIL_{Guid.NewGuid():N}"; // unique: no other test sees it
        Environment.SetEnvironmentVariable(name, @"..\..\..\..\Windows");
        try
        {
            // Expanded, the path would be C:\Windows (protected); literal, it is an ordinary folder named %…%.
            Assert.False(_rules.IsProtectedPath($@"C:\Users\TestUser\AppData\Roaming\%{name}%"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Theory]
    [MemberData(nameof(KnownFolderRoots))]
    public void Every_known_folder_root_is_protected(string root)
    {
        Assert.True(_rules.IsProtectedPath(root));
        Assert.True(_rules.IsProtectedPath(root + @"\"));
        Assert.True(_rules.IsProtectedPath(root.ToUpperInvariant()));
        Assert.True(_rules.IsProtectedPath($@"\\?\{root}"));
    }

    [Theory]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32\x.dll")]
    [InlineData(@"C:\Windows\SysWOW64\drivers")]
    [InlineData(@"C:\Windows\Installer\1a2b3.msi")]
    [InlineData(@"C:\Windows\Installer")]
    [InlineData(@"C:\Windows\Temp\app\setup.exe")]
    [InlineData(@"%windir%\System32\x.dll")]
    [InlineData(@"C:\Program Files\..\Windows\notepad.exe")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files (x86)")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"C:\Program Files\Common Files")]
    [InlineData(@"C:\Users")]
    [InlineData(@"C:\Users\TestUser\AppData\Roaming")]
    [InlineData(@"C:\Users\TestUser\AppData\Local")]
    [InlineData(@"C:\Users\TestUser\AppData\LocalLow")]
    public void Protects_roots_and_windows_subtree(string path)
    {
        Assert.True(_rules.IsProtectedPath(path));
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"D:\")]
    [InlineData(@"C:\Users\TestUser\AppData")]                          // ancestor of AppData roots
    [InlineData(@"C:\Users\TestUser\AppData\Roaming\Microsoft")]        // ancestor of session start menu
    [InlineData(@"C:\Users\TestUser\AppData\Roaming\Microsoft\Windows")]
    [InlineData(@"C:\ProgramData\Microsoft\Windows")]                   // ancestor of common start menu
    [InlineData(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs")]
    [InlineData(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Startup")]
    [InlineData(@"C:\Users\TestUser\AppData\Roaming\Microsoft\Windows\Start Menu\Programs")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Packages")]
    [InlineData(@"C:\Users\Other")]                                     // every profile root
    [InlineData(@"C:\Users\Default")]
    [InlineData(@"C:\Users\Other\AppData")]
    [InlineData(@"C:\Users\Other\AppData\Roaming")]
    [InlineData(@"C:\Users\Other\AppData\Local")]
    [InlineData(@"C:\Users\Other\AppData\LocalLow")]
    [InlineData(@"C:\Windows.")]                                        // Win32 strips trailing dots
    [InlineData(@"C:\Windows\.")]
    [InlineData(@"C:\Program Files.")]
    [InlineData(@"C:\PROGRA~1")]                                        // 8.3 name of an existing root
    [InlineData(@"C:\PROGRA~2\")]
    public void Protects_drive_roots_ancestors_and_profile_roots(string path)
    {
        Assert.True(_rules.IsProtectedPath(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"relative\path")]
    [InlineData(@"C:relative")]
    [InlineData(@"\\server\share\dir")]
    [InlineData(@"\\localhost\C$\Program Files\Foo")]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume3\Program Files\Foo")]
    [InlineData(@"\\?\Volume{12345678-1234-1234-1234-123456789012}\Program Files\Foo")]
    [InlineData(@"C:\Windows::$DATA")]
    [InlineData(@"C:\Program Files\Foo:stream")]
    [InlineData(@"C:\Program Files\Foo\*")]
    [InlineData(@"C:\Program Files\Fo?")]
    [InlineData("%BINBACK_SURELY_UNDEFINED_VAR%\\Foo")]
    public void Unparseable_or_non_local_paths_are_protected(string path)
    {
        Assert.True(_rules.IsProtectedPath(path));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Foo")]
    [InlineData(@"C:\Program Files\Foo\")]
    [InlineData(@"C:\Program Files (x86)\Vendor\App\app.exe")]
    [InlineData(@"C:\Program Files\Common Files\Vendor")]
    [InlineData(@"C:\ProgramData\Foo")]
    [InlineData(@"C:\Users\TestUser\AppData\Roaming\Foo")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Foo\cache.db")]
    [InlineData(@"C:\Users\TestUser\AppData\LocalLow\Foo")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Packages\Vendor.App_abc123")]
    [InlineData(@"C:\Users\TestUser\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Foo.lnk")]
    [InlineData(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Foo")]
    [InlineData(@"C:\Users\TestUser\Desktop\Foo.lnk")]
    [InlineData(@"C:\Users\Public\Desktop\Foo.lnk")]
    [InlineData(@"C:\Users\TestUser\Documents\Foo")]
    [InlineData(@"C:\Windowsfoo")]                                       // separator boundary
    [InlineData(@"C:\Program Files2\Foo")]
    [InlineData(@"D:\Games\Foo")]
    [InlineData(@"\\?\C:\Program Files\Foo")]
    public void Paths_below_protected_roots_are_not_protected(string path)
    {
        Assert.False(_rules.IsProtectedPath(path));
    }

    [Fact]
    public void Allows_exact_cached_msi_only()
    {
        Assert.True(_rules.IsProtectedPath(CachedMsi));
        Assert.False(_rules.IsProtectedPath(CachedMsi, allowedCachedMsi: CachedMsi));
        Assert.False(_rules.IsProtectedPath(@"c:\windows\installer\1A2B3.MSI", allowedCachedMsi: $@"\\?\{CachedMsi}"));

        // any other file under Windows stays protected even when an MSI is allowed
        Assert.True(_rules.IsProtectedPath(@"C:\Windows\Installer\9z9z9.msi", allowedCachedMsi: CachedMsi));
        Assert.True(_rules.IsProtectedPath(@"C:\Windows\Installer", allowedCachedMsi: CachedMsi));
        Assert.True(_rules.IsProtectedPath(@"C:\Windows", allowedCachedMsi: CachedMsi));
        Assert.True(_rules.IsProtectedPath(@"C:\Windows\System32\x.dll", allowedCachedMsi: CachedMsi));
    }

    [Theory]
    [InlineData(@"C:\Windows\Installer\{GUID}\1a2b3.msi")]   // not directly in Installer
    [InlineData(@"C:\Windows\System32\1a2b3.msi")]           // wrong folder
    [InlineData(@"C:\Windows\Installer\1a2b3.msp")]          // not an .msi
    [InlineData(@"C:\Windows\Installer\1a2b3.msi.exe")]
    [InlineData(@"C:\Windows\Installer")]                    // the folder itself
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\Installer\..\..\Windows\Installer\.msi")]
    public void Allowed_cached_msi_must_be_an_msi_directly_in_Windows_Installer(string allowed)
    {
        Assert.True(_rules.IsProtectedPath(allowed, allowedCachedMsi: allowed));
    }

    [Fact]
    public void Allowed_cached_msi_does_not_unprotect_other_roots()
    {
        Assert.True(_rules.IsProtectedPath(@"C:\Program Files", allowedCachedMsi: @"C:\Program Files"));
        Assert.False(_rules.IsProtectedPath(@"C:\Program Files\Foo\x.msi", allowedCachedMsi: CachedMsi));
    }

    [Fact]
    public void Session_profile_outside_users_root_is_protected_with_its_ancestors()
    {
        var rules = new ProtectionRules(new FakeKnownFolders(@"D:\Profiles\anna"), new FakePathResolver());

        Assert.True(rules.IsProtectedPath(@"D:\Profiles\anna"));
        Assert.True(rules.IsProtectedPath(@"D:\Profiles"));
        Assert.True(rules.IsProtectedPath(@"D:\Profiles\anna\AppData\Local"));
        Assert.False(rules.IsProtectedPath(@"D:\Profiles\anna\AppData\Local\Foo"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"relative\Windows")]
    [InlineData(@"\\server\share\Windows")]
    public void Constructor_rejects_invalid_known_folders(string windows)
    {
        Assert.Throws<ArgumentException>(() => new ProtectionRules(new FakeKnownFolders { Windows = windows }, new FakePathResolver()));
    }

    [Theory]
    [InlineData(@"HKLM")]
    [InlineData(@"HKU")]
    [InlineData(@"HKCU")]
    [InlineData(@"HKCR")]
    [InlineData(@"HKEY_LOCAL_MACHINE")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001_Classes")]
    [InlineData(@"HKU\.DEFAULT")]
    [InlineData(@"HKLM\SOFTWARE")]
    [InlineData(@"hklm\software\")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft")]
    [InlineData(@"HKLM\SOFTWARE\Classes")]
    [InlineData(@"HKLM\SOFTWARE\Classes\Installer")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion")]       // ancestor of Uninstall
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Classes")]
    [InlineData(@"HKLM\SOFTWARE\Classes\WOW6432Node")]
    [InlineData(@"HKCR\WOW6432Node")]
    [InlineData(@"HKLM\SYSTEM")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services")]
    [InlineData(@"HKLM\SYSTEM\ControlSet001\Services")]
    [InlineData(@"HKLM\SAM")]                                              // every HKLM hive
    [InlineData(@"HKLM\HARDWARE")]
    [InlineData(@"HKCU\Software")]
    [InlineData(@"HKCU\Software\Microsoft")]
    [InlineData(@"HKCU\Software\Classes")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\Microsoft\Windows\CurrentVersion\Uninstall")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\Classes")]
    [InlineData(@"HKCR\Installer")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001_Classes\Installer")]
    [InlineData(@"HKLM\\SOFTWARE\\Microsoft")]                             // empty segments collapse
    public void Registry_roots_protected_as_key_not_subtree(string key)
    {
        Assert.True(_rules.IsProtectedRegistryKey(key));
    }

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Classes\Installer\Products\ABC")]
    [InlineData(@"HKLM\SOFTWARE\Classes\Installer\UpgradeCodes\DEF")]
    [InlineData(@"HKLM\SOFTWARE\Classes\Installer\Dependencies\Vendor.App")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{11111111-2222-3333-4444-555555555555}")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\App32")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\Products\ABC")]
    [InlineData(@"HKLM\SOFTWARE\Vendor\App")]
    [InlineData(@"HKLM\SOFTWARE\Vendor")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Vendor\App")]
    [InlineData(@"HKLM\SOFTWARE\Classes\CLSID\{11111111-2222-3333-4444-555555555555}")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\FooSvc")]
    [InlineData(@"HKCU\Software\Vendor\App")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\Vendor\App")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\Microsoft\Installer\Products\ABC")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001_Classes\CLSID\{11111111-2222-3333-4444-555555555555}")]
    [InlineData(@"HKCR\Installer\Products\ABC")]
    public void Registry_keys_below_protected_keys_are_not_protected(string key)
    {
        Assert.False(_rules.IsProtectedRegistryKey(key));
    }

    [Theory]
    // classes containers (R16)
    [InlineData(@"HKLM\SOFTWARE\Classes\CLSID")]
    [InlineData(@"HKLM\SOFTWARE\Classes\TypeLib")]
    [InlineData(@"HKLM\SOFTWARE\Classes\Installer\Products")]
    [InlineData(@"HKLM\SOFTWARE\Classes\Installer\Dependencies")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Classes\Interface")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001_Classes\AppID")]
    [InlineData(@"HKCR\CLSID")]
    [InlineData(@"HKCR\Installer\Patches")]
    // 32-bit COM containers (fix round 1)
    [InlineData(@"HKCR\WOW6432Node\CLSID")]
    [InlineData(@"HKCR\WOW6432Node\AppID")]
    [InlineData(@"HKLM\SOFTWARE\Classes\WOW6432Node\TypeLib")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Classes\WOW6432Node\Interface")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001_Classes\WOW6432Node\CLSID")]
    [InlineData(@"HKCU\Software\Classes\WOW6432Node\CLSID")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\Classes\WOW6432Node\AppID")]
    // top-level keys of user hives (R18)
    [InlineData(@"HKCU\Environment")]
    [InlineData(@"HKCU\Console")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Control Panel")]
    [InlineData(@"HKU\.DEFAULT\Software")]
    // MSI UserData containers with an arbitrary SID
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-21-9-8-7-500")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-21-9-8-7-500\Products")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\Components")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\Managed")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\Microsoft\Installer\Products")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\Microsoft\Installer\UpgradeCodes")]
    // Run / RunOnce / App Paths
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\Microsoft\Windows\CurrentVersion\RunOnce")]
    public void Registry_container_keys_are_protected(string key)
    {
        Assert.True(_rules.IsProtectedRegistryKey(key));
    }

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Classes\CLSID\{X}")]
    [InlineData(@"HKLM\SOFTWARE\Classes\Installer\Dependencies\Vendor.Bundle")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-21-9-8-7-500\Products\ABC")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\Components\DEF")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\foo.exe")]
    [InlineData(@"HKCR\TypeLib\{X}")]
    [InlineData(@"HKCR\WOW6432Node\CLSID\{X}")]
    [InlineData(@"HKLM\SOFTWARE\Classes\WOW6432Node\CLSID\{X}")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001_Classes\WOW6432Node\TypeLib\{X}")]
    [InlineData(@"HKCU\Environment\Sub")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001_Classes\Vendor.App.Document")]   // ProgIDs: _Classes top level stays deletable
    public void Children_of_registry_containers_are_not_protected(string key)
    {
        Assert.False(_rules.IsProtectedRegistryKey(key));
    }

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", false)]      // spec §7.3: Run/RunOnce values
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", false)]
    [InlineData(@"hklm\software\wow6432node\microsoft\windows\currentversion\run\", false)]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", false)]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\Microsoft\Windows\CurrentVersion\RunOnce", false)]
    [InlineData(@"HKLM\SOFTWARE\Classes\Installer\UpgradeCodes\DEF", false)]           // key not protected at all
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", true)]   // other protected keys
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", true)]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services", true)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft", true)]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\Microsoft\Windows\CurrentVersion", true)]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001", true)]
    [InlineData(@"HKLM", true)]
    [InlineData(@"HKXX\Software\Microsoft\Windows\CurrentVersion\Run", true)]
    public void Values_may_only_be_deleted_from_unprotected_keys_and_Run_containers(string key, bool protectedKey)
    {
        Assert.Equal(protectedKey, _rules.IsProtectedValueKey(key));
    }

    [Theory]
    [InlineData(@"C:\ProgramData\Package Cache")]
    [InlineData(@"C:\ProgramData\Microsoft")]
    [InlineData(@"C:\Program Files\WindowsApps")]
    [InlineData(@"C:\Program Files (x86)\InstallShield Installation Information")]
    [InlineData(@"C:\Users\TestUser\AppData\Roaming\Microsoft")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Microsoft")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Temp")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Programs")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Package Cache")]
    [InlineData(@"C:\Program Files\InstallShield Installation Information")]   // R18
    [InlineData(@"C:\Users\Other\AppData\Local\Microsoft")]                    // R18: every profile
    [InlineData(@"C:\Users\Other\AppData\Local\Temp")]
    [InlineData(@"C:\Users\Other\AppData\Local\Programs")]
    [InlineData(@"C:\Users\Other\AppData\Local\Package Cache")]
    [InlineData(@"C:\Users\Other\AppData\Local\Packages")]
    [InlineData(@"C:\Users\Other\AppData\Roaming\Microsoft")]
    public void Container_folders_are_protected(string path)
    {
        Assert.True(_rules.IsProtectedPath(path));
    }

    [Theory]
    [InlineData(@"C:\ProgramData\Package Cache\{11111111-2222-3333-4444-555555555555}")]
    [InlineData(@"C:\Program Files (x86)\InstallShield Installation Information\{11111111-2222-3333-4444-555555555555}")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Programs\Foo")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Temp\Foo")]
    [InlineData(@"C:\Users\Other\AppData\Local\Programs\Foo")]
    [InlineData(@"C:\Users\Other\AppData\Local\Package Cache\{11111111-2222-3333-4444-555555555555}")]
    [InlineData(@"C:\Program Files\InstallShield Installation Information\{11111111-2222-3333-4444-555555555555}")]
    public void Children_of_container_folders_are_not_protected(string path)
    {
        Assert.False(_rules.IsProtectedPath(path));
    }

    // R17: Windows' own compatibility junctions on this machine (German UI) and the generic English ones
    [Theory]
    [InlineData(@"C:\Users\All Users", @"C:\ProgramData", @"C:\Users\All Users\Microsoft")]
    [InlineData(@"C:\ProgramData\Anwendungsdaten", @"C:\ProgramData", @"C:\ProgramData\Anwendungsdaten\Package Cache")]
    [InlineData(@"C:\ProgramData\Startmenü", @"C:\ProgramData\Microsoft\Windows\Start Menu", @"C:\ProgramData\Startmenü\Programs")]
    [InlineData(@"C:\Users\TestUser\Lokale Einstellungen", @"C:\Users\TestUser\AppData\Local", @"C:\Users\TestUser\Lokale Einstellungen\Temp")]
    [InlineData(@"C:\Users\TestUser\Anwendungsdaten", @"C:\Users\TestUser\AppData\Roaming", @"C:\Users\TestUser\Anwendungsdaten\Microsoft")]
    [InlineData(@"C:\Documents and Settings", @"C:\Users", @"C:\Documents and Settings\Other\AppData")]
    [InlineData(@"D:\Link", @"C:\Windows", @"D:\Link\System32\x.dll")]
    public void Protected_roots_reached_through_links_are_protected(string link, string target, string path)
    {
        var rules = new ProtectionRules(new FakeKnownFolders(), new FakePathResolver().AddLink(link, target));

        Assert.False(_rules.IsProtectedPath(path)); // lexically the path looks harmless ...
        Assert.True(rules.IsProtectedPath(path));   // ... but resolves to a protected root
    }

    [Fact]
    public void Children_reached_through_links_follow_the_target_rules()
    {
        var rules = new ProtectionRules(new FakeKnownFolders(),
            new FakePathResolver().AddLink(@"C:\Users\All Users", @"C:\ProgramData"));

        Assert.False(rules.IsProtectedPath(@"C:\Users\All Users\Vendor\App"));
    }

    [Fact]
    public void Unresolvable_existing_prefix_is_protected()
    {
        var rules = new ProtectionRules(new FakeKnownFolders(),
            new FakePathResolver().AddUnresolvable(@"C:\Program Files\Locked"));

        Assert.True(rules.IsProtectedPath(@"C:\Program Files\Locked\x.dll"));
        Assert.False(rules.IsProtectedPath(@"C:\Program Files\Other\x.dll"));
    }

    [Fact]
    public void Link_resolving_to_a_non_local_path_is_protected()
    {
        var rules = new ProtectionRules(new FakeKnownFolders(),
            new FakePathResolver().AddLink(@"C:\Program Files\Net", @"\\server\share\dir"));

        Assert.True(rules.IsProtectedPath(@"C:\Program Files\Net\x.dll"));
    }

    [Fact]
    public void Allowed_cached_msi_reached_through_a_link_is_still_checked_against_the_target()
    {
        var rules = new ProtectionRules(new FakeKnownFolders(),
            new FakePathResolver().AddLink(@"C:\Program Files\Inst", @"C:\Windows\Installer"));

        Assert.True(rules.IsProtectedPath(@"C:\Program Files\Inst\1a2b3.msi"));
        Assert.False(rules.IsProtectedPath(CachedMsi, allowedCachedMsi: CachedMsi));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"\")]
    [InlineData(@"HKXX\Software\Vendor")]
    [InlineData(@"SOFTWARE\Vendor")]
    public void Unparseable_registry_keys_are_protected(string key)
    {
        Assert.True(_rules.IsProtectedRegistryKey(key));
    }
}
