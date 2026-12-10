using System.Diagnostics;
using System.IO.Abstractions.TestingHelpers;
using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Platform;
using BinBack.Core.Safety;
using BinBack.Core.Scan;
using BinBack.Core.Tests.Fakes;
using BinBack.Core.Uninstall;

namespace BinBack.Core.Tests.Uninstall;

public class ForcedRemovalPlannerTests
{
    private const string Sid = "S-1-5-21-1000-2000-3000-1001";
    private const string Folder = @"C:\Program Files\Foo";
    private const string Code = "{11111111-2222-3333-4444-555555555555}";
    private const string Msi1 = "{A0A0A0A0-0000-4000-8000-000000000001}";
    private const string Msi2 = "{A0A0A0A0-0000-4000-8000-000000000002}";
    private const string Uninstall = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Dependencies = @"HKLM\SOFTWARE\Classes\Installer\Dependencies";
    private const string CachedMsi = @"C:\Windows\Installer\1a2b3c.msi";

    private readonly MockFileSystem _fs = new();
    private readonly FakeRegistryView _reg = new();
    private readonly FakeKnownFolders _folders = new();
    private readonly FakePathResolver _links = new();
    private readonly FakeServiceView _services = new();
    private readonly FakeServiceControl _serviceControl = new();
    private readonly FakeProcessKiller _processes = new();
    private readonly FakeMsiApi _msi = new();
    private readonly FakeMachineEnvironment _machine = new();
    private readonly RecordingProcessRunner _runner = new();
    private readonly List<string> _log = [];

    private static readonly SessionUser User = new(Sid, @"PC\TestUser", @"C:\Users\TestUser", false);
    private static readonly SessionUser ForeignAdmin = new(Sid, @"PC\TestUser", @"C:\Users\TestUser", true);

    public ForcedRemovalPlannerTests()
    {
        _msi.Log = _log;
        _processes.Log = _log;
        _serviceControl.Log = _log;
        _runner.Log = _log;
    }

    private static InstalledProgram Program(
        ProgramKind kind = ProgramKind.Exe, ProgramScope scope = ProgramScope.Machine, RegArch arch = RegArch.X64,
        string? productCode = null, string? bundleProviderKey = null, string keyName = "Foo") =>
        new($"{scope}|{arch}|{keyName}", "Foo", "FooCorp", "1.0", kind, scope, arch, Folder, null, null, null, null, null,
            productCode, scope == ProgramScope.User
                ? $@"HKU\{Sid}\Software\Microsoft\Windows\CurrentVersion\Uninstall\{keyName}"
                : $@"{Uninstall}\{keyName}",
            false, false, bundleProviderKey, null, null);

    private static InstalledProgram MsiProgram() => Program(ProgramKind.Msi, productCode: Code, keyName: Code);

    private ForcedRemovalPlanner Planner()
    {
        var scanner = new LeftoverScanner(_fs, _reg, _folders, _links, _services, new FakeTaskView(), new FakeShortcutReader(),
            new FakeRestoreTarget(_fs));
        return new ForcedRemovalPlanner(_msi, scanner, _reg, _services, _serviceControl, _processes,
            new ProtectionRules(_folders, _links), _links, _machine, _runner);
    }

    private static ScanContext Context(InstalledProgram p, InstallFolder? folder = null, SessionUser? user = null) =>
        new(p, folder, user ?? User, [], [], null);

    private Task<ForcedPlan> Prepare(InstalledProgram p, InstallFolder? folder = null, SessionUser? user = null) =>
        Planner().PrepareAsync(p, Context(p, folder, user));

    private static InstallFolder Reliable(string path = Folder) => new(path, true);

    private static bool IsMsiReason(Leftover l) => l.ReasonKey.StartsWith("msi.", StringComparison.Ordinal);

    private void AddMsiRegistration()
    {
        _reg.AddKey($@"HKLM\SOFTWARE\Classes\Installer\Products\{MsiGuid.Pack(Code)}");
        _reg.AddKey($@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\Products\{MsiGuid.Pack(Code)}");
    }

    // ---- MSI ----

    [Fact]
    public async Task Msi_tries_api_first_and_skips_registry_when_successful()
    {
        AddMsiRegistration(); // stale in the fake registry: must not be offered after a successful API removal
        _msi.LocalPackage = CachedMsi;
        _msi.ConfigureResult = 0;
        _msi.StateAfterConfigure = MsiProductState.Absent;

        var plan = await Prepare(MsiProgram());

        Assert.True(plan.MsiApiRemoved);
        Assert.DoesNotContain(plan.Items, l => l.Kind == LeftoverKind.MsiRegistration || IsMsiReason(l));
        Assert.True(_log.IndexOf($"local {Code}") < _log.IndexOf($"configure {Code}"),
            "LocalPackage must be read before the product is removed");
    }

    [Theory]
    [InlineData(3010)]
    [InlineData(1641)]
    public async Task Msi_api_reboot_codes_count_as_success_and_request_reboot(int result)
    {
        _msi.ConfigureResult = result;

        var plan = await Prepare(MsiProgram());

        Assert.True(plan.MsiApiRemoved);
        Assert.True(plan.RebootRequired);
    }

    [Fact]
    public async Task Msi_api_failure_adds_registration_and_cached_msi()
    {
        AddMsiRegistration();
        _fs.AddFile(CachedMsi, new MockFileData(new byte[7]));
        _msi.LocalPackage = CachedMsi;
        _msi.ConfigureResult = 1603;
        _msi.StateAfterConfigure = MsiProductState.Installed;

        var plan = await Prepare(MsiProgram());

        Assert.False(plan.MsiApiRemoved);
        var product = Assert.Single(plan.Items,
            l => l.Path.EndsWith($@"Classes\Installer\Products\{MsiGuid.Pack(Code)}", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(LeftoverKind.MsiRegistration, product.Kind);
        Assert.Equal(Confidence.Safe, product.Confidence);
        var cached = Assert.Single(plan.Items, l => l.Kind == LeftoverKind.CachedMsi);
        Assert.Equal(CachedMsi, cached.Path, ignoreCase: true);
        Assert.Equal(Confidence.Safe, cached.Confidence);
    }

    [Fact]
    public async Task Msi_success_code_with_product_still_installed_is_not_removed()
    {
        AddMsiRegistration();
        _msi.ConfigureResult = 0;
        _msi.StateAfterConfigure = MsiProductState.Installed;

        var plan = await Prepare(MsiProgram());

        Assert.False(plan.MsiApiRemoved);
        Assert.Contains(plan.Items, l => l.Kind == LeftoverKind.MsiRegistration);
    }

    [Fact]
    public async Task Msi_api_exception_is_a_problem_not_a_crash()
    {
        AddMsiRegistration();
        _msi.ConfigureThrows = new InvalidOperationException("fake: msi kaputt");

        var plan = await Prepare(MsiProgram());

        Assert.False(plan.MsiApiRemoved);
        Assert.Contains(plan.Problems, p => p.Contains("msi kaputt", StringComparison.Ordinal));
        Assert.Contains(plan.Items, l => l.Kind == LeftoverKind.MsiRegistration);
    }

    [Fact]
    public async Task Exe_program_never_calls_msi_api()
    {
        await Prepare(Program());

        Assert.DoesNotContain(_log, e => e.StartsWith("configure", StringComparison.Ordinal));
    }

    // ---- Uninstall key ----

    [Fact]
    public async Task Uninstall_key_included_as_safe()
    {
        _reg.SetValue($@"{Uninstall}\Foo", "DisplayName", "Foo");

        var plan = await Prepare(Program());

        var key = Assert.Single(plan.Items, l => l.ReasonKey == ForcedRemovalPlanner.UninstallKeyReason);
        Assert.Equal(LeftoverKind.RegistryKey, key.Kind);
        Assert.Equal($@"{Uninstall}\Foo", key.Path);
        Assert.Equal(Confidence.Safe, key.Confidence);
    }

    [Fact]
    public async Task Uninstall_key_of_32bit_entry_is_reported_with_its_WOW6432Node_path()
    {
        const string wow = @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Foo";
        _reg.SetValue(wow, "DisplayName", "Foo");

        var plan = await Prepare(Program(arch: RegArch.X86));

        var key = Assert.Single(plan.Items, l => l.ReasonKey == ForcedRemovalPlanner.UninstallKeyReason);
        Assert.Equal(wow, key.Path);
    }

    [Fact]
    public async Task Missing_uninstall_key_is_not_reported()
    {
        var plan = await Prepare(Program());

        Assert.DoesNotContain(plan.Items, l => l.ReasonKey == ForcedRemovalPlanner.UninstallKeyReason);
    }

    [Fact]
    public async Task Store_program_has_no_uninstall_key()
    {
        var store = new InstalledProgram("store|Foo", "Foo", "FooCorp", "1.0", ProgramKind.Store, ProgramScope.User,
            RegArch.X64, null, null, null, null, null, null, null, "", false, false, null, "Foo_1.0_x64__abc", "Foo_abc");

        var plan = await Prepare(store);

        Assert.DoesNotContain(plan.Items, l => l.ReasonKey == ForcedRemovalPlanner.UninstallKeyReason);
    }

    // ---- Bundles ----

    [Fact]
    public async Task Chained_msis_listed_for_bundle()
    {
        const string bundleId = "{B0B0B0B0-0000-4000-8000-0000000000BB}";
        _reg.SetValue($@"{Dependencies}\Foo,bundle", "", bundleId)
            .AddKey($@"{Dependencies}\Foo,bundle\Dependents\{bundleId}")
            .SetValue($@"{Dependencies}\Prov1", "", Msi1)
            .AddKey($@"{Dependencies}\Prov1\Dependents\{bundleId}")
            .SetValue($@"{Dependencies}\Prov2", "", Msi2)
            .AddKey($@"{Dependencies}\Prov2\Dependents\{bundleId}")
            .AddKey($@"{Dependencies}\Prov2\Dependents\{{C0C0C0C0-0000-4000-8000-0000000000CC}}"); // shared

        var plan = await Prepare(Program(bundleProviderKey: "Foo,bundle", keyName: bundleId));

        Assert.Equal([Msi1], plan.ChainedProductCodes);
        Assert.DoesNotContain(_log, e => e.StartsWith("configure", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Chained_msi_with_unreadable_dependents_is_not_offered()
    {
        _reg.SetValue($@"{Dependencies}\Prov1", "", Msi1)
            .AddKey($@"{Dependencies}\Prov1\Dependents\Foo,bundle")
            .AddUnreadableKey($@"{Dependencies}\Prov1\Dependents");

        var plan = await Prepare(Program(bundleProviderKey: "Foo,bundle"));

        Assert.Empty(plan.ChainedProductCodes);
    }

    [Fact]
    public async Task Program_without_bundle_has_no_chained_codes()
    {
        var plan = await Prepare(Program());

        Assert.Empty(plan.ChainedProductCodes);
    }

    // ---- C1: per-user entries never drive machine MSI actions ----

    private static InstalledProgram UserMsiProgram() =>
        Program(ProgramKind.Msi, ProgramScope.User, productCode: Code, keyName: Code);

    private static bool IsMachineInstallerPath(Leftover l) =>
        l.Path.StartsWith(@"HKLM\SOFTWARE\Classes\Installer", StringComparison.OrdinalIgnoreCase)
        || l.Path.Contains(@"\UserData\S-1-5-18\", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public async Task Per_user_entry_with_a_machine_msi_code_never_removes_the_machine_product_C1()
    {
        // HKCU\…\Uninstall\{GUID of an HKLM MSI} with WindowsInstaller=1: the product is not registered for this user.
        AddMsiRegistration();
        _fs.AddFile(CachedMsi, new MockFileData(new byte[7]));
        _msi.LocalPackage = CachedMsi; // what the machine-context query would return

        var plan = await Prepare(UserMsiProgram(), Reliable());

        Assert.False(plan.MsiApiRemoved);
        Assert.DoesNotContain(_log, e => e.StartsWith("configure", StringComparison.Ordinal)
                                         || e.StartsWith("local ", StringComparison.Ordinal)
                                         || e.StartsWith("state ", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Items, IsMachineInstallerPath);
        Assert.DoesNotContain(plan.Items, l => l.Kind == LeftoverKind.CachedMsi);
    }

    [Fact]
    public async Task Per_user_msi_is_removed_by_de_elevated_msiexec_never_by_the_elevated_msi_api_R65()
    {
        AddMsiRegistration(); // machine registration of the same code: never offered for the per-user entry
        _msi.UserProducts.Add($"{Sid} {Code}");
        _msi.LocalPackage = CachedMsi;
        _runner.OnRun = () => _msi.UserProducts.Remove($"{Sid} {Code}"); // msiexec removed the per-user product
        _reg.AddKey(UserMsiProgram().RegistryKeyPath); // msiexec left the entry behind

        var plan = await Prepare(UserMsiProgram());

        var cmd = Assert.Single(_runner.Commands);
        Assert.Equal(@"C:\Windows\System32\msiexec.exe", cmd.FileName);
        Assert.Equal($"/x {Code} /qn /norestart", cmd.Arguments);
        Assert.Equal(Sid, cmd.RunAsSessionUserSid);
        Assert.True(plan.MsiApiRemoved);
        Assert.Contains($"userlocal {Sid} {Code}", _log);
        Assert.DoesNotContain(_log, e => e.StartsWith("configure", StringComparison.Ordinal)
                                         || e.StartsWith("local ", StringComparison.Ordinal)
                                         || e.StartsWith("state ", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Items, IsMachineInstallerPath);
        Assert.Contains(plan.Items, l => l.ReasonKey == ForcedRemovalPlanner.UninstallKeyReason); // cleanup continues
    }

    [Fact]
    public async Task Per_user_msi_still_installed_after_msiexec_is_a_problem_R65()
    {
        _msi.UserProducts.Add($"{Sid} {Code}");
        _msi.StateBefore = MsiProductState.Installed;
        _runner.ExitCode = 1603;

        var plan = await Prepare(UserMsiProgram());

        Assert.Single(_runner.Commands);
        Assert.False(plan.MsiApiRemoved);
        Assert.Contains(plan.Problems, p => p.Contains("1603", StringComparison.Ordinal));
        Assert.DoesNotContain(_log, e => e.StartsWith("configure", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Per_user_msi_without_de_elevation_skips_the_msi_step_and_cleans_up_R65()
    {
        _msi.UserProducts.Add($"{Sid} {Code}");
        _msi.StateBefore = MsiProductState.Installed;
        _runner.DeElevationFails = true;
        _reg.AddKey(UserMsiProgram().RegistryKeyPath);

        var plan = await Prepare(UserMsiProgram());

        Assert.Empty(_runner.Commands); // nothing started, no elevated fallback
        Assert.False(plan.MsiApiRemoved);
        Assert.Contains(plan.Problems, p => p.StartsWith(ForcedRemovalPlanner.UserMsiDeElevationProblem, StringComparison.Ordinal));
        Assert.DoesNotContain(_log, e => e.StartsWith("configure", StringComparison.Ordinal));
        Assert.Contains(plan.Items, l => l.ReasonKey == ForcedRemovalPlanner.UninstallKeyReason);
    }

    [Fact]
    public async Task Machine_msi_never_goes_through_msiexec()
    {
        AddMsiRegistration();

        await Prepare(MsiProgram());

        Assert.Empty(_runner.Commands);
        Assert.Contains($"configure {Code}", _log);
    }

    [Fact]
    public async Task Per_user_bundle_never_offers_machine_chained_msis_C1()
    {
        const string bundleId = "{B0B0B0B0-0000-4000-8000-0000000000BB}";
        _reg.SetValue($@"{Dependencies}\Foo,bundle", "", bundleId)
            .AddKey($@"{Dependencies}\Foo,bundle\Dependents\{bundleId}")
            .SetValue($@"{Dependencies}\Prov1", "", Msi1)
            .AddKey($@"{Dependencies}\Prov1\Dependents\{bundleId}");

        var plan = await Prepare(Program(scope: ProgramScope.User, bundleProviderKey: "Foo,bundle", keyName: bundleId));

        Assert.Empty(plan.ChainedProductCodes);
    }

    // ---- T12 deferred minors ----

    [Fact]
    public async Task Cached_msi_survives_a_failing_state_query_after_removal()
    {
        _fs.AddFile(CachedMsi, new MockFileData(new byte[7]));
        _msi.LocalPackage = CachedMsi;
        _msi.ConfigureResult = 0;
        _msi.QueryStateThrows = new InvalidOperationException("fake: state kaputt");

        var plan = await Prepare(MsiProgram());

        Assert.False(plan.MsiApiRemoved);
        Assert.Contains(plan.Problems, p => p.Contains("state kaputt", StringComparison.Ordinal));
        var cached = Assert.Single(plan.Items, l => l.Kind == LeftoverKind.CachedMsi);
        Assert.Equal(CachedMsi, cached.Path, ignoreCase: true);
    }

    [Fact]
    public async Task Leftovers_stay_offered_when_the_msi_api_removed_the_product()
    {
        _reg.SetValue($@"{Uninstall}\{Code}", "DisplayName", "Foo");
        _fs.AddFile($@"{Folder}\data.bin", new MockFileData(new byte[3]));
        _msi.ConfigureResult = 0;

        var plan = await Prepare(MsiProgram(), Reliable());

        Assert.True(plan.MsiApiRemoved);
        Assert.Contains(plan.Items, l => l.ReasonKey == ForcedRemovalPlanner.UninstallKeyReason);
        Assert.Contains(plan.Items, l => l.Kind is LeftoverKind.Directory or LeftoverKind.File
                                         && l.Path.StartsWith(Folder, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Failing_folder_check_is_a_problem_and_the_scan_still_runs()
    {
        _reg.SetValue($@"{Uninstall}\Foo", "DisplayName", "Foo");
        _processes.Add(100, $@"{Folder}\foo.exe");
        var throwing = new ThrowingResolver();
        var scanner = new LeftoverScanner(_fs, _reg, _folders, _links, _services, new FakeTaskView(), new FakeShortcutReader(),
            new FakeRestoreTarget(_fs));
        var planner = new ForcedRemovalPlanner(_msi, scanner, _reg, _services, _serviceControl, _processes,
            new ProtectionRules(_folders, throwing), throwing, _machine, _runner);

        var plan = await planner.PrepareAsync(Program(), Context(Program(), Reliable()));

        Assert.Empty(_processes.Killed);
        Assert.Contains(plan.Problems, p => p.Contains("resolver kaputt", StringComparison.Ordinal));
        Assert.Contains(plan.Items, l => l.ReasonKey == ForcedRemovalPlanner.UninstallKeyReason);
    }

    private sealed class ThrowingResolver : IPathResolver
    {
        public string? Resolve(string normalizedPath) => throw new InvalidOperationException("fake: resolver kaputt");
    }

    [Fact]
    public async Task Protected_uninstall_key_is_not_offered()
    {
        _reg.SetValue($@"{Uninstall}\Other", "DisplayName", "Other");
        var spoof = Program() with { RegistryKeyPath = Uninstall }; // the Uninstall container itself

        var plan = await Prepare(spoof);

        Assert.DoesNotContain(plan.Items, l => l.ReasonKey == ForcedRemovalPlanner.UninstallKeyReason);
    }

    // ---- I1 at stop time: per-user folder must still be inside the session profile ----

    private const string UserFolder = @"C:\Users\TestUser\AppData\Local\Foo";

    [Fact]
    public async Task Per_user_folder_swapped_for_a_junction_to_a_machine_folder_stops_nothing_I1()
    {
        // reliable at scan time; before the stop the user replaced it with a junction to a machine folder
        _links.AddLink(UserFolder, Folder);
        _processes.Add(100, $@"{Folder}\foo.exe");
        _processes.Add(101, $@"{UserFolder}\foo.exe");
        _services.Add("FooSvc", $@"""{Folder}\svc.exe""");

        var plan = await Prepare(Program(scope: ProgramScope.User), Reliable(UserFolder));

        Assert.Empty(_processes.Killed);
        Assert.DoesNotContain(_log, e => e.StartsWith("stop", StringComparison.Ordinal));
        Assert.Empty(plan.StoppedServices);
        Assert.Contains(ForcedRemovalPlanner.FolderChangedProblem, plan.Problems);
    }

    [Fact]
    public async Task Per_user_folder_inside_the_profile_still_stops_its_processes_I1()
    {
        _processes.Add(101, $@"{UserFolder}\foo.exe");
        _processes.Add(102, $@"{UserFolder}\linked\bar.exe");
        _links.AddLink($@"{UserFolder}\linked", Folder); // image resolves out of the profile: skipped

        var plan = await Prepare(Program(scope: ProgramScope.User), Reliable(UserFolder));

        Assert.Equal([101], _processes.Killed);
        Assert.DoesNotContain(ForcedRemovalPlanner.FolderChangedProblem, plan.Problems);
    }

    // ---- Foreign admin ----

    [Fact]
    public async Task Foreign_admin_cannot_force_remove_per_user_program()
    {
        _processes.Add(100, $@"{Folder}\foo.exe");
        _services.Add("FooSvc", $@"""{Folder}\svc.exe""");

        await Assert.ThrowsAsync<ForcedRemovalBlockedException>(() =>
            Prepare(Program(ProgramKind.Msi, ProgramScope.User, productCode: Code), Reliable(), ForeignAdmin));

        Assert.Empty(_log);
    }

    [Fact]
    public async Task Foreign_admin_may_force_remove_machine_program()
    {
        var plan = await Prepare(Program(), Reliable(), ForeignAdmin);

        Assert.NotNull(plan);
    }

    // ---- Processes and services ----

    [Fact]
    public async Task Kills_only_processes_from_reliable_install_folder()
    {
        _processes.Add(100, $@"{Folder}\foo.exe")
            .Add(101, $@"{Folder}\bin\helper.exe")
            .Add(102, @"C:\Program Files\Foo2\foo.exe")  // prefix-similar sibling
            .Add(103, @"C:\Program Files\Other\x.exe")
            .Add(104, null)                               // image unreadable
            .Add(105, $@"{Folder}\crit.exe", isCritical: true)
            .Add(4, $@"{Folder}\system.exe")
            .Add(0, $@"{Folder}\idle.exe")
            .Add(Environment.ProcessId, $@"{Folder}\self.exe");

        var plan = await Prepare(Program(), Reliable());

        Assert.Equal([100, 101], _processes.Killed.Order());
        Assert.Equal(2, plan.StoppedProcesses.Count);
        Assert.Contains(plan.StoppedProcesses, s => s.Contains("PID 100", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Process_whose_image_resolves_outside_the_folder_is_not_killed()
    {
        _links.AddLink($@"{Folder}\linked", @"D:\Elsewhere")
            .AddUnresolvable($@"{Folder}\broken");
        _processes.Add(100, $@"{Folder}\linked\x.exe")
            .Add(101, $@"{Folder}\broken\y.exe");

        await Prepare(Program(), Reliable());

        Assert.Empty(_processes.Killed);
    }

    [Fact]
    public async Task Nothing_is_stopped_without_reliable_folder()
    {
        _processes.Add(100, $@"{Folder}\foo.exe");
        _services.Add("FooSvc", $@"""{Folder}\svc.exe""");

        await Prepare(Program(), new InstallFolder(Folder, false));
        await Prepare(Program());

        Assert.DoesNotContain(_log, e => e.StartsWith("kill", StringComparison.Ordinal)
                                         || e.StartsWith("stop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nothing_is_stopped_in_protected_folder()
    {
        _processes.Add(100, @"C:\Program Files\foo.exe");
        _services.Add("FooSvc", @"C:\Program Files\svc.exe");

        await Prepare(Program(), Reliable(@"C:\Program Files"));

        Assert.Empty(_log);
    }

    [Fact]
    public async Task Kill_failure_is_reported_as_problem()
    {
        _processes.Add(100, $@"{Folder}\foo.exe");
        _processes.FailKill.Add(100);

        var plan = await Prepare(Program(), Reliable());

        Assert.Empty(plan.StoppedProcesses);
        Assert.Contains(plan.Problems, p => p.Contains("PID 100", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stops_services_from_folder_but_never_drivers_or_foreign_images()
    {
        _services.Add("FooSvc", $@"""{Folder}\svc.exe"" -service")
            .Add("FooSvc2", $@"%ProgramFiles%\Foo\svc2.exe /run")
            .Add("FooDrv", $@"{Folder}\drv.sys", isDriver: true)
            .Add("Shared", @"%SystemRoot%\System32\svchost.exe -k netsvcs")
            .Add("UserVar", @"%APPDATA%\Foo\svc.exe")
            .Add("Other", @"C:\Program Files\Other\svc.exe");

        var plan = await Prepare(Program(), Reliable());

        Assert.Equal(["stop FooSvc", "stop FooSvc2"], _log.Where(e => e.StartsWith("stop", StringComparison.Ordinal)));
        Assert.Equal(["FooSvc", "FooSvc2"], plan.StoppedServices);
        Assert.DoesNotContain(_log, e => e.StartsWith("delete-service", StringComparison.Ordinal));
        var service = Assert.Single(plan.Items, l => l.Kind == LeftoverKind.Service && l.Path.EndsWith(@"\FooSvc"));
        Assert.Equal(Confidence.Safe, service.Confidence);
    }

    [Fact]
    public async Task Service_stop_failure_is_reported_as_problem()
    {
        _services.Add("FooSvc", $@"{Folder}\svc.exe");
        _serviceControl.FailStop.Add("FooSvc");

        var plan = await Prepare(Program(), Reliable());

        Assert.Empty(plan.StoppedServices);
        Assert.Contains(plan.Problems, p => p.Contains("FooSvc", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Order_is_services_then_processes_then_msi_api()
    {
        _services.Add("FooSvc", $@"{Folder}\svc.exe");
        _processes.Add(100, $@"{Folder}\foo.exe");

        await Prepare(MsiProgram(), Reliable());

        var stop = _log.IndexOf("stop FooSvc");
        var kill = _log.IndexOf("kill 100");
        var configure = _log.IndexOf($"configure {Code}");
        Assert.True(stop >= 0 && stop < kill && kill < configure, string.Join(" | ", _log));
    }

    // ---- Process selection ----

    [Fact]
    public void Processes_under_SystemRoot_are_never_selected()
    {
        var running = new[] { new ProcessImage(100, @"C:\Windows\Foo\x.exe", false) };

        var selected = ForcedRemovalPlanner.SelectProcesses(running, @"C:\Windows\Foo", _links, _machine, -1);

        Assert.Empty(selected);
    }

    // ---- Windows smoke test (real process, only a copied PING.EXE in a fresh %TEMP% folder) ----

    [Fact]
    public void Windows_killer_terminates_copied_ping_in_temp_folder()
    {
        var created = Path.Combine(Path.GetTempPath(), $"BINBACK_Kill_{Guid.NewGuid():N}");
        Directory.CreateDirectory(created);
        // The temp path may contain 8.3 names (C:\Users\TESTUS~1\…), the process image path never does: use the
        // final (long) path of the created folder, so the selection is deterministic.
        var folder = new WindowsPathResolver().Resolve(PathNormalizer.Normalize(created)) ?? created;
        var exe = Path.Combine(folder, "PING.EXE");
        File.Copy(Path.Combine(WindowsMachineEnvironment.Instance.System32, "PING.EXE"), exe);
        using var ping = Process.Start(new ProcessStartInfo(exe, "-n 30 127.0.0.1")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        })!;
        try
        {
            var killer = new WindowsProcessKiller();
            var normalized = PathNormalizer.Normalize(folder);
            // Process.Start returns after CreateProcess: the process and its image path are listed already.
            var selected = ForcedRemovalPlanner.SelectProcesses(killer.List(), normalized, new WindowsPathResolver(),
                WindowsMachineEnvironment.Instance, Environment.ProcessId);

            var target = Assert.Single(selected);
            Assert.Equal(ping.Id, target.Id);
            Assert.Equal(ProcessKillStatus.Killed, killer.Kill(target, ForcedRemovalPlanner.KillTimeout).Status);
            Assert.True(ping.WaitForExit(5000));
            Assert.Equal(1, ping.ExitCode);
        }
        finally
        {
            if (!ping.HasExited)
                ping.Kill();
            ping.WaitForExit(5000);
            for (var attempt = 0; attempt < 10 && Directory.Exists(folder); attempt++)
            {
                try
                {
                    Directory.Delete(folder, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(200);
                }
            }
        }
    }

    [Fact]
    public void Windows_killer_refuses_own_process_and_system()
    {
        var killer = new WindowsProcessKiller();

        Assert.Equal(ProcessKillStatus.Failed,
            killer.Kill(new ProcessImage(Environment.ProcessId, Environment.ProcessPath, false), TimeSpan.Zero).Status);
        Assert.Equal(ProcessKillStatus.Failed, killer.Kill(new ProcessImage(4, "System", false), TimeSpan.Zero).Status);
    }
}
