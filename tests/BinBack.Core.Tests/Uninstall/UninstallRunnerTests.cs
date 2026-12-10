using System.ComponentModel;
using System.IO.Abstractions.TestingHelpers;
using BinBack.Core.Inventory;
using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Platform;
using BinBack.Core.Tests.Fakes;
using BinBack.Core.Uninstall;
using static BinBack.Core.Tests.Uninstall.UninstallCommandBuilderTests;

namespace BinBack.Core.Tests.Uninstall;

public class UninstallRunnerTests
{
    private const string Key = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\App";
    private const string UserKey = @"HKU\S-1-5-21-1-2-3-1001\Software\Microsoft\Windows\CurrentVersion\Uninstall\App";
    private const string Exe = @"C:\App\uninst.exe";
    private const string Guid = "{11111111-2222-3333-4444-555555555555}";
    private const string Logs = @"C:\ProgramData\BinBack\Logs";
    private const string SessionManager = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager";

    private static readonly SessionUser Self = new("S-1-5-21-1-2-3-1001", @"PC\u", @"C:\Users\u", false);
    private static readonly SessionUser Foreign = Self with { IsForeignAdmin = true };

    private readonly FakeRegistryView _reg = new();
    private readonly FakeMsi _msi = new();
    private readonly FakeStore _store = new();
    private readonly FakeProcessRunner _runner = new();
    private readonly MockFileSystem _fs = new();
    private readonly FakeSecureFolder _secure;

    public UninstallRunnerTests()
    {
        _secure = new FakeSecureFolder(_fs);
        _fs.AddDirectory(Logs);
        _reg.AddKey(Key);
    }

    private UninstallRunner Runner(TimeSpan? grace = null) =>
        new(_reg, _msi, _store, _runner, _secure, Logs)
        {
            FileExists = path => string.Equals(path, Exe, StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(path, @"C:\Windows\System32\msiexec.exe", StringComparison.OrdinalIgnoreCase),
            MachineEnvironment = new FakeMachineEnvironment(),
            UserVariable = name => string.Equals(name, "SystemRoot", StringComparison.OrdinalIgnoreCase) ? @"C:\Users\u\evil" : null,
            PollInterval = TimeSpan.FromMilliseconds(5),
            GracePeriod = grace ?? TimeSpan.FromMilliseconds(50),
        };

    private static InstalledProgram ExeProgram(ProgramScope scope = ProgramScope.Machine, string key = Key) =>
        Program(ProgramKind.Exe, uninstall: Exe + " /x", scope: scope, keyPath: key);

    [Fact]
    public async Task Outcome_depends_on_entry_presence_not_exit_code()
    {
        _runner.ExitCode = 0;
        var stillThere = await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        _runner.ExitCode = 1;
        _runner.During = () => _reg.DeleteKeyTree(Key, RegArch.X64);
        var gone = await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(new UninstallResult(UninstallOutcome.Incomplete, 0, false), stillThere);
        Assert.Equal(new UninstallResult(UninstallOutcome.Removed, 1, false), gone);
        Assert.Equal(2, _runner.Commands.Count);
        Assert.Equal(new ProcessCommand(Exe, "/x"), _runner.Commands[0]);
    }

    [Fact]
    public async Task Keeps_waiting_while_entry_exists_after_launcher_exit()
    {
        var polls = 0;
        var launcherDone = false;
        _runner.During = () => launcherDone = true; // the launcher (e.g. NSIS) exits at once, its copy keeps working
        _reg.BeforeKeyExists = (path, _) =>
        {
            if (!launcherDone || !string.Equals(path, Key, StringComparison.OrdinalIgnoreCase))
                return;
            if (++polls == 4)
                _reg.DeleteKeyTree(Key, RegArch.X64); // gone only after 3 polls that still found it
        };

        var result = await Runner(grace: TimeSpan.FromSeconds(30))
            .RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Removed, result.Outcome);
        Assert.True(polls >= 4);
    }

    [Fact]
    public async Task Grace_period_ends_with_Incomplete_if_the_entry_stays()
    {
        var polls = 0;
        _reg.BeforeKeyExists = (_, _) => polls++;

        var result = await Runner(grace: TimeSpan.FromMilliseconds(100))
            .RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Incomplete, result.Outcome);
        Assert.True(polls > 2);
    }

    [Fact]
    public async Task Stop_waiting_skips_the_grace_period()
    {
        using var stop = new CancellationTokenSource();
        _runner.During = stop.Cancel;

        var result = await Runner(grace: TimeSpan.FromMinutes(5))
            .RunAsync(ExeProgram(), new UninstallOptions(false), Self, stop.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(UninstallOutcome.Incomplete, result.Outcome);
        Assert.Contains(UninstallRunner.StoppedWaitingNote, result.Detail);
    }

    [Fact]
    public async Task Exit_1602_with_entry_present_is_Cancelled_but_presence_wins()
    {
        _runner.ExitCode = 1602;
        var cancelled = await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        _runner.During = () => _reg.DeleteKeyTree(Key, RegArch.X64);
        var removed = await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Cancelled, cancelled.Outcome);
        Assert.Equal(1602, cancelled.ExitCode);
        Assert.Equal(UninstallOutcome.Removed, removed.Outcome);
    }

    [Fact]
    public async Task Exit_1605_is_no_success()
    {
        _runner.ExitCode = 1605;

        var result = await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Incomplete, result.Outcome);
        Assert.Contains("1605", result.Detail);
    }

    [Theory]
    [InlineData(3010)]
    [InlineData(1641)]
    public async Task Reboot_exit_codes_request_a_reboot(int code)
    {
        _runner.ExitCode = code;
        _runner.During = () => _reg.DeleteKeyTree(Key, RegArch.X64);

        var result = await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(new UninstallResult(UninstallOutcome.Removed, code, true), result);
    }

    [Fact]
    public async Task More_PendingFileRenameOperations_after_the_run_request_a_reboot()
    {
        _reg.SetValue(SessionManager, "PendingFileRenameOperations", new[] { @"\??\C:\a", "" });
        _runner.During = () =>
        {
            _reg.DeleteKeyTree(Key, RegArch.X64);
            _reg.SetValue(SessionManager, "PendingFileRenameOperations", new[] { @"\??\C:\a", "", @"\??\C:\App\x.dll", "" });
        };

        var result = await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(new UninstallResult(UninstallOutcome.Removed, null, true), result);
    }

    [Fact]
    public async Task Unchanged_PendingFileRenameOperations_request_no_reboot()
    {
        _reg.SetValue(SessionManager, "PendingFileRenameOperations", new[] { @"\??\C:\a", "" });
        _runner.During = () => _reg.DeleteKeyTree(Key, RegArch.X64);

        var result = await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.False(result.RebootRequired);
    }

    [Fact]
    public async Task Foreign_admin_blocks_user_scope_programs()
    {
        _reg.AddKey(UserKey);
        var user = ExeProgram(ProgramScope.User, UserKey);
        var store = StoreProgram("App_1.0_x64__abc");

        var exeResult = await Runner().RunAsync(user, new UninstallOptions(false), Foreign, CancellationToken.None);
        var storeResult = await Runner().RunAsync(store, new UninstallOptions(false), Foreign, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Blocked, exeResult.Outcome);
        Assert.Equal(UninstallOutcome.Blocked, storeResult.Outcome);
        Assert.Equal(UninstallRunner.ForeignAdminMessage, exeResult.Detail);
        Assert.Empty(_runner.Commands);
        Assert.Empty(_store.Removed);
    }

    [Fact]
    public async Task Foreign_admin_may_uninstall_machine_programs()
    {
        _runner.During = () => _reg.DeleteKeyTree(Key, RegArch.X64);

        var result = await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Foreign, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Removed, result.Outcome);
    }

    [Fact]
    public async Task Missing_executable_is_Incomplete_without_starting_anything()
    {
        var p = Program(ProgramKind.Exe, uninstall: @"C:\Gone\uninst.exe /x", keyPath: Key);

        var result = await Runner().RunAsync(p, new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Incomplete, result.Outcome);
        Assert.Null(result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Detail));
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task User_scope_exe_uninstallers_run_de_elevated_as_the_session_user_R48()
    {
        _reg.AddKey(UserKey);
        var r14 = Program(ProgramKind.Msi, uninstall: Exe + " /x", productCode: null, scope: ProgramScope.User, keyPath: UserKey);

        await Runner().RunAsync(ExeProgram(ProgramScope.User, UserKey), new UninstallOptions(false), Self, CancellationToken.None);
        await Runner().RunAsync(r14, new UninstallOptions(false), Self, CancellationToken.None);
        await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal([Self.Sid, Self.Sid, null], _runner.Commands.Select(c => c.RunAsSessionUserSid));
    }

    [Fact]
    public async Task Per_user_msi_runs_msiexec_de_elevated_R65()
    {
        // R65: cached package and custom actions of a per-user MSI are user-controlled – never an elevated msiexec.
        _reg.AddKey(UserKey);
        _msi.State = MsiProductState.Installed;
        _msi.UserProducts.Add($"{Self.Sid} {Guid}");
        var p = Program(ProgramKind.Msi, uninstall: null, productCode: Guid, scope: ProgramScope.User, keyPath: UserKey);

        await Runner().RunAsync(p, new UninstallOptions(false), Self, CancellationToken.None);
        await Runner().RunAsync(p, new UninstallOptions(true), Self, CancellationToken.None);

        Assert.Equal(2, _runner.Commands.Count);
        Assert.All(_runner.Commands, cmd =>
        {
            Assert.Equal(@"C:\Windows\System32\msiexec.exe", cmd.FileName);
            Assert.StartsWith($"/x {Guid}", cmd.Arguments, StringComparison.Ordinal);
            Assert.Equal(Self.Sid, cmd.RunAsSessionUserSid);
        });
        Assert.Contains("/qn", _runner.Commands[1].Arguments, StringComparison.Ordinal);
        Assert.DoesNotContain("/l*v", _runner.Commands[1].Arguments, StringComparison.Ordinal); // user cannot write our logs
        Assert.Empty(_fs.Directory.GetFiles(Logs));
        Assert.Empty(_msi.Queried); // presence of a per-user product: user context only (C1)
        Assert.NotEmpty(_msi.UserQueried);
    }

    [Fact]
    public async Task Per_user_msi_without_de_elevation_starts_nothing_R65()
    {
        _reg.AddKey(UserKey);
        _msi.State = MsiProductState.Installed;
        _msi.UserProducts.Add($"{Self.Sid} {Guid}");
        _runner.DeElevationFails = true;
        var p = Program(ProgramKind.Msi, uninstall: null, productCode: Guid, scope: ProgramScope.User, keyPath: UserKey);

        var result = await Runner().RunAsync(p, new UninstallOptions(true), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Incomplete, result.Outcome);
        Assert.StartsWith(UninstallRunner.UserMsiDeElevationFailedMessage, result.Detail, StringComparison.Ordinal);
        Assert.Empty(_runner.Commands); // nothing started, no elevated fallback
    }

    [Fact]
    public async Task Per_user_entry_with_a_machine_msi_code_runs_its_own_uninstaller_de_elevated_C1()
    {
        // HKCU\…\Uninstall\{GUID of an HKLM MSI}, WindowsInstaller=1: never an elevated msiexec /x of the machine product.
        _reg.AddKey(UserKey);
        _msi.State = MsiProductState.Installed; // what the machine context would report
        var spoof = Program(ProgramKind.Msi, uninstall: Exe + " /x", productCode: Guid, scope: ProgramScope.User, keyPath: UserKey);

        await Runner().RunAsync(spoof, new UninstallOptions(true), Self, CancellationToken.None);

        var cmd = Assert.Single(_runner.Commands);
        Assert.Equal(Exe, cmd.FileName);
        Assert.Equal(Self.Sid, cmd.RunAsSessionUserSid);
        Assert.Empty(_msi.Queried);
        Assert.Empty(_fs.Directory.GetFiles(Logs)); // no MSI log either
    }

    [Theory]
    [InlineData("MsiExec.exe /X" + Guid)]
    [InlineData(@"""C:\Windows\System32\msiexec.exe"" /x " + Guid)]
    public async Task Per_user_entry_whose_uninstaller_is_msiexec_of_a_foreign_product_is_blocked_C1(string uninstall)
    {
        _reg.AddKey(UserKey);
        var spoof = Program(ProgramKind.Msi, uninstall: uninstall, productCode: Guid, scope: ProgramScope.User, keyPath: UserKey);

        var result = await Runner().RunAsync(spoof, new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Blocked, result.Outcome);
        Assert.Equal(UninstallRunner.UserMsiNotRegisteredMessage, result.Detail);
        Assert.Empty(_runner.Commands);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{not-a-guid}")]
    public async Task Per_user_msiexec_entry_without_a_valid_product_code_is_blocked_with_an_accurate_message(string? code)
    {
        _reg.AddKey(UserKey);
        var p = Program(ProgramKind.Msi, uninstall: "MsiExec.exe /X" + Guid, productCode: code, scope: ProgramScope.User,
            keyPath: UserKey);

        var result = await Runner().RunAsync(p, new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Blocked, result.Outcome);
        Assert.Equal(UninstallRunner.UserMsiNoProductCodeMessage, result.Detail);
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task Failed_de_elevation_starts_nothing_and_never_falls_back_to_elevated_R48()
    {
        _reg.AddKey(UserKey);
        _runner.DeElevationFails = true;

        var result = await Runner().RunAsync(
            ExeProgram(ProgramScope.User, UserKey), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Incomplete, result.Outcome);
        Assert.Null(result.ExitCode);
        Assert.StartsWith(UninstallRunner.DeElevationFailedMessage, result.Detail);
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task Removed_while_job_processes_still_run_is_reported()
    {
        _runner.StillRunning = true;
        _runner.During = () => _reg.DeleteKeyTree(Key, RegArch.X64);

        var result = await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Removed, result.Outcome);
        Assert.True(result.StillRunning);
    }

    [Fact]
    public async Task Failing_presence_check_counts_as_still_installed_and_never_escapes()
    {
        Func<bool>? check = null;
        _runner.OnStillInstalled = f => check = f;
        _runner.During = () => _reg.BeforeKeyExists = (_, _) => throw new IOException("fake: registry error");

        var result = await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Incomplete, result.Outcome);
        Assert.True(check!());
    }

    [Fact]
    public async Task Already_stopped_starts_nothing()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        _store.Installed.Add(StoreProgram("App_1.0_x64__abc"));
        var msi = Program(ProgramKind.Msi, uninstall: null, productCode: Guid, keyPath: Key);

        var exe = await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Self, stop.Token);
        var silentMsi = await Runner().RunAsync(msi, new UninstallOptions(true), Self, stop.Token);
        var store = await Runner().RunAsync(StoreProgram("App_1.0_x64__abc"), new UninstallOptions(false), Self, stop.Token);

        Assert.All([exe, silentMsi, store], r => Assert.Equal(
            new UninstallResult(UninstallOutcome.Cancelled, null, false, UninstallRunner.NotStartedNote), r));
        Assert.Empty(_runner.Commands);
        Assert.Empty(_store.Removed);
        Assert.Empty(_fs.Directory.GetFiles(Logs));
    }

    [Fact]
    public async Task Start_failure_is_Incomplete()
    {
        _runner.StartError = new Win32Exception(193);

        var result = await Runner().RunAsync(ExeProgram(), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Incomplete, result.Outcome);
        Assert.StartsWith(UninstallRunner.StartFailedMessage, result.Detail);
    }

    [Fact]
    public async Task Silent_msi_logs_into_a_new_admin_owned_file()
    {
        var p = Program(ProgramKind.Msi, uninstall: "MsiExec.exe /I" + Guid, productCode: Guid, keyPath: Key)
            with { DisplayName = "Foo Bar/1.0" };
        _runner.During = () => _reg.DeleteKeyTree(Key, RegArch.X64);

        var result = await Runner().RunAsync(p, new UninstallOptions(true), Self, CancellationToken.None);

        var log = Assert.Single(_fs.Directory.GetFiles(Logs));
        Assert.Matches(@"\\msi-\d{8}-\d{6}-Foo_Bar_1\.0\.log$", log);
        Assert.Contains(Logs, _secure.Ensured);
        var cmd = Assert.Single(_runner.Commands);
        Assert.Equal(@"C:\Windows\System32\msiexec.exe", cmd.FileName);
        Assert.Equal($"/x {Guid} /qn /norestart /l*v \"{log}\"", cmd.Arguments);
        Assert.Equal(UninstallOutcome.Removed, result.Outcome);
    }

    [Fact]
    public async Task Visible_msi_creates_no_log()
    {
        var p = Program(ProgramKind.Msi, uninstall: null, productCode: Guid, keyPath: Key);

        await Runner().RunAsync(p, new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Empty(_fs.Directory.GetFiles(Logs));
        Assert.Equal($"/x {Guid}", Assert.Single(_runner.Commands).Arguments);
    }

    [Fact]
    public async Task Unsafe_log_folder_starts_nothing()
    {
        _secure.Unsafe.Add(Logs);
        var p = Program(ProgramKind.Msi, uninstall: null, productCode: Guid, keyPath: Key);

        var result = await Runner().RunAsync(p, new UninstallOptions(true), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Incomplete, result.Outcome);
        Assert.StartsWith(UninstallRunner.LogFailedMessage, result.Detail);
        Assert.Empty(_runner.Commands);
    }

    [Theory]
    [InlineData(MsiProductState.Installed, UninstallOutcome.Incomplete)]
    [InlineData(MsiProductState.Advertised, UninstallOutcome.Incomplete)]
    [InlineData(MsiProductState.Absent, UninstallOutcome.Removed)]
    [InlineData(MsiProductState.Unknown, UninstallOutcome.Removed)]
    public async Task Msi_product_state_counts_as_presence(MsiProductState state, UninstallOutcome expected)
    {
        _msi.State = state;
        _runner.During = () => _reg.DeleteKeyTree(Key, RegArch.X64);
        var p = Program(ProgramKind.Msi, uninstall: null, productCode: Guid, keyPath: Key);

        var result = await Runner().RunAsync(p, new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Contains(Guid, _msi.Queried);
    }

    [Fact]
    public async Task Store_app_removed_when_the_package_is_gone()
    {
        const string name = "App_1.0_x64__abc";
        _store.Installed.AddRange([StoreProgram(name), StoreProgram("Other_1.0_x64__abc")]);
        _store.OnRemove = n => _store.Installed.RemoveAll(x => x.PackageFullName == n);

        var result = await Runner().RunAsync(StoreProgram(name), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(new UninstallResult(UninstallOutcome.Removed, null, false), result);
        Assert.Equal([name], _store.Removed);
        Assert.Equal([Self.Sid], _store.ListedSids);
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task Store_app_still_listed_is_Incomplete_even_if_removal_reported_success()
    {
        const string name = "App_1.0_x64__abc";
        _store.Installed.Add(StoreProgram(name));
        _store.Result = true;

        var result = await Runner().RunAsync(StoreProgram(name), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Incomplete, result.Outcome);
    }

    [Fact]
    public async Task Store_app_with_failed_listing_counts_as_present_unless_removal_succeeded()
    {
        const string name = "App_1.0_x64__abc";

        _store.Result = false;
        var failed = await Runner().RunAsync(StoreProgram(name), new UninstallOptions(false), Self, CancellationToken.None);
        _store.Result = true;
        var ok = await Runner().RunAsync(StoreProgram(name), new UninstallOptions(false), Self, CancellationToken.None);

        Assert.Equal(UninstallOutcome.Incomplete, failed.Outcome);
        Assert.Equal(UninstallOutcome.Removed, ok.Outcome);
    }

    [Fact]
    public async Task Store_removal_stops_waiting_on_timeout_and_on_request()
    {
        const string name = "App_1.0_x64__abc";
        _store.Installed.AddRange([StoreProgram(name), StoreProgram("Other_1.0_x64__abc")]);
        _store.Pending = new TaskCompletionSource<bool>();

        var timedOut = await new UninstallRunner(_reg, _msi, _store, _runner, _secure, Logs)
            { StoreTimeout = TimeSpan.FromMilliseconds(50) }
            .RunAsync(StoreProgram(name), new UninstallOptions(false), Self, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var stopped = await Runner().RunAsync(StoreProgram(name), new UninstallOptions(false), Self, stop.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(UninstallOutcome.Incomplete, timedOut.Outcome);
        Assert.Equal(UninstallRunner.StoreTimeoutNote, timedOut.Detail);
        Assert.Equal(UninstallOutcome.Incomplete, stopped.Outcome);
        Assert.Equal(UninstallRunner.StoppedWaitingNote, stopped.Detail);
    }

    private static InstalledProgram StoreProgram(string fullName) => new(
        Id: $"Store|{fullName}", DisplayName: fullName, Publisher: null, Version: null, Kind: ProgramKind.Store,
        Scope: ProgramScope.User, Arch: RegArch.X64, InstallLocation: null, UninstallString: null,
        QuietUninstallString: null, DisplayIcon: null, EstimatedSizeKb: null, InstallDate: null, ProductCode: null,
        RegistryKeyPath: "", IsSystemComponent: false, HasParent: false, BundleProviderKey: null,
        PackageFullName: fullName, PackageFamilyName: null);

    private sealed class FakeProcessRunner : IProcessRunner
    {
        public List<ProcessCommand> Commands { get; } = [];

        public int? ExitCode { get; set; }

        public bool StillRunning { get; set; }

        public Action<Func<bool>>? OnStillInstalled { get; set; }

        public Action? During { get; set; }

        public Exception? StartError { get; set; }

        /// <summary>Like the real runner when de-elevation is impossible: throws before anything is started.</summary>
        public bool DeElevationFails { get; set; }

        public Task<ProcessRunResult> RunAndWaitForJobAsync(
            ProcessCommand cmd, Func<bool> stillInstalled, IProgress<string>? p, CancellationToken stopWaiting)
        {
            if (StartError is not null)
                throw StartError;
            if (DeElevationFails && cmd.RunAsSessionUserSid is not null)
                throw new DeElevationException("fake: no shell window");
            Commands.Add(cmd); // = started
            OnStillInstalled?.Invoke(stillInstalled);
            During?.Invoke();
            return Task.FromResult(new ProcessRunResult(ExitCode, StillRunning));
        }
    }

    private sealed class FakeMsi : IMsiApi
    {
        public MsiProductState State { get; set; } = MsiProductState.Unknown;

        public List<string> Queried { get; } = [];

        public MsiProductState QueryProductState(string productCode)
        {
            Queried.Add(productCode);
            return State;
        }

        public string? GetLocalPackage(string productCode) => throw new InvalidOperationException("not used");

        public int ConfigureProductAbsent(string productCode) =>
            throw new InvalidOperationException("The runner must never remove products itself.");

        /// <summary>"&lt;sid&gt; &lt;code&gt;" registered in a per-user context; their state is <see cref="State"/>.</summary>
        public HashSet<string> UserProducts { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> UserQueried { get; } = [];

        public MsiProductState QueryUserProductState(string productCode, string userSid)
        {
            UserQueried.Add(productCode);
            return UserProducts.Contains($"{userSid} {productCode}") ? State : MsiProductState.Unknown;
        }

        public string? GetUserLocalPackage(string productCode, string userSid) => throw new InvalidOperationException("not used");
    }

    private sealed class FakeStore : IStoreAppSource
    {
        public List<InstalledProgram> Installed { get; } = [];

        public List<string> Removed { get; } = [];

        public List<string> ListedSids { get; } = [];

        public bool Result { get; set; } = true;

        public Action<string>? OnRemove { get; set; }

        public TaskCompletionSource<bool>? Pending { get; set; }

        public IReadOnlyList<InstalledProgram> List(string userSid)
        {
            ListedSids.Add(userSid);
            return Installed.ToList();
        }

        public Task<bool> RemoveAsync(string packageFullName)
        {
            Removed.Add(packageFullName);
            if (Pending is not null)
                return Pending.Task;
            OnRemove?.Invoke(packageFullName);
            return Task.FromResult(Result);
        }
    }
}
