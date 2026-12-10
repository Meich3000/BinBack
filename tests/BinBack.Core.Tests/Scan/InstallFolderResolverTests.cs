using System.IO.Abstractions.TestingHelpers;
using BinBack.Core.Model;
using BinBack.Core.Scan;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Scan;

public class InstallFolderResolverTests
{
    private readonly MockFileSystem _fs = new();
    private readonly FakeKnownFolders _folders = new();
    private readonly FakePathResolver _links = new();

    private const string SessionSid = "S-1-5-21-1000";
    private const string OtherSid = "S-1-5-21-2000";

    private InstallFolderResolver Resolver() => new(_fs, _folders, _links, SessionSid);

    private static InstalledProgram Entry(
        string id, string? installLocation = null, string? displayIcon = null, string? uninstallString = null,
        string? publisher = null, bool isSystemComponent = false, string? displayName = null,
        string? productCode = null, string[]? chainedProductCodes = null, string? userSid = null) =>
        new(id, displayName ?? id, publisher, "1.0", ProgramKind.Exe,
            userSid is null ? ProgramScope.Machine : ProgramScope.User, RegArch.X64,
            installLocation, uninstallString, null, displayIcon,
            null, null, productCode,
            userSid is null
                ? $@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{id}"
                : $@"HKU\{userSid}\Software\Microsoft\Windows\CurrentVersion\Uninstall\{id}",
            isSystemComponent, false, null, null, null)
        {
            ChainedProductCodes = chainedProductCodes ?? [],
        };

    private InstallFolder? Resolve(InstalledProgram p, params InstalledProgram[] others) =>
        Resolver().Resolve(p, [p, .. others]);

    // ---- Rule 1: InstallLocation ----

    [Fact]
    public void Uses_existing_InstallLocation()
    {
        _fs.AddDirectory(@"C:\Program Files\Foo App");
        var p = Entry("Foo", installLocation: @"C:\Program Files\Foo App\",
            displayIcon: @"C:\Program Files\Other\other.exe");

        var folder = Resolve(p);

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo App", true), folder);
    }

    [Fact]
    public void Quoted_InstallLocation_is_accepted()
    {
        _fs.AddDirectory(@"C:\Program Files\Foo App");
        var p = Entry("Foo", installLocation: "\"C:\\Program Files\\Foo App\\\"");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo App", true), Resolve(p));
    }

    [Fact]
    public void Missing_InstallLocation_falls_through_to_derivation()
    {
        var p = Entry("Foo", installLocation: @"C:\Program Files\Gone",
            displayIcon: @"C:\Program Files\Foo\foo.exe,0", uninstallString: @"C:\Program Files\Foo\uninst.exe");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", true), Resolve(p));
    }

    [Fact]
    public void InstallLocation_with_session_variable_resolves_against_session_user()
    {
        _fs.AddDirectory(@"C:\Users\TestUser\AppData\Local\Programs\Foo");
        var p = Entry("Foo", installLocation: @"%LOCALAPPDATA%\Programs\Foo");

        Assert.Equal(new InstallFolder(@"C:\Users\TestUser\AppData\Local\Programs\Foo", true), Resolve(p));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\Windows\Installer\{11111111-2222-3333-4444-555555555555}")]
    [InlineData(@"C:\ProgramData\Package Cache\{11111111-2222-3333-4444-555555555555}")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Temp\setup")]
    [InlineData(@"C:\Program Files\Common Files")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Programs")]
    [InlineData(@"C:\")]
    public void InstallLocation_in_system_cache_temp_or_protected_folder_returns_null(string location)
    {
        _fs.AddDirectory(location);
        var p = Entry("Foo", installLocation: location, displayIcon: @"C:\Program Files\Foo\foo.exe");

        Assert.Null(Resolve(p));
    }

    // ---- Rule 2: derivation from DisplayIcon / UninstallString ----

    // P1 (review 2026-12-10): without InstallLocation a folder is reliable only if DisplayIcon and uninstaller agree.

    [Fact]
    public void Agreeing_DisplayIcon_and_uninstaller_give_a_reliable_folder()
    {
        var p = Entry("Foo", installLocation: null, displayIcon: "\"C:\\Program Files\\Foo\\foo.exe\",0",
            uninstallString: "\"C:\\Program Files\\Foo\\unins000.exe\" /SILENT");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", true), Resolve(p));
    }

    [Fact]
    public void Nested_DisplayIcon_and_uninstaller_give_the_outer_folder()
    {
        var p = Entry("Foo", displayIcon: @"C:\Program Files\Foo\bin\foo.exe,0",
            uninstallString: @"C:\Program Files\Foo\uninst.exe /S");
        var q = Entry("Bar", displayIcon: @"C:\Program Files\Bar\bar.ico",
            uninstallString: @"C:\Program Files\Bar\Uninstall\remove.exe");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", true), Resolve(p));
        Assert.Equal(new InstallFolder(@"C:\Program Files\Bar", true), Resolve(q));
    }

    [Fact]
    public void Contradicting_DisplayIcon_and_uninstaller_give_no_folder()
    {
        // e.g. an icon in a shared icon folder: never offered for recursive deletion
        var p = Entry("Foo", installLocation: null, displayIcon: "\"C:\\Program Files\\Shared Icons\\foo.ico\",0",
            uninstallString: @"C:\Program Files\Foo\uninst.exe /S");

        Assert.Null(Resolve(p));
    }

    [Fact]
    public void DisplayIcon_alone_gives_an_unreliable_folder()
    {
        var p = Entry("Foo", displayIcon: @"C:\Program Files\Shared Icons\foo.ico");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Shared Icons", false), Resolve(p));
    }

    [Fact]
    public void Uninstaller_alone_gives_an_unreliable_folder()
    {
        var p = Entry("Foo", installLocation: "  ", displayIcon: null,
            uninstallString: "\"C:\\Program Files (x86)\\Foo\\unins000.exe\" /SILENT");

        Assert.Equal(new InstallFolder(@"C:\Program Files (x86)\Foo", false), Resolve(p));
    }

    [Fact]
    public void An_unusable_second_signal_does_not_confirm_the_first()
    {
        // typical MSI without InstallLocation: the uninstaller is msiexec in System32 (excluded)
        var p = Entry("Foo", displayIcon: @"C:\Program Files\Foo\foo.exe,0",
            uninstallString: "MsiExec.exe /X{11111111-2222-3333-4444-555555555555}");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", false), Resolve(p));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\shell32.dll,-21")]
    [InlineData(@"C:\Windows\Installer\{11111111-2222-3333-4444-555555555555}\icon.ico")]
    [InlineData(@"%SystemRoot%\System32\msiexec.exe")]
    [InlineData(@"C:\ProgramData\Package Cache\{11111111-2222-3333-4444-555555555555}\setup.exe,0")]
    [InlineData(@"C:\Program Files (x86)\InstallShield Installation Information\{11111111-2222-3333-4444-555555555555}\setup.exe")]
    [InlineData(@"C:\Program Files\InstallShield Installation Information\{11111111-2222-3333-4444-555555555555}\setup.exe")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Temp\is-ABCDE.tmp\setup.exe")]
    [InlineData(@"%TEMP%\is-ABCDE.tmp\setup.exe")]
    [InlineData(@"C:\Users\OtherAdmin\AppData\Local\Temp\setup\setup.exe")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Package Cache\{11111111-2222-3333-4444-555555555555}\bundle.exe")]
    [InlineData(@"C:\Windows\Temp\setup\setup.exe")]
    public void Rejects_derivation_from_system_cache_temp_paths(string path)
    {
        var p = Entry("Foo", displayIcon: path, uninstallString: $"\"{path}\" /uninstall");

        Assert.Null(Resolve(p));
    }

    [Fact]
    public void Hostile_process_temp_path_is_ignored_R51()
    {
        // Under UAC the process TEMP comes from HKCU\Environment; it must not decide anything (here: exclude Program Files).
        var fs = new HostileTempFileSystem(@"C:\Program Files\");
        var p = Entry("Foo", displayIcon: @"C:\Program Files\Foo\foo.exe,0",
            uninstallString: @"C:\Program Files\Foo\uninst.exe");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", true),
            new InstallFolderResolver(fs, _folders, _links, SessionSid).Resolve(p, [p]));
    }

    private sealed class HostileTempFileSystem : MockFileSystem
    {
        private readonly HostilePath _path;

        public HostileTempFileSystem(string temp) => _path = new HostilePath(this, temp);

        public override System.IO.Abstractions.IPath Path => _path ?? base.Path;

        private sealed class HostilePath(IMockFileDataAccessor fs, string temp) : MockPath(fs)
        {
            public override string GetTempPath() => temp;
        }
    }

    [Fact]
    public void Excluded_icon_falls_back_to_uninstaller_as_single_signal()
    {
        var p = Entry("Foo", displayIcon: @"C:\Windows\Installer\{11111111-2222-3333-4444-555555555555}\icon.ico",
            uninstallString: @"C:\Program Files\Foo\uninstall.exe /S");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", false), Resolve(p)); // P1: one signal only
    }

    [Fact]
    public void Msiexec_uninstall_string_yields_no_folder()
    {
        var p = Entry("Foo", displayIcon: null,
            uninstallString: "MsiExec.exe /X{11111111-2222-3333-4444-555555555555}");

        Assert.Null(Resolve(p));
    }

    [Theory]
    [InlineData(@"C:\Program Files\foo.exe")]
    [InlineData(@"C:\ProgramData\foo.exe")]
    [InlineData(@"C:\foo.exe")]
    [InlineData(@"C:\Users\TestUser\AppData\Local\Programs\foo.exe")]
    public void Derived_protected_folder_returns_null(string icon)
    {
        var p = Entry("Foo", displayIcon: icon);

        Assert.Null(Resolve(p));
    }

    [Fact]
    public void Derived_folder_linked_into_excluded_area_returns_null()
    {
        _links.AddLink(@"C:\Program Files\Linked", @"C:\ProgramData\Package Cache\{11111111-2222-3333-4444-555555555555}");
        var p = Entry("Foo", displayIcon: @"C:\Program Files\Linked\setup.exe");

        Assert.Null(Resolve(p));
    }

    [Fact]
    public void Derived_folder_linked_into_Windows_returns_null()
    {
        _links.AddLink(@"C:\Program Files\Linked", @"C:\Windows\System32");
        var p = Entry("Foo", displayIcon: @"C:\Program Files\Linked\foo.exe");

        Assert.Null(Resolve(p));
    }

    [Fact]
    public void Unresolvable_derived_folder_returns_null()
    {
        _links.AddUnresolvable(@"C:\Program Files\Locked");
        var p = Entry("Foo", displayIcon: @"C:\Program Files\Locked\foo.exe");

        Assert.Null(Resolve(p));
    }

    [Theory]
    [InlineData("relative\\foo.exe")]
    [InlineData("C:foo.exe")]
    [InlineData("::<>|")]
    [InlineData(@"\\server\share\Foo\foo.exe")]
    [InlineData(@"\\?\Volume{11111111-2222-3333-4444-555555555555}\Foo\foo.exe")]
    public void Invalid_paths_yield_null_without_throwing(string path)
    {
        var p = Entry("Foo", installLocation: path, displayIcon: path, uninstallString: path);

        Assert.Null(Resolve(p));
    }

    // ---- Rule 3: reliability ----

    [Theory]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files\")]
    [InlineData(@"C:\Program Files (x86)")]
    [InlineData(@"C:\ProgramData")]
    public void ProgramFiles_root_is_not_reliable(string location)
    {
        _fs.AddDirectory(location);
        var p = Entry("Foo", installLocation: location, displayIcon: @"C:\Program Files\Foo\foo.exe");

        Assert.Null(Resolve(p));
    }

    [Theory]
    [InlineData("Dell Inc.")]
    [InlineData("Dell, Inc.")]
    [InlineData("DELL")]
    [InlineData("Dell Inc")]
    public void Publisher_level_folder_is_not_reliable(string publisher)
    {
        _fs.AddDirectory(@"C:\Program Files\Dell");
        var p = Entry("Dell Core Services", installLocation: @"C:\Program Files\Dell", publisher: publisher);

        Assert.Equal(new InstallFolder(@"C:\Program Files\Dell", false), Resolve(p));
    }

    [Theory]
    [InlineData(@"C:\Program Files (x86)\Contoso", "Contoso Ltd.")]
    [InlineData(@"C:\ProgramData\Contoso", "Contoso GmbH")]
    [InlineData(@"C:\Program Files\Contoso", "Contoso Co., Ltd.")]
    [InlineData(@"C:\Program Files\Contoso", "Contoso Corporation")]
    [InlineData(@"C:\Program Files\Contoso", "Contoso Corp.")]
    [InlineData(@"C:\Program Files\Contoso", "Contoso LLC")]
    [InlineData(@"C:\Program Files\Contoso", "Contoso AG")]
    [InlineData(@"C:\Program Files\Contoso", "Contoso S.A.")]
    [InlineData(@"C:\Program Files\Contoso Inc", "Contoso")]
    [InlineData(@"C:\Program Files\Contoso", "Contoso Technologies, Ltd.")] // F proper prefix of P, D "App"
    public void Publisher_level_folder_detected_below_every_root_and_suffix(string location, string publisher)
    {
        _fs.AddDirectory(location);
        var p = Entry("App", installLocation: location, publisher: publisher);

        Assert.Equal(new InstallFolder(location, false), Resolve(p));
    }

    [Fact]
    public void Publisher_level_folder_detected_for_derived_folder()
    {
        var p = Entry("App", displayIcon: @"C:\Program Files\Dell\app.exe", publisher: "Dell Inc.");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Dell", false), Resolve(p));
    }

    [Theory]
    [InlineData("Fabrikam Inc.")]
    [InlineData(null)]
    [InlineData("Inc.")]
    [InlineData("  ")]
    public void Folder_not_named_after_publisher_is_reliable(string? publisher)
    {
        _fs.AddDirectory(@"C:\Program Files\Contoso");
        var p = Entry("App", installLocation: @"C:\Program Files\Contoso", publisher: publisher);

        Assert.Equal(new InstallFolder(@"C:\Program Files\Contoso", true), Resolve(p));
    }

    [Theory]
    [InlineData("Fabrikamag")]
    [InlineData("Fabrikaminc")]
    [InlineData("FabrikamLtd")]
    public void Publisher_suffix_is_only_stripped_as_whole_word(string publisher)
    {
        // Stripping "ag"/"inc"/"Ltd" from inside the word would leave "Fabrikam", equal to the folder name.
        // Kept intact, "Fabrikam" is a prefix of the publisher but not at a word boundary.
        _fs.AddDirectory(@"C:\Program Files\Fabrikam");
        var p = Entry("App", installLocation: @"C:\Program Files\Fabrikam", publisher: publisher);

        Assert.Equal(new InstallFolder(@"C:\Program Files\Fabrikam", true), Resolve(p));
    }

    // ---- R19: publisher folder vs. product folder ----

    [Theory]
    [InlineData(@"C:\Program Files\Mozilla Firefox", "Mozilla", "Mozilla Firefox (x64 de)")] // P prefix of F
    [InlineData(@"C:\Program Files\Notepad++", "Notepad++ Team", "Notepad++ (64-bit x64)")] // exception via D
    [InlineData(@"C:\Program Files\Contoso", "Contoso Technologies", "Contoso")] // D equals F
    [InlineData(@"C:\Program Files (x86)\Contoso Suite", "Contoso, Inc.", "Contoso Suite 2024")]
    [InlineData(@"C:\Program Files\Foo", "Foo Software", "Foo 2.3.1 x64")] // R21 core "Foo"
    [InlineData(@"C:\Program Files\Foo", "Foo Software", "Foo - v2.0b (64-bit)")]
    [InlineData(@"C:\Program Files\Foo", "Foo Software", "Foo, 32bit (de) (Beta)")]
    [InlineData(@"C:\Program Files\Foo", "Foo Software", "FOO ARM64 1.0")]
    public void Product_folder_named_like_publisher_is_reliable(string location, string publisher, string displayName)
    {
        _fs.AddDirectory(location);
        var p = Entry("App", installLocation: location, publisher: publisher, displayName: displayName);

        Assert.Equal(new InstallFolder(location, true), Resolve(p));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Dell", "Dell, Inc.", "Dell Core Services")] // F == P: D exception does not apply
    [InlineData(@"C:\Program Files\Adobe", "Adobe Inc.", "Adobe Acrobat (64-bit)")] // F == P
    [InlineData(@"C:\Program Files\Contoso", "Contoso Technologies", "Fabrikam Viewer")] // F prefix of P, D unrelated
    [InlineData(@"C:\Program Files\Contoso", "Contoso Technologies", "Contosoviewer")] // D: no word boundary after F
    [InlineData(@"C:\Program Files\Dell", "Dell Technologies", "Dell Core Services")] // R21: core != F, no sub-entries
    [InlineData(@"C:\Program Files\Contoso", "Contoso Technologies", "Contoso Viewer 2.0 (x64)")] // core "Contoso Viewer"
    [InlineData(@"C:\Program Files\Foo", "Foo Software", "2.0 x64")] // empty core
    public void Publisher_folder_is_unreliable_even_with_matching_display_name(
        string location, string publisher, string displayName)
    {
        _fs.AddDirectory(location);
        var p = Entry("App", installLocation: location, publisher: publisher, displayName: displayName);

        Assert.Equal(new InstallFolder(location, false), Resolve(p));
    }

    [Fact]
    public void Product_folder_exception_is_still_subject_to_other_entries()
    {
        _fs.AddDirectory(@"C:\Program Files\Notepad++");
        var p = Entry("Npp", installLocation: @"C:\Program Files\Notepad++", publisher: "Notepad++ Team",
            displayName: "Notepad++ (64-bit x64)");
        var plugin = Entry("Plugin", displayIcon: @"C:\Program Files\Notepad++\plugins\x\x.dll");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Notepad++", false), Resolve(p, plugin));
    }

    // ---- R20: entries of the same product do not make the folder shared ----

    private const string BundleCode = "{AAAAAAAA-0000-0000-0000-000000000001}";
    private const string MsiCode = "{BBBBBBBB-0000-0000-0000-000000000002}";

    [Fact]
    public void Chained_msi_of_this_bundle_is_ignored()
    {
        _fs.AddDirectory(@"C:\Program Files\Suite");
        var bundle = Entry("Bundle", installLocation: @"C:\Program Files\Suite", productCode: BundleCode,
            chainedProductCodes: [MsiCode.ToLowerInvariant()]);
        var msi = Entry("Msi", installLocation: @"C:\Program Files\Suite\", displayName: "Suite Core",
            productCode: MsiCode);

        Assert.Equal(new InstallFolder(@"C:\Program Files\Suite", true), Resolve(bundle, msi));
        Assert.Equal(new InstallFolder(@"C:\Program Files\Suite", true), Resolve(msi, bundle));
    }

    [Fact]
    public void Unrelated_msi_in_folder_is_not_ignored_by_chain_rule()
    {
        _fs.AddDirectory(@"C:\Program Files\Suite");
        var bundle = Entry("Bundle", installLocation: @"C:\Program Files\Suite", productCode: BundleCode,
            chainedProductCodes: [MsiCode]);
        var other = Entry("Other", installLocation: @"C:\Program Files\Suite\Other",
            productCode: "{CCCCCCCC-0000-0000-0000-000000000003}");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Suite", false), Resolve(bundle, other));
    }

    [Fact]
    public void Duplicate_registration_of_same_product_is_ignored()
    {
        _fs.AddDirectory(@"C:\Program Files\Foo");
        var machine = Entry("Machine|X64|Foo", installLocation: @"C:\Program Files\Foo", displayName: "Foo App");
        var user = Entry("User|X64|Foo", installLocation: "\"c:\\program files\\foo\\\"", displayName: "FOO APP",
            displayIcon: @"C:\Program Files\Foo\foo.exe");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", true), Resolve(machine, user));
    }

    [Theory]
    [InlineData("Foo App Helper", @"C:\Program Files\Foo")] // different DisplayName
    [InlineData("Foo App", @"C:\Program Files\Foo\sub")] // different InstallLocation
    [InlineData("Foo App", null)] // other has no InstallLocation
    public void Same_name_or_same_location_alone_is_no_duplicate(string otherName, string? otherLocation)
    {
        _fs.AddDirectory(@"C:\Program Files\Foo");
        var p = Entry("A", installLocation: @"C:\Program Files\Foo", displayName: "Foo App");
        var other = Entry("B", installLocation: otherLocation, displayName: otherName,
            displayIcon: @"C:\Program Files\Foo\helper.exe");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", false), Resolve(p, other));
    }

    [Fact]
    public void Depth_two_folder_named_like_publisher_is_reliable()
    {
        _fs.AddDirectory(@"C:\Program Files\Vendor\Dell");
        var p = Entry("App", installLocation: @"C:\Program Files\Vendor\Dell", publisher: "Dell Inc.");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Vendor\Dell", true), Resolve(p));
    }

    [Fact]
    public void Dell_case_vendor_folder_is_unreliable_and_product_folders_are_reliable()
    {
        _fs.AddDirectory(@"C:\Program Files\Dell\Update");
        _fs.AddDirectory(@"C:\Program Files\Dell\SupportAssistAgent");
        var core = Entry("Dell Core Services", installLocation: @"C:\Program Files\Dell\", publisher: "Dell, Inc.");
        var update = Entry("Dell Update for Windows Universal", installLocation: @"C:\Program Files\Dell\Update\",
            publisher: "Dell Inc.");
        var assist = Entry("Dell SupportAssist", installLocation: @"C:\Program Files\Dell\SupportAssistAgent\",
            publisher: "Dell Inc.");
        InstalledProgram[] all = [core, update, assist];
        var resolver = Resolver();

        Assert.Equal(new InstallFolder(@"C:\Program Files\Dell", false), resolver.Resolve(core, all));
        Assert.Equal(new InstallFolder(@"C:\Program Files\Dell\Update", true), resolver.Resolve(update, all));
        Assert.Equal(new InstallFolder(@"C:\Program Files\Dell\SupportAssistAgent", true), resolver.Resolve(assist, all));
    }

    [Fact]
    public void Dell_vendor_folder_with_unrelated_publisher_is_still_unreliable_because_of_sub_entries()
    {
        _fs.AddDirectory(@"C:\Program Files\Dell\Update");
        var core = Entry("Core", installLocation: @"C:\Program Files\Dell", publisher: "Someone Else");
        var update = Entry("Update", installLocation: @"C:\Program Files\Dell\Update");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Dell", false), Resolve(core, update));
    }

    [Fact]
    public void Folder_shared_with_other_entry_is_not_reliable()
    {
        _fs.AddDirectory(@"C:\Program Files\Suite");
        var p = Entry("Suite", installLocation: @"C:\Program Files\Suite");
        var other = Entry("Suite Addon", displayIcon: @"C:\Program Files\Suite\addon.exe,0");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Suite", false), Resolve(p, other));
    }

    [Fact]
    public void Folder_shared_with_hidden_system_component_uninstaller_is_not_reliable()
    {
        _fs.AddDirectory(@"C:\Program Files\Suite");
        var p = Entry("Suite", installLocation: @"C:\Program Files\Suite");
        var hidden = Entry("Suite Runtime", uninstallString: @"C:\Program Files\Suite\runtime\uninst.exe /S",
            isSystemComponent: true);

        Assert.Equal(new InstallFolder(@"C:\Program Files\Suite", false), Resolve(p, hidden));
    }

    [Fact]
    public void Folder_equal_to_other_entry_InstallLocation_is_not_reliable()
    {
        _fs.AddDirectory(@"C:\Program Files\Suite");
        var p = Entry("Suite", displayIcon: @"C:\Program Files\Suite\suite.exe");
        var other = Entry("Suite x86", installLocation: @"c:\PROGRAM FILES\suite\");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Suite", false), Resolve(p, other));
    }

    [Fact]
    public void Other_entries_outside_the_folder_or_above_it_do_not_matter()
    {
        _fs.AddDirectory(@"C:\Program Files\Suite\Tool");
        var p = Entry("Tool", installLocation: @"C:\Program Files\Suite\Tool");
        InstalledProgram[] others =
        [
            Entry("Parent", installLocation: @"C:\Program Files\Suite"),
            Entry("Sibling", displayIcon: @"C:\Program Files\Suite\Tool2\t.exe"),
            Entry("Prefix", installLocation: @"C:\Program Files\Suite\Toolbox"),
            Entry("Msi", displayIcon: @"C:\Windows\Installer\{1}\icon.ico", uninstallString: "MsiExec.exe /X{1}"),
            Entry("Broken", installLocation: "relative", displayIcon: "::<>|", uninstallString: "C:foo.exe"),
        ];

        Assert.Equal(new InstallFolder(@"C:\Program Files\Suite\Tool", true), Resolve(p, others));
    }

    [Fact]
    public void Entry_itself_in_allEntries_does_not_make_folder_unreliable()
    {
        _fs.AddDirectory(@"C:\Program Files\Foo");
        var p = Entry("Foo", installLocation: @"C:\Program Files\Foo", displayIcon: @"C:\Program Files\Foo\foo.exe");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", true), Resolver().Resolve(p, [p, p]));
    }

    [Fact]
    public void Other_entry_with_session_variable_path_is_matched_against_session_user()
    {
        _fs.AddDirectory(@"C:\Users\TestUser\AppData\Local\Programs\Foo");
        var p = Entry("Foo", installLocation: @"C:\Users\TestUser\AppData\Local\Programs\Foo");
        var other = Entry("Foo Helper", displayIcon: @"%LOCALAPPDATA%\Programs\Foo\helper.exe");

        Assert.Equal(new InstallFolder(@"C:\Users\TestUser\AppData\Local\Programs\Foo", false), Resolve(p, other));
    }

    // ---- Review fix 1: link aliases ----

    [Fact]
    public void Other_entry_under_the_link_target_makes_folder_unreliable()
    {
        // C:\Program Files (x86)\Steam is a junction to D:\Steam; games register their D:\ path.
        _fs.AddDirectory(@"C:\Program Files (x86)\Steam");
        _links.AddLink(@"C:\Program Files (x86)\Steam", @"D:\Steam");
        var steam = Entry("Steam", installLocation: @"C:\Program Files (x86)\Steam", publisher: "Valve Corporation");
        var game = Entry("Steam App 1", installLocation: @"D:\Steam\steamapps\common\Game");

        Assert.Equal(new InstallFolder(@"C:\Program Files (x86)\Steam", false), Resolve(steam, game));
    }

    [Fact]
    public void Other_entry_whose_link_points_into_the_folder_makes_it_unreliable()
    {
        _fs.AddDirectory(@"C:\Program Files\Suite");
        _links.AddLink(@"C:\Games", @"C:\Program Files\Suite\Games");
        var p = Entry("Suite", installLocation: @"C:\Program Files\Suite");
        var other = Entry("Game", installLocation: @"C:\Games\X");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Suite", false), Resolve(p, other));
    }

    [Fact]
    public void Folder_that_is_a_link_to_a_vendor_folder_is_unreliable()
    {
        _fs.AddDirectory(@"C:\Program Files\MyApp");
        _links.AddLink(@"C:\Program Files\MyApp", @"C:\Program Files\Dell");
        var p = Entry("MyApp", installLocation: @"C:\Program Files\MyApp", publisher: "Dell Inc.");

        Assert.Equal(new InstallFolder(@"C:\Program Files\MyApp", false), Resolve(p));
    }

    [Fact]
    public void Unresolvable_entry_elsewhere_does_not_affect_unrelated_folder()
    {
        _fs.AddDirectory(@"C:\Program Files\Foo");
        _links.AddUnresolvable(@"C:\Locked");
        var p = Entry("Foo", installLocation: @"C:\Program Files\Foo");
        var other = Entry("Locked", installLocation: @"C:\Locked\App", displayIcon: @"C:\Locked\App\a.exe");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", true), Resolve(p, other));
    }

    [Fact]
    public void Unresolvable_entry_below_the_folder_counts_as_hit()
    {
        _fs.AddDirectory(@"C:\Program Files\Foo");
        _links.AddUnresolvable(@"C:\Program Files\Foo\Locked");
        var p = Entry("Foo", installLocation: @"C:\Program Files\Foo");
        var other = Entry("Locked", installLocation: @"C:\Program Files\Foo\Locked\App");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", false), Resolve(p, other));
    }

    [Fact]
    public void Unresolvable_entry_above_the_folder_counts_as_hit()
    {
        // The folder's own resolution goes through a link; the other entry's path above it cannot be resolved.
        _fs.AddDirectory(@"C:\Program Files\Vendor\App");
        var resolver = new InstallFolderResolver(_fs, _folders, new UnresolvableExactly(@"C:\Program Files\Vendor"),
            SessionSid);
        var p = Entry("App", installLocation: @"C:\Program Files\Vendor\App");
        var vendor = Entry("Vendor", installLocation: @"C:\Program Files\Vendor");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Vendor\App", false), resolver.Resolve(p, [p, vendor]));
    }

    /// <summary>Identity resolver that fails for exactly one path (not for paths below it).</summary>
    private sealed class UnresolvableExactly(string path) : BinBack.Core.Safety.IPathResolver
    {
        public string? Resolve(string normalizedPath) =>
            string.Equals(normalizedPath, path, StringComparison.OrdinalIgnoreCase) ? null : normalizedPath;
    }

    [Fact]
    public void Unrelated_links_of_other_entries_do_not_matter()
    {
        _fs.AddDirectory(@"C:\Program Files\Foo");
        _links.AddLink(@"C:\Games", @"D:\Games");
        var p = Entry("Foo", installLocation: @"C:\Program Files\Foo");
        var other = Entry("Game", installLocation: @"C:\Games\X");

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", true), Resolve(p, other));
    }

    // ---- R22: session-user variables only for HKLM and session-user entries ----

    [Fact]
    public void Variable_InstallLocation_of_session_user_entry_is_expanded()
    {
        _fs.AddDirectory(@"C:\Users\TestUser\AppData\Local\Programs\Foo");
        var p = Entry("Foo", installLocation: @"%LOCALAPPDATA%\Programs\Foo", userSid: SessionSid);

        Assert.Equal(new InstallFolder(@"C:\Users\TestUser\AppData\Local\Programs\Foo", true), Resolve(p));
    }

    // ---- I1: a per-user entry (user-controlled) is reliable only inside the session user's profile ----

    [Theory]
    [InlineData(@"C:\Program Files\Spotify")]
    [InlineData(@"C:\ProgramData\Vendor\Spotify")]
    [InlineData(@"D:\Tools\Spotify")]
    [InlineData(@"C:\Users\Other\AppData\Local\Spotify")]
    public void Per_user_entry_pointing_outside_the_session_profile_is_unreliable(string machineFolder)
    {
        _fs.AddDirectory(machineFolder);
        var p = Entry("Spotify", installLocation: machineFolder, userSid: SessionSid);

        Assert.Equal(new InstallFolder(machineFolder, false), Resolve(p));
    }

    [Fact]
    public void Per_user_entry_derived_from_DisplayIcon_outside_the_profile_is_unreliable()
    {
        var p = Entry("Spotify", displayIcon: @"C:\Program Files\Spotify\spotify.exe,0", userSid: SessionSid);

        Assert.Equal(new InstallFolder(@"C:\Program Files\Spotify", false), Resolve(p));
    }

    [Fact]
    public void Per_user_entry_inside_the_profile_but_linked_outside_is_unreliable()
    {
        _fs.AddDirectory(@"C:\Users\TestUser\AppData\Local\Spotify");
        _links.AddLink(@"C:\Users\TestUser\AppData\Local\Spotify", @"C:\Program Files\Spotify");
        var p = Entry("Spotify", installLocation: @"C:\Users\TestUser\AppData\Local\Spotify", userSid: SessionSid);

        Assert.Equal(new InstallFolder(@"C:\Users\TestUser\AppData\Local\Spotify", false), Resolve(p));
    }

    [Fact]
    public void Per_user_entry_inside_the_session_profile_stays_reliable()
    {
        _fs.AddDirectory(@"C:\Users\TestUser\AppData\Local\Spotify");
        var p = Entry("Spotify", installLocation: @"C:\Users\TestUser\AppData\Local\Spotify", userSid: SessionSid);

        Assert.Equal(new InstallFolder(@"C:\Users\TestUser\AppData\Local\Spotify", true), Resolve(p));
    }

    [Fact]
    public void Variable_paths_of_other_user_entry_are_absent()
    {
        _fs.AddDirectory(@"C:\Users\TestUser\AppData\Local\Programs\Foo");
        var p = Entry("Foo", installLocation: @"%LOCALAPPDATA%\Programs\Foo",
            displayIcon: @"%LOCALAPPDATA%\Programs\Foo\foo.exe", userSid: OtherSid);

        Assert.Null(Resolve(p));
    }

    [Fact]
    public void User_entry_without_known_session_sid_gets_no_variable_expansion()
    {
        _fs.AddDirectory(@"C:\Users\TestUser\AppData\Local\Programs\Foo");
        var p = Entry("Foo", installLocation: @"%LOCALAPPDATA%\Programs\Foo", userSid: SessionSid);

        Assert.Null(new InstallFolderResolver(_fs, _folders, _links).Resolve(p, [p]));
    }

    [Fact]
    public void Other_user_profile_variable_does_not_affect_program_files_folder()
    {
        _fs.AddDirectory(@"C:\Program Files\X");
        var p = Entry("X", installLocation: @"C:\Program Files\X");
        var foreign = Entry("Bar", displayIcon: @"%LOCALAPPDATA%\Programs\Bar\bar.exe", userSid: OtherSid);

        Assert.Equal(new InstallFolder(@"C:\Program Files\X", true), Resolve(p, foreign));
    }

    [Fact]
    public void Other_user_profile_variable_without_profile_is_hit_for_folders_below_UsersRoot()
    {
        _fs.AddDirectory(@"C:\Users\TestUser\AppData\Local\Programs\Foo");
        var p = Entry("Foo", installLocation: @"C:\Users\TestUser\AppData\Local\Programs\Foo");
        var foreign = Entry("Bar", displayIcon: @"%LOCALAPPDATA%\Programs\Bar\bar.exe", userSid: OtherSid);

        Assert.Equal(new InstallFolder(@"C:\Users\TestUser\AppData\Local\Programs\Foo", false), Resolve(p, foreign));
    }

    [Theory]
    [InlineData(@"C:\Users\Other\AppData\Local\Programs\Foo", false)] // substituted path lies in the folder
    [InlineData(@"C:\Users\TestUser\AppData\Local\Programs\Foo", true)] // other user's profile, not this one
    public void Other_user_profile_variable_is_substituted_from_ProfileList(string folder, bool reliable)
    {
        var registry = new FakeRegistryView().SetValue(
            $@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{OtherSid}", "ProfileImagePath",
            @"%SystemDrive%\Users\Other");
        _fs.AddDirectory(folder);
        var resolver = new InstallFolderResolver(_fs, _folders, _links, SessionSid, registry);
        var p = Entry("Foo", installLocation: folder);
        var foreign = Entry("Foo Helper", displayIcon: @"%LOCALAPPDATA%\Programs\Foo\helper.exe", userSid: OtherSid);

        Assert.Equal(new InstallFolder(folder, reliable), resolver.Resolve(p, [p, foreign]));
    }

    [Fact]
    public void Other_user_temp_variable_is_unknown_even_with_profile()
    {
        var registry = new FakeRegistryView().SetValue(
            $@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{OtherSid}", "ProfileImagePath",
            @"C:\Users\Other");
        _fs.AddDirectory(@"C:\Users\TestUser\AppData\Local\Programs\Foo");
        var resolver = new InstallFolderResolver(_fs, _folders, _links, SessionSid, registry);
        var p = Entry("Foo", installLocation: @"C:\Users\TestUser\AppData\Local\Programs\Foo");
        var foreign = Entry("Bar", displayIcon: @"%TEMP%\bar\bar.exe", userSid: OtherSid);

        Assert.Equal(new InstallFolder(@"C:\Users\TestUser\AppData\Local\Programs\Foo", false),
            resolver.Resolve(p, [p, foreign]));
    }

    [Fact]
    public void Other_user_machine_variable_is_expanded_normally()
    {
        _fs.AddDirectory(@"C:\Program Files\Foo");
        var p = Entry("Foo", installLocation: @"C:\Program Files\Foo");
        var foreign = Entry("Bar", displayIcon: @"%SystemDrive%\Program Files\Foo\bar.exe", userSid: OtherSid);

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", false), Resolve(p, foreign));
    }

    [Fact]
    public void Variable_path_of_session_user_entry_elsewhere_is_no_hit()
    {
        _fs.AddDirectory(@"C:\Program Files\Foo");
        var p = Entry("Foo", installLocation: @"C:\Program Files\Foo");
        var own = Entry("Bar", displayIcon: @"%LOCALAPPDATA%\Programs\Bar\bar.exe", userSid: SessionSid);

        Assert.Equal(new InstallFolder(@"C:\Program Files\Foo", true), Resolve(p, own));
    }

    [Fact]
    public void Two_argument_constructor_works_with_live_link_resolution()
    {
        var name = $"BinBack.Tests.{Guid.NewGuid():N}";
        var p = Entry("Foo", displayIcon: $@"C:\Program Files\{name}\foo.exe",
            uninstallString: $@"C:\Program Files\{name}\uninst.exe");

        var folder = new InstallFolderResolver(_fs, _folders).Resolve(p, [p]);

        Assert.Equal(new InstallFolder($@"C:\Program Files\{name}", true), folder);
    }
}
