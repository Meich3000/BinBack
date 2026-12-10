using System.IO.Abstractions.TestingHelpers;
using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Platform;
using BinBack.Core.Scan;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Scan;

public class LeftoverScannerTests
{
    private const string Sid = "S-1-5-21-1000-2000-3000-1001";
    private const string Folder = @"C:\Program Files\Foo";
    private const string Roaming = @"C:\Users\TestUser\AppData\Roaming";
    private const string Local = @"C:\Users\TestUser\AppData\Local";
    private const string CurrentVersion = @"SOFTWARE\Microsoft\Windows\CurrentVersion";
    private const string Services = @"HKLM\SYSTEM\CurrentControlSet\Services";

    private readonly MockFileSystem _fs = new();
    private readonly FakeRegistryView _reg = new();
    private readonly FakeKnownFolders _folders = new();
    private readonly FakePathResolver _links = new();
    private readonly FakeServiceView _services = new();
    private readonly FakeTaskView _tasks = new();
    private readonly FakeShortcutReader _shortcuts = new();

    private static readonly SessionUser User = new(Sid, @"PC\TestUser", @"C:\Users\TestUser", false);

    private static InstalledProgram Program(
        string displayName = "Foo", string? publisher = "FooCorp", ProgramKind kind = ProgramKind.Exe,
        string? installLocation = null, string? displayIcon = null, string? uninstallString = null,
        string? productCode = null, string? packageFamilyName = null, string? id = null) =>
        new(id ?? displayName, displayName, publisher, "1.0", kind, ProgramScope.Machine, RegArch.X64,
            installLocation, uninstallString, null, displayIcon, null, null, productCode,
            $@"HKLM\{CurrentVersion}\Uninstall\{id ?? displayName}", false, false, null, null, packageFamilyName);

    private LeftoverScanner Scanner() => new(_fs, _reg, _folders, _links, _services, _tasks, _shortcuts, new FakeRestoreTarget(_fs));

    private IReadOnlyList<Leftover> Scan(
        InstalledProgram? program = null, InstallFolder? folder = null, InstalledProgram[]? others = null,
        string[]? serviceNames = null, string? cachedMsi = null, SessionUser? user = null) =>
        Scanner().Scan(new ScanContext(program ?? Program(), folder, user ?? User, others ?? [], serviceNames ?? [],
            cachedMsi));

    private static InstallFolder Reliable(string path = Folder) => new(path, true);

    private static Leftover Single(IReadOnlyList<Leftover> found, string path, string? valueName = null) =>
        Assert.Single(found, l => string.Equals(l.Path, path, StringComparison.OrdinalIgnoreCase)
                                  && string.Equals(l.ValueName, valueName, StringComparison.OrdinalIgnoreCase));

    private static void AssertAbsent(IReadOnlyList<Leftover> found, string path) =>
        Assert.DoesNotContain(found, l => string.Equals(l.Path, path, StringComparison.OrdinalIgnoreCase));

    // ---- File system ----

    [Fact]
    public void Files_inside_reliable_folder_are_safe()
    {
        _fs.AddFile($@"{Folder}\foo.exe", new MockFileData(new byte[10]));
        _fs.AddFile($@"{Folder}\data\a.dat", new MockFileData(new byte[5]));

        var found = Scan(folder: Reliable());

        var dir = Single(found, Folder);
        Assert.Equal(LeftoverKind.Directory, dir.Kind);
        Assert.Equal(Confidence.Safe, dir.Confidence);
        Assert.Equal(ScanReasonKeys.InInstallFolder, dir.ReasonKey);
        Assert.Equal(15, dir.SizeBytes);
        Assert.DoesNotContain(found, l => l.Path.StartsWith(Folder + @"\", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void File_findings_carry_their_recorded_reparse_ancestors_I2()
    {
        _fs.AddFile($@"{Folder}\foo.exe", new MockFileData(new byte[10]));
        _fs.AddDirectory($@"{Roaming}\Foo");
        _reg.AddKey(@"HKLM\SOFTWARE\FooCorp\Foo");

        var found = Scan(folder: Reliable());

        var dir = Single(found, Folder);
        Assert.NotNull(dir.ScanAncestors);
        Assert.Empty(dir.ScanAncestors);
        Assert.All(found.Where(l => l.Kind is LeftoverKind.RegistryKey or LeftoverKind.RegistryValue),
            l => Assert.Null(l.ScanAncestors));
        Assert.All(found.Where(l => l.Kind is LeftoverKind.Directory or LeftoverKind.File),
            l => Assert.NotNull(l.ScanAncestors));
    }

    [Fact]
    public void AppData_folder_with_exact_name_is_likely()
    {
        _fs.AddDirectory($@"{Roaming}\Foo");
        _fs.AddDirectory($@"{Local}\Foo");
        _fs.AddDirectory(@"C:\Users\TestUser\AppData\LocalLow\Foo");
        _fs.AddDirectory(@"C:\ProgramData\Foo");
        _fs.AddDirectory($@"{Roaming}\Foobar");

        var found = Scan();

        foreach (var path in new[] { $@"{Roaming}\Foo", $@"{Local}\Foo", @"C:\Users\TestUser\AppData\LocalLow\Foo" })
        {
            var l = Single(found, path);
            Assert.Equal(LeftoverKind.Directory, l.Kind);
            Assert.Equal(Confidence.Likely, l.Confidence);
            Assert.Equal(ScanReasonKeys.AppDataExactName, l.ReasonKey);
        }
        Assert.Equal(Confidence.Likely, Single(found, @"C:\ProgramData\Foo").Confidence);
        AssertAbsent(found, $@"{Roaming}\Foobar");
    }

    [Fact]
    public void Display_name_with_variable_reference_is_never_expanded_R51()
    {
        // The user controls HKCU\Environment (inherited by the elevated tool) and the display name of a per-user entry.
        var name = $"BINBACK_EVIL_{Guid.NewGuid():N}"; // unique: no other test sees it
        Environment.SetEnvironmentVariable(name, @"..\..\..\..\ProgramData\Victim");
        try
        {
            _fs.AddDirectory(@"C:\ProgramData\Victim");
            _fs.AddDirectory($@"{Roaming}\%{name}%");

            var found = Scan(Program(displayName: $"%{name}%", publisher: null));

            AssertAbsent(found, @"C:\ProgramData\Victim");
            Assert.Equal(Confidence.Likely, Single(found, $@"{Roaming}\%{name}%").Confidence); // literal folder only
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void Name_without_version_suffix_is_only_unsafe()
    {
        _fs.AddDirectory($@"{Roaming}\Foo");

        var found = Scan(Program(displayName: "Foo 2.1 x64"));

        var l = Single(found, $@"{Roaming}\Foo");
        Assert.Equal(Confidence.Unsafe, l.Confidence);
        Assert.Equal(ScanReasonKeys.NameSimilar, l.ReasonKey);
    }

    [Fact]
    public void Publisher_only_match_is_unsafe_and_not_selected()
    {
        _fs.AddDirectory($@"{Roaming}\FooCorp\Foo");
        _fs.AddDirectory(@"C:\ProgramData\FooCorp\Foo");
        _fs.AddDirectory(@"C:\ProgramData\FooCorp\Shared");
        _fs.AddDirectory($@"{Local}\FooCorp"); // empty publisher folder

        var found = Scan();

        Assert.Equal(Confidence.Likely, Single(found, $@"{Roaming}\FooCorp\Foo").Confidence);
        var publisher = Single(found, $@"{Roaming}\FooCorp");
        Assert.Equal(Confidence.Unsafe, publisher.Confidence);
        Assert.Equal(ScanReasonKeys.PublisherOnly, publisher.ReasonKey);
        Assert.Equal(Confidence.Unsafe, Single(found, $@"{Local}\FooCorp").Confidence);
        Assert.Equal(Confidence.Likely, Single(found, @"C:\ProgramData\FooCorp\Foo").Confidence);
        AssertAbsent(found, @"C:\ProgramData\FooCorp"); // still holds "Shared"
    }

    [Fact]
    public void Store_app_packages_folder_is_safe()
    {
        const string family = "FooCorp.Foo_8wekyb3d8bbwe";
        _fs.AddFile($@"{Local}\Packages\{family}\LocalState\settings.dat", new MockFileData(new byte[7]));
        var app = Program(kind: ProgramKind.Store, packageFamilyName: family,
            installLocation: @"C:\Program Files\WindowsApps\FooCorp.Foo_1.0.0.0_x64__8wekyb3d8bbwe");

        var found = Scan(app);

        var l = Single(found, $@"{Local}\Packages\{family}");
        Assert.Equal(LeftoverKind.Directory, l.Kind);
        Assert.Equal(Confidence.Safe, l.Confidence);
        Assert.Equal(ScanReasonKeys.StorePackageFolder, l.ReasonKey);
        Assert.Equal(7, l.SizeBytes);
    }

    [Fact]
    public void Unknown_session_profile_skips_profile_locations()
    {
        _fs.AddDirectory($@"{Roaming}\Foo");
        _fs.AddFile(@"C:\Users\TestUser\Desktop\Foo.lnk", new MockFileData(""));
        _shortcuts.Set(@"C:\Users\TestUser\Desktop\Foo.lnk", $@"{Folder}\foo.exe");
        _reg.SetValue($@"HKU\{Sid}\Software\FooCorp\Foo", "x", 1);

        var found = Scan(folder: Reliable(), user: User with { ProfilePath = "" });

        AssertAbsent(found, $@"{Roaming}\Foo");
        AssertAbsent(found, @"C:\Users\TestUser\Desktop\Foo.lnk");
        Assert.Equal(Confidence.Safe, Single(found, $@"HKU\{Sid}\Software\FooCorp\Foo").Confidence);
    }

    [Fact]
    public void Junction_is_reported_without_descending()
    {
        _fs.AddFile($@"{Roaming}\Foo\big.bin", new MockFileData(new byte[100]));
        _fs.File.SetAttributes($@"{Roaming}\Foo", FileAttributes.Directory | FileAttributes.ReparsePoint);
        _fs.AddFile($@"{Folder}\foo.exe", new MockFileData(new byte[3]));
        _fs.AddFile($@"{Folder}\linked\data.bin", new MockFileData(new byte[50]));
        _fs.File.SetAttributes($@"{Folder}\linked", FileAttributes.Directory | FileAttributes.ReparsePoint);

        var found = Scan(folder: Reliable());

        Assert.Equal(0, Single(found, $@"{Roaming}\Foo").SizeBytes);
        Assert.Equal(3, Single(found, Folder).SizeBytes);
    }

    // ---- Registry ----

    [Fact]
    public void Registry_publisher_product_key_is_safe()
    {
        _reg.SetValue(@"HKLM\SOFTWARE\FooCorp\Foo", "Version", "1.0");
        _reg.SetValue(@"HKLM\SOFTWARE\WOW6432Node\FooCorp\Foo\Settings", "x", 1);
        _reg.AddKey(@"HKLM\SOFTWARE\WOW6432Node\FooCorp\Other");
        _reg.SetValue($@"HKU\{Sid}\Software\FooCorp\Foo", "x", 1);
        _reg.AddUnreadableKey($@"HKU\{Sid}\Software\FooCorp");

        var found = Scan();

        foreach (var key in new[]
                 {
                     @"HKLM\SOFTWARE\FooCorp\Foo", @"HKLM\SOFTWARE\WOW6432Node\FooCorp\Foo", $@"HKU\{Sid}\Software\FooCorp\Foo",
                 })
        {
            var l = Single(found, key);
            Assert.Equal(LeftoverKind.RegistryKey, l.Kind);
            Assert.Equal(Confidence.Safe, l.Confidence);
            Assert.Equal(ScanReasonKeys.PublisherProductKey, l.ReasonKey);
        }

        var publisher = Single(found, @"HKLM\SOFTWARE\FooCorp"); // empty after deleting Foo
        Assert.Equal(Confidence.Unsafe, publisher.Confidence);
        Assert.Equal(ScanReasonKeys.PublisherOnly, publisher.ReasonKey);
        AssertAbsent(found, @"HKLM\SOFTWARE\WOW6432Node\FooCorp"); // still holds "Other"
        AssertAbsent(found, $@"HKU\{Sid}\Software\FooCorp"); // unreadable: never treated as empty
        Assert.DoesNotContain(found, l => l.Path.StartsWith(@"HKLM\SOFTWARE\FooCorp\Foo\", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Publisher_key_with_values_is_not_reported()
    {
        _reg.SetValue(@"HKLM\SOFTWARE\FooCorp\Foo", "x", 1);
        _reg.SetValue(@"HKLM\SOFTWARE\FooCorp", "LicenseServer", "srv01");

        var found = Scan();

        Assert.Equal(Confidence.Safe, Single(found, @"HKLM\SOFTWARE\FooCorp\Foo").Confidence);
        AssertAbsent(found, @"HKLM\SOFTWARE\FooCorp");
    }

    [Fact]
    public void Run_value_and_AppPaths_pointing_into_folder_are_safe()
    {
        _reg.SetValue($@"HKLM\{CurrentVersion}\Run", "FooTray", $"\"{Folder}\\tray.exe\" /min")
            .SetValue($@"HKLM\{CurrentVersion}\Run", "Bar", @"C:\Program Files\Bar\bar.exe")
            .SetValue($@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce", "FooOnce",
                $@"{Folder}\setup.exe -finish")
            .SetValue($@"HKU\{Sid}\Software\Microsoft\Windows\CurrentVersion\Run", "FooUser", $@"{Folder}\user.exe")
            .SetValue($@"HKLM\{CurrentVersion}\App Paths\foo.exe", "", $@"{Folder}\foo.exe")
            .SetValue($@"HKLM\{CurrentVersion}\App Paths\bar.exe", "", @"C:\Program Files\Bar\bar.exe");

        var found = Scan(folder: Reliable());

        foreach (var (key, name) in new[]
                 {
                     ($@"HKLM\{CurrentVersion}\Run", "FooTray"),
                     (@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce", "FooOnce"),
                     ($@"HKU\{Sid}\Software\Microsoft\Windows\CurrentVersion\Run", "FooUser"),
                 })
        {
            var l = Single(found, key, name);
            Assert.Equal(LeftoverKind.RegistryValue, l.Kind);
            Assert.Equal(Confidence.Safe, l.Confidence);
            Assert.Equal(ScanReasonKeys.RunValue, l.ReasonKey);
        }
        Assert.DoesNotContain(found, l => l.ValueName == "Bar");

        var appPath = Single(found, $@"HKLM\{CurrentVersion}\App Paths\foo.exe");
        Assert.Equal(LeftoverKind.RegistryKey, appPath.Kind);
        Assert.Equal(Confidence.Safe, appPath.Confidence);
        Assert.Equal(ScanReasonKeys.AppPath, appPath.ReasonKey);
        AssertAbsent(found, $@"HKLM\{CurrentVersion}\App Paths\bar.exe");
    }

    [Fact]
    public void Com_server_under_HKU_Classes_found()
    {
        _reg.SetValue($@"HKU\{Sid}_Classes\CLSID\{{11111111-0000-0000-0000-000000000001}}\InprocServer32", "",
                $@"{Folder}\foo.dll")
            .SetValue(@"HKLM\SOFTWARE\Classes\CLSID\{11111111-0000-0000-0000-000000000002}\LocalServer32", "",
                $"\"{Folder}\\server.exe\" -Embedding")
            .SetValue(@"HKLM\SOFTWARE\Classes\WOW6432Node\CLSID\{11111111-0000-0000-0000-000000000003}\InprocServer32",
                "", $@"{Folder}\foo32.dll")
            .SetValue(@"HKLM\SOFTWARE\Classes\CLSID\{11111111-0000-0000-0000-000000000004}\InprocServer32", "",
                @"C:\Windows\System32\shell32.dll");

        var found = Scan(folder: Reliable());

        foreach (var key in new[]
                 {
                     $@"HKU\{Sid}_Classes\CLSID\{{11111111-0000-0000-0000-000000000001}}",
                     @"HKLM\SOFTWARE\Classes\CLSID\{11111111-0000-0000-0000-000000000002}",
                     @"HKLM\SOFTWARE\Classes\WOW6432Node\CLSID\{11111111-0000-0000-0000-000000000003}",
                 })
        {
            var l = Single(found, key);
            Assert.Equal(LeftoverKind.RegistryKey, l.Kind);
            Assert.Equal(Confidence.Safe, l.Confidence);
            Assert.Equal(ScanReasonKeys.ComServer, l.ReasonKey);
        }
        AssertAbsent(found, @"HKLM\SOFTWARE\Classes\CLSID\{11111111-0000-0000-0000-000000000004}");
    }

    [Fact]
    public void Msi_registration_is_included_for_msi_programs()
    {
        const string code = "{91E79414-DB41-4030-9A13-E133EE30F1D5}";
        const string packed = "41497E1914BD0304A9311E33EE031F5D";
        _reg.AddKey($@"HKLM\SOFTWARE\Classes\Installer\Products\{packed}");

        var found = Scan(Program(kind: ProgramKind.Msi, productCode: code));

        var l = Single(found, $@"HKLM\SOFTWARE\Classes\Installer\Products\{packed}");
        Assert.Equal(LeftoverKind.MsiRegistration, l.Kind);
        Assert.Equal(Confidence.Safe, l.Confidence);
        Assert.Equal(MsiReasonKeys.Product, l.ReasonKey);
    }

    [Fact]
    public void Path_Shareddlls_fileassoc_reported_as_info_only()
    {
        const string machineEnv = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment";
        var userEnv = $@"HKU\{Sid}\Environment";
        _reg.SetValue(machineEnv, "Path", $@"%SystemRoot%\system32;{Folder}\bin")
            .SetValue(userEnv, "Path", $@"%USERPROFILE%\bin;{Folder}")
            .SetValue($@"HKLM\{CurrentVersion}\SharedDLLs", $@"{Folder}\shared.dll", 1)
            .SetValue($@"HKLM\{CurrentVersion}\SharedDLLs", @"C:\Program Files\Bar\bar.dll", 1)
            .SetValue(@"HKLM\SOFTWARE\Classes\FooFile\shell\open\command", "", $"\"{Folder}\\foo.exe\" \"%1\"")
            .SetValue(@"HKLM\SOFTWARE\Classes\.foo", "", "FooFile")
            .SetValue(@"HKLM\SOFTWARE\Classes\BarFile\shell\open\command", "", @"C:\Program Files\Bar\bar.exe ""%1""");

        var found = Scan(folder: Reliable());

        var machinePath = Single(found, machineEnv, "Path");
        Assert.Equal(LeftoverKind.InfoOnly, machinePath.Kind);
        Assert.Equal(ScanReasonKeys.InfoPath, machinePath.ReasonKey);
        var userPath = Single(found, userEnv, "Path");
        Assert.Equal(LeftoverKind.InfoOnly, userPath.Kind);
        Assert.True(userPath.Protected); // HKU\<sid>\Environment is a protected key: shown, never deletable

        var shared = Single(found, $@"HKLM\{CurrentVersion}\SharedDLLs", $@"{Folder}\shared.dll");
        Assert.Equal(LeftoverKind.InfoOnly, shared.Kind);
        Assert.Equal(ScanReasonKeys.InfoSharedDlls, shared.ReasonKey);
        Assert.DoesNotContain(found, l => l.ValueName == @"C:\Program Files\Bar\bar.dll");

        var assoc = Single(found, @"HKLM\SOFTWARE\Classes\FooFile");
        Assert.Equal(LeftoverKind.InfoOnly, assoc.Kind);
        Assert.Equal(ScanReasonKeys.InfoFileAssoc, assoc.ReasonKey);
        AssertAbsent(found, @"HKLM\SOFTWARE\Classes\BarFile");

        Assert.All(found.Where(l => l.Path.Contains("Environment") || l.Path.Contains("SharedDLLs")
                                    || l.Path.Contains(@"Classes\FooFile")),
            l => Assert.Equal(LeftoverKind.InfoOnly, l.Kind));
    }

    // ---- System objects ----

    [Fact]
    public void Service_with_image_in_folder_is_safe_driver_is_info_only()
    {
        _services.Add("FooSvc", $"\"{Folder}\\svc.exe\" -service")
            .Add("FooDrv", $@"{Folder}\drivers\foo.sys", isDriver: true)
            .Add("Bar", @"%SystemRoot%\System32\svchost.exe -k netsvcs");

        var found = Scan(folder: Reliable());

        var service = Single(found, $@"{Services}\FooSvc");
        Assert.Equal(LeftoverKind.Service, service.Kind);
        Assert.Equal(Confidence.Safe, service.Confidence);
        Assert.Equal(ScanReasonKeys.Service, service.ReasonKey);

        var driver = Single(found, $@"{Services}\FooDrv");
        Assert.Equal(LeftoverKind.InfoOnly, driver.Kind);
        Assert.Equal(ScanReasonKeys.ServiceDriverInfo, driver.ReasonKey);
        AssertAbsent(found, $@"{Services}\Bar");
    }

    [Fact]
    public void Service_from_service_names_is_found_even_if_image_moved()
    {
        _services.Add("FooSvc", @"C:\Program Files\Elsewhere\svc.exe");

        var found = Scan(folder: Reliable(), serviceNames: ["foosvc"]);

        var service = Single(found, $@"{Services}\FooSvc");
        Assert.Equal(LeftoverKind.Service, service.Kind);
        Assert.Equal(Confidence.Unsafe, service.Confidence);
    }

    [Fact]
    public void Task_and_shortcut_pointing_into_folder_are_safe()
    {
        _fs.AddFile($@"{Folder}\foo.exe", new MockFileData(""));
        _tasks.Add(@"\FooUpdate", $"\"{Folder}\\update.exe\"")
            .Add(@"\Microsoft\Windows\FooLike", $@"{Folder}\update.exe")
            .Add(@"\Bar", @"C:\Program Files\Bar\bar.exe");

        const string startMenuLink = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Foo\Foo.lnk";
        const string desktopLink = @"C:\Users\TestUser\Desktop\Foo Help.lnk";
        const string otherLink = @"C:\Users\Public\Desktop\Bar.lnk";
        foreach (var link in new[] { startMenuLink, desktopLink, otherLink })
            _fs.AddFile(link, new MockFileData(""));
        _shortcuts.Set(startMenuLink, $@"{Folder}\foo.exe")
            .Set(desktopLink, $@"{Folder}\help.chm")
            .Set(otherLink, @"C:\Program Files\Bar\bar.exe");

        var found = Scan(folder: Reliable());

        var task = Single(found, @"\FooUpdate");
        Assert.Equal(LeftoverKind.ScheduledTask, task.Kind);
        Assert.Equal(Confidence.Safe, task.Confidence);
        Assert.Equal(ScanReasonKeys.Task, task.ReasonKey);
        AssertAbsent(found, @"\Microsoft\Windows\FooLike");
        AssertAbsent(found, @"\Bar");

        var shortcut = Single(found, startMenuLink);
        Assert.Equal(LeftoverKind.Shortcut, shortcut.Kind);
        Assert.Equal(Confidence.Safe, shortcut.Confidence);
        Assert.Equal(ScanReasonKeys.Shortcut, shortcut.ReasonKey);

        var missing = Single(found, desktopLink);
        Assert.Equal(Confidence.Safe, missing.Confidence);
        Assert.Equal(ScanReasonKeys.ShortcutMissingTarget, missing.ReasonKey);
        AssertAbsent(found, otherLink);
    }

    // ---- Exclusions and protection ----

    [Fact]
    public void Nothing_from_other_installed_program_is_returned()
    {
        _fs.AddDirectory($@"{Folder}\Plugins\Bar");
        _fs.AddDirectory($@"{Roaming}\Foo");
        _fs.AddDirectory(@"C:\ProgramData\Foo");
        _fs.AddDirectory(@"C:\Program Files\Baz\data");
        _links.AddLink(@"C:\ProgramData\Foo", @"C:\Program Files\Baz\data");
        _reg.SetValue($@"HKLM\{CurrentVersion}\Run", "BarTray", $@"{Folder}\Plugins\Bar\tray.exe")
            .SetValue($@"HKLM\{CurrentVersion}\Run", "FooTray", $@"{Folder}\tray.exe");
        var others = new[]
        {
            Program("Bar", "BarCorp", installLocation: $@"{Folder}\Plugins\Bar"),
            Program("Qux", "QuxCorp", displayIcon: $"\"{Roaming}\\Foo\\qux.exe\",0"),
            Program("Baz", "BazCorp", uninstallString: "\"C:\\Program Files\\Baz\\uninstall.exe\" /S"),
        };

        var found = Scan(folder: Reliable(), others: others);

        AssertAbsent(found, Folder); // ancestor of Bar's InstallLocation
        AssertAbsent(found, $@"{Folder}\Plugins\Bar");
        Assert.DoesNotContain(found, l => l.ValueName == "BarTray"); // points into Bar's folder
        Assert.Equal(Confidence.Safe, Single(found, $@"HKLM\{CurrentVersion}\Run", "FooTray").Confidence);
        AssertAbsent(found, $@"{Roaming}\Foo"); // Qux's icon folder
        AssertAbsent(found, @"C:\ProgramData\Foo"); // junction into Baz's folder
    }

    [Fact]
    public void Name_based_findings_dropped_when_other_program_has_same_name()
    {
        _fs.AddDirectory($@"{Roaming}\Foo");
        _reg.AddKey(@"HKLM\SOFTWARE\Foo");

        var found = Scan(others: [Program("Foo", "FooCorp", id: "{other-foo-x86}")]);

        AssertAbsent(found, $@"{Roaming}\Foo");
        AssertAbsent(found, @"HKLM\SOFTWARE\Foo");
    }

    [Fact]
    public void Name_based_findings_dropped_when_name_is_another_programs_publisher()
    {
        _fs.AddDirectory(@"C:\ProgramData\Foo");
        _reg.AddKey(@"HKLM\SOFTWARE\Foo\Bar");

        var found = Scan(others: [Program("Bar", "Foo, Inc.")]);

        AssertAbsent(found, @"C:\ProgramData\Foo");
        AssertAbsent(found, @"HKLM\SOFTWARE\Foo");
    }

    [Fact]
    public void Unresolvable_finding_is_dropped()
    {
        _fs.AddDirectory($@"{Roaming}\Foo");
        _links.AddUnresolvable($@"{Roaming}\Foo");

        var found = Scan();

        AssertAbsent(found, $@"{Roaming}\Foo");
    }

    [Fact]
    public void Protected_paths_never_returned_except_cached_msi()
    {
        _fs.AddDirectory($@"{Local}\Temp"); // exact-name match, but a protected container
        _fs.AddDirectory(@"C:\ProgramData\Package Cache"); // exact-name match, but a protected container
        _fs.AddFile(@"C:\Windows\Installer\1a2b3c.msi", new MockFileData(new byte[9]));

        var tempFound = Scan(Program(displayName: "Temp", publisher: "Contoso"));
        var found = Scan(Program(displayName: "Package Cache", publisher: "Contoso", kind: ProgramKind.Msi),
            cachedMsi: @"C:\Windows\Installer\1a2b3c.msi");

        AssertAbsent(tempFound, $@"{Local}\Temp");
        AssertAbsent(found, @"C:\ProgramData\Package Cache");
        var msi = Single(found, @"C:\Windows\Installer\1a2b3c.msi");
        Assert.Equal(LeftoverKind.CachedMsi, msi.Kind);
        Assert.Equal(Confidence.Safe, msi.Confidence);
        Assert.Equal(ScanReasonKeys.CachedMsi, msi.ReasonKey);
        Assert.Equal(9, msi.SizeBytes);
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\foo.msi")]
    [InlineData(@"C:\Windows\Installer\sub\foo.msi")]
    [InlineData(@"C:\Windows\Installer\foo.dll")]
    public void Cached_msi_outside_the_allowed_location_is_not_returned(string cachedMsi)
    {
        _fs.AddFile(cachedMsi, new MockFileData(""));

        var found = Scan(Program(kind: ProgramKind.Msi), cachedMsi: cachedMsi);

        AssertAbsent(found, cachedMsi);
    }

    [Fact]
    public void Missing_cached_msi_is_not_returned()
    {
        var found = Scan(Program(kind: ProgramKind.Msi), cachedMsi: @"C:\Windows\Installer\gone.msi");

        AssertAbsent(found, @"C:\Windows\Installer\gone.msi");
    }

    [Fact]
    public void Protected_install_folder_yields_no_folder_based_findings()
    {
        _fs.AddFile(@"C:\Windows\System32\foo.exe", new MockFileData(""));
        _services.Add("Bar", @"C:\Windows\System32\svchost.exe -k netsvcs");
        _reg.SetValue($@"HKLM\{CurrentVersion}\Run", "SecurityHealth", @"C:\Windows\System32\SecurityHealthSystray.exe");

        var found = Scan(folder: Reliable(@"C:\Windows\System32"));

        Assert.Empty(found);
    }

    [Fact]
    public void No_reliable_folder_no_safe_file_findings()
    {
        const string vendor = @"C:\Program Files\FooCorp";
        _fs.AddFile($@"{vendor}\foo.exe", new MockFileData(""));
        _fs.AddDirectory($@"{Roaming}\Foo");
        const string link = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Foo.lnk";
        _fs.AddFile(link, new MockFileData(""));
        _shortcuts.Set(link, $@"{vendor}\foo.exe");
        _tasks.Add(@"\FooUpdate", $@"{vendor}\update.exe");

        var found = Scan(folder: new InstallFolder(vendor, false));

        Assert.DoesNotContain(found, l => l.Confidence == Confidence.Safe
                                          && l.Kind is LeftoverKind.Directory or LeftoverKind.File or LeftoverKind.Shortcut);
        AssertAbsent(found, vendor); // not empty
        Assert.Equal(Confidence.Unsafe, Single(found, link).Confidence);
        Assert.Equal(Confidence.Unsafe, Single(found, @"\FooUpdate").Confidence);
        Assert.Equal(Confidence.Likely, Single(found, $@"{Roaming}\Foo").Confidence);
    }

    [Fact]
    public void Empty_unreliable_folder_is_unsafe()
    {
        const string vendor = @"C:\Program Files\FooCorp";
        _fs.AddDirectory($@"{vendor}\Foo");

        var found = Scan(folder: new InstallFolder(vendor, false));

        Assert.Equal(Confidence.Unsafe, Single(found, $@"{vendor}\Foo").Confidence); // R34
        var l = Single(found, vendor); // container does not swallow its child (M3)
        Assert.Equal(Confidence.Unsafe, l.Confidence);
        Assert.Equal(ScanReasonKeys.InstallFolderUnreliable, l.ReasonKey);
    }

    // ---- Fix round 1 (R34–R37, M2, M3) ----

    [Fact]
    public void Program_Files_name_match_is_unsafe()
    {
        _fs.AddDirectory(@"C:\Program Files\Foo\SDK");
        _fs.AddDirectory(@"C:\Program Files (x86)\FooCorp\Foo");
        _fs.AddDirectory(@"C:\ProgramData\Foo");

        var found = Scan(Program(kind: ProgramKind.Msi));

        foreach (var path in new[] { @"C:\Program Files\Foo", @"C:\Program Files (x86)\FooCorp\Foo" })
        {
            var l = Single(found, path);
            Assert.Equal(Confidence.Unsafe, l.Confidence);
            Assert.Equal(ScanReasonKeys.ProgramFilesName, l.ReasonKey);
        }
        Assert.Equal(Confidence.Likely, Single(found, @"C:\ProgramData\Foo").Confidence);
    }

    [Fact]
    public void Store_app_with_reliable_folder_yields_no_WindowsApps_findings()
    {
        const string family = "FooCorp.Foo_8wekyb3d8bbwe";
        const string package = @"C:\Program Files\WindowsApps\FooCorp.Foo_1.0.0.0_x64__8wekyb3d8bbwe";
        _fs.AddFile($@"{package}\Foo.exe", new MockFileData(""));
        _fs.AddDirectory($@"{Local}\Packages\{family}");
        _reg.SetValue($@"HKU\{Sid}\Software\Microsoft\Windows\CurrentVersion\Run", "Foo", $@"{package}\Foo.exe");
        _tasks.Add(@"\FooStore", $@"{package}\Foo.exe");

        var found = Scan(Program(kind: ProgramKind.Store, packageFamilyName: family, installLocation: package),
            folder: Reliable(package));

        var l = Assert.Single(found);
        Assert.Equal($@"{Local}\Packages\{family}", l.Path, ignoreCase: true);
    }

    [Fact]
    public void Com_class_with_server_in_another_program_is_dropped()
    {
        const string clsid = @"HKLM\SOFTWARE\Classes\CLSID\{11111111-0000-0000-0000-000000000005}";
        _reg.SetValue($@"{clsid}\InprocServer32", "", $@"{Folder}\foo.dll")
            .SetValue($@"{clsid}\LocalServer32", "", @"C:\Program Files\Bar\bar.exe");

        var found = Scan(folder: Reliable(), others: [Program("Bar", "BarCorp", installLocation: @"C:\Program Files\Bar")]);

        AssertAbsent(found, clsid);
    }

    [Fact]
    public void Task_with_action_in_another_program_or_protected_is_dropped()
    {
        _tasks.Add(@"\FooBar", $@"{Folder}\update.exe", @"C:\Program Files\Bar\bar.exe")
            .Add(@"\FooCmd", $@"{Folder}\update.exe", @"C:\Windows\System32\cmd.exe")
            .Add(@"\FooTool", $@"{Folder}\update.exe", @"C:\Tools\unregistered.exe");

        var found = Scan(folder: Reliable(), others: [Program("Bar", "BarCorp", installLocation: @"C:\Program Files\Bar")]);

        AssertAbsent(found, @"\FooBar");
        AssertAbsent(found, @"\FooCmd");
        Assert.Equal(Confidence.Unsafe, Single(found, @"\FooTool").Confidence); // only partly ours, nothing foreign
    }

    [Fact]
    public void Name_matched_service_in_System32_or_other_program_is_dropped()
    {
        _services.Add("FooSys", @"%SystemRoot%\System32\svchost.exe -k netsvcs")
            .Add("FooBar", "\"C:\\Program Files\\Bar\\bar.exe\"")
            .Add("FooRel", "svc.exe");

        var found = Scan(folder: Reliable(), serviceNames: ["FooSys", "FooBar", "FooRel"],
            others: [Program("Bar", "BarCorp", installLocation: @"C:\Program Files\Bar")]);

        AssertAbsent(found, $@"{Services}\FooSys");
        AssertAbsent(found, $@"{Services}\FooBar");
        AssertAbsent(found, $@"{Services}\FooRel");
    }

    [Fact]
    public void User_variables_only_resolved_for_session_user_objects()
    {
        var folder = $@"{Local}\Foo";
        _fs.AddFile($@"{folder}\foo.exe", new MockFileData(""));
        _reg.SetValue($@"HKLM\{CurrentVersion}\Run", "MachineFoo", @"%LOCALAPPDATA%\Foo\foo.exe")
            .SetValue($@"HKU\{Sid}\Software\Microsoft\Windows\CurrentVersion\Run", "UserFoo", @"%LOCALAPPDATA%\Foo\foo.exe");
        _tasks.AddAs(@"\OtherUser", "S-1-5-21-9999", @"%LOCALAPPDATA%\Foo\foo.exe")
            .AddAs(@"\NoUser", null, @"%LOCALAPPDATA%\Foo\foo.exe")
            .AddAs(@"\SessionUser", Sid, @"%LOCALAPPDATA%\Foo\foo.exe");
        const string commonLink = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Foo.lnk";
        const string userLink = @"C:\Users\TestUser\Desktop\Foo.lnk";
        _fs.AddFile(commonLink, new MockFileData(""));
        _fs.AddFile(userLink, new MockFileData(""));
        _shortcuts.Set(commonLink, @"%LOCALAPPDATA%\Foo\foo.exe").Set(userLink, @"%LOCALAPPDATA%\Foo\foo.exe");

        var found = Scan(folder: Reliable(folder));

        Assert.DoesNotContain(found, l => l.ValueName == "MachineFoo");
        Assert.Equal(Confidence.Safe,
            Single(found, $@"HKU\{Sid}\Software\Microsoft\Windows\CurrentVersion\Run", "UserFoo").Confidence);
        AssertAbsent(found, @"\OtherUser");
        AssertAbsent(found, @"\NoUser");
        Assert.Equal(Confidence.Safe, Single(found, @"\SessionUser").Confidence);
        AssertAbsent(found, commonLink);
        Assert.Equal(Confidence.Safe, Single(found, userLink).Confidence);
    }

    [Fact]
    public void Name_keys_below_SOFTWARE_Microsoft_are_never_preselected()
    {
        _reg.AddKey(@"HKLM\SOFTWARE\Microsoft\Edge")
            .AddKey(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Edge")
            .AddKey($@"HKU\{Sid}\Software\Microsoft\Edge");

        var found = Scan(Program(displayName: "Edge", publisher: "Microsoft"));

        Assert.DoesNotContain(found, l => l.Path.Contains(@"\Microsoft\Edge", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Container_does_not_cover_its_children()
    {
        _fs.AddDirectory($@"{Roaming}\FooCorp\Foo");
        _reg.AddKey(@"HKLM\SOFTWARE\FooCorp\Foo");

        var found = Scan(Program(displayName: "Foo 2.0 x64"));

        Assert.Equal(Confidence.Unsafe, Single(found, $@"{Roaming}\FooCorp\Foo").Confidence);
        Assert.Equal(ScanReasonKeys.PublisherOnly, Single(found, $@"{Roaming}\FooCorp").ReasonKey);
        Assert.Equal(Confidence.Unsafe, Single(found, @"HKLM\SOFTWARE\FooCorp\Foo").Confidence);
        Assert.Equal(ScanReasonKeys.PublisherOnly, Single(found, @"HKLM\SOFTWARE\FooCorp").ReasonKey);
    }

    [Fact]
    public void Microsoft_publisher_only_safe_findings()
    {
        _fs.AddFile($@"{Folder}\foo.exe", new MockFileData(""));
        _fs.AddDirectory($@"{Roaming}\Foo");
        _reg.AddKey(@"HKLM\SOFTWARE\Foo");
        _services.Add("FooDrv", $@"{Folder}\foo.sys", isDriver: true);

        var found = Scan(Program(publisher: "Microsoft Corporation"), folder: Reliable());

        Assert.NotEmpty(found);
        Assert.All(found, l => Assert.Equal(Confidence.Safe, l.Confidence));
        Assert.Equal(Confidence.Safe, Single(found, Folder).Confidence);
    }

    [Fact]
    public void Failing_location_does_not_abort_scan()
    {
        _fs.AddDirectory($@"{Roaming}\Foo");
        _tasks.Throw = new UnauthorizedAccessException();
        _services.Throw = new IOException();

        var found = Scan(folder: Reliable());

        Assert.Equal(Confidence.Likely, Single(found, $@"{Roaming}\Foo").Confidence);
    }
}
