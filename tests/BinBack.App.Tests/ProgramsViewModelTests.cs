using System.Windows.Media;
using BinBack.App.Resources;
using BinBack.App.Services;
using BinBack.App.ViewModels;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.App.Tests;

public class ProgramsViewModelTests
{
    private const string SessionAccount = @"PC\anna";

    [Fact]
    public async Task Search_filters_name_and_publisher()
    {
        var vm = await LoadedViewModel(
            Program("7-Zip", "Igor Pavlov"),
            Program("Firefox", "Mozilla"),
            Program("Thunderbird", "Mozilla Foundation"),
            Program("Zoom", publisher: null));

        vm.SearchText = "mozilla";
        Assert.Equal(["Firefox", "Thunderbird"], Names(vm));

        vm.SearchText = "  FIREFOX ";
        Assert.Equal(["Firefox"], Names(vm));

        vm.SearchText = "7-zip";
        Assert.Equal(["7-Zip"], Names(vm));

        vm.SearchText = "";
        Assert.Equal(["7-Zip", "Firefox", "Thunderbird", "Zoom"], Names(vm));
    }

    [Fact]
    public async Task System_entries_hidden_by_default()
    {
        var vm = await LoadedViewModel(
            Program("Visible App"),
            Program("Runtime Component", isSystemComponent: true),
            Program("Security Update KB123", hasParent: true),
            Program("Store Framework", kind: ProgramKind.Store, scope: ProgramScope.User, isSystemComponent: true));

        Assert.False(vm.ShowSystemEntries);
        Assert.Equal(["Visible App"], Names(vm));

        vm.ShowSystemEntries = true;
        Assert.Equal(["Runtime Component", "Security Update KB123", "Store Framework", "Visible App"], Names(vm));
    }

    [Fact]
    public async Task Broken_rows_offer_force_only()
    {
        var actions = new RecordingActions();
        var vm = await LoadedViewModel(actions, User(foreign: false), Program("Old Tool", isBroken: true), Program("Good Tool"));

        var broken = Row(vm, "Old Tool");
        Assert.False(broken.CanUninstall);
        Assert.True(broken.CanForce);
        Assert.Null(broken.BlockedReason);

        var good = Row(vm, "Good Tool");
        Assert.True(good.CanUninstall);
        Assert.False(good.CanForce); // R63: forced removal only for broken entries (or via AskForce after a failure)

        vm.Selected = broken;
        Assert.False(vm.UninstallCommand.CanExecute(null));
        Assert.True(vm.ForceRemoveCommand.CanExecute(null));
        Assert.Null(vm.ForceBlockedReason);

        await vm.ForceRemoveCommand.ExecuteAsync(null);
        Assert.Equal(["force:Old Tool"], actions.Calls);

        vm.Selected = good;
        Assert.True(vm.UninstallCommand.CanExecute(null));
        Assert.False(vm.ForceRemoveCommand.CanExecute(null));
        Assert.Equal(Strings.BlockedReason_ForceOnlyBroken, vm.ForceBlockedReason);
        await vm.ForceRemoveCommand.ExecuteAsync(null);
        await vm.UninstallCommand.ExecuteAsync(null);
        Assert.Equal(["force:Old Tool", "uninstall:Good Tool"], actions.Calls);

        vm.Selected = null;
        Assert.False(vm.UninstallCommand.CanExecute(null));
        Assert.False(vm.ForceRemoveCommand.CanExecute(null));
    }

    [Fact]
    public async Task Unavailable_actions_disable_uninstall_and_force()
    {
        var actions = new RecordingActions(unavailableReason: "keine Sicherung möglich");
        var vm = await LoadedViewModel(actions, User(foreign: false), Program("Good Tool"));

        vm.Selected = Row(vm, "Good Tool");

        Assert.False(vm.UninstallCommand.CanExecute(null));
        Assert.False(vm.ForceRemoveCommand.CanExecute(null));
        Assert.Equal("keine Sicherung möglich", vm.ActionBlockedReason);
        Assert.Equal("keine Sicherung möglich", vm.ForceBlockedReason);
        await vm.UninstallCommand.ExecuteAsync(null);
        Assert.Empty(actions.Calls);
    }

    [Fact]
    public async Task Foreign_admin_disables_user_scope_rows()
    {
        var vm = await LoadedViewModel(new RecordingActions(), User(foreign: true),
            Program("Per-User App", scope: ProgramScope.User),
            Program("Broken Per-User App", scope: ProgramScope.User, isBroken: true),
            Program("Store App", kind: ProgramKind.Store, scope: ProgramScope.User),
            Program("Machine App", scope: ProgramScope.Machine));

        Assert.True(vm.IsForeignAdmin);
        Assert.Contains(SessionAccount, vm.ForeignAdminMessage, StringComparison.Ordinal);

        foreach (var name in new[] { "Per-User App", "Broken Per-User App", "Store App" })
        {
            var row = Row(vm, name);
            Assert.False(row.CanUninstall);
            Assert.False(row.CanForce);
            Assert.False(string.IsNullOrWhiteSpace(row.BlockedReason));
            Assert.Contains(SessionAccount, row.BlockedReason, StringComparison.Ordinal);

            vm.Selected = row;
            Assert.False(vm.UninstallCommand.CanExecute(null));
            Assert.False(vm.ForceRemoveCommand.CanExecute(null));
        }

        var machine = Row(vm, "Machine App");
        Assert.True(machine.CanUninstall);
        Assert.False(machine.CanForce); // intact (R63)
        Assert.Null(machine.BlockedReason);
    }

    [Fact]
    public async Task Same_user_keeps_user_scope_rows_enabled()
    {
        var vm = await LoadedViewModel(new RecordingActions(), User(foreign: false), Program("Per-User App", scope: ProgramScope.User));

        Assert.False(vm.IsForeignAdmin);
        var row = Row(vm, "Per-User App");
        Assert.True(row.CanUninstall);
        Assert.Null(row.BlockedReason);
    }

    [Fact]
    public async Task Store_mode_lists_only_store_apps()
    {
        var vm = new ProgramsViewModel(
            new FakeSource(new ProgramSnapshot(User(false), [
                Program("Desktop App"),
                Program("Calculator", kind: ProgramKind.Store, scope: ProgramScope.User),
                Program("VCLibs", kind: ProgramKind.Store, scope: ProgramScope.User, isSystemComponent: true),
            ])),
            new NullIcons(), new RecordingActions(), new FakeDetails(), new FakeShell(), ProgramListMode.StoreOnly);
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(["Calculator"], Names(vm));
        vm.ShowSystemEntries = true;
        Assert.Equal(["Calculator", "VCLibs"], Names(vm));
    }

    [Fact]
    public async Task Load_failure_shows_error_instead_of_crashing()
    {
        var vm = new ProgramsViewModel(new FakeSource(new InvalidOperationException("registry gone")), new NullIcons(),
            new RecordingActions(), new FakeDetails(), new FakeShell(), ProgramListMode.All);

        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.True(vm.HasError);
        Assert.Contains("registry gone", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.False(vm.IsLoading);
        Assert.Empty(vm.Rows);
    }

    [Fact]
    public async Task Action_failure_shows_error_instead_of_crashing()
    {
        var vm = await LoadedViewModel(new RecordingActions(fail: true), User(false), Program("Good Tool"));
        vm.Selected = Row(vm, "Good Tool");

        await vm.UninstallCommand.ExecuteAsync(null);

        Assert.True(vm.HasError);
        Assert.Contains("boom", vm.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bundle_and_chained_msi_reference_each_other()
    {
        var bundle = Program("Dell Update") with { ChainedProductCodes = ["{11111111-1111-1111-1111-111111111111}"] };
        var chained = Program("Dell Update Core", kind: ProgramKind.Msi, isSystemComponent: true) with
        {
            ProductCode = "{11111111-1111-1111-1111-111111111111}",
        };
        var vm = await LoadedViewModel(new RecordingActions(), User(false), bundle, chained);
        vm.ShowSystemEntries = true;

        Assert.Equal("Dell Update", Row(vm, "Dell Update Core").BelongsTo);
        Assert.Equal("Dell Update Core", Row(vm, "Dell Update").ChainedPackages);
    }

    [Fact]
    public async Task Selection_loads_the_registry_values_of_the_selected_row()
    {
        var details = new FakeDetails();
        var vm = await LoadedViewModel(new RecordingActions(), User(false), details, new FakeShell(), Program("Tool"));

        await Select(vm, "Tool");

        Assert.Equal(["Tool"], details.Loaded);
        Assert.Equal([new DetailValue("DisplayName", "REG_SZ", "Tool")], vm.DetailValues);
        Assert.Null(vm.DetailValuesError);

        vm.Selected = null;
        await vm.DetailsLoading;
        Assert.Empty(vm.DetailValues);
    }

    [Fact]
    public async Task Fast_reselection_shows_the_values_of_the_last_selected_row()
    {
        var details = new FakeDetails();
        var gateA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        details.Gates["A"] = gateA;
        var vm = await LoadedViewModel(new RecordingActions(), User(false), details, new FakeShell(), Program("A"), Program("B"));

        vm.Selected = Row(vm, "A");
        var loadA = vm.DetailsLoading;
        await Select(vm, "B");
        Assert.Equal([new DetailValue("DisplayName", "REG_SZ", "B")], vm.DetailValues);

        gateA.SetResult(); // A's slow read finishes after B's
        await loadA;

        Assert.Equal(["B", "A"], details.Loaded);
        Assert.Equal([new DetailValue("DisplayName", "REG_SZ", "B")], vm.DetailValues);
    }

    [Fact]
    public async Task Search_keystrokes_do_not_reload_the_details_of_a_still_visible_selection()
    {
        var details = new FakeDetails();
        var vm = await LoadedViewModel(new RecordingActions(), User(false), details, new FakeShell(),
            Program("Firefox", "Mozilla"), Program("Zoom", "Zoom Video"));
        // Like the DataGrid's TwoWay SelectedItem binding: clearing the items clears the selection.
        vm.Rows.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                vm.Selected = null;
        };
        await Select(vm, "Firefox");

        vm.SearchText = "fire";
        await vm.DetailsLoading;
        vm.SearchText = "firef";
        await vm.DetailsLoading;

        Assert.Equal(["Firefox"], details.Loaded);
        Assert.Same(Row(vm, "Firefox"), vm.Selected);
        Assert.Equal([new DetailValue("DisplayName", "REG_SZ", "Firefox")], vm.DetailValues);

        vm.SearchText = "zoom"; // selection filtered out: details cleared
        await vm.DetailsLoading;
        Assert.Null(vm.Selected);
        Assert.Empty(vm.DetailValues);
    }

    [Fact]
    public async Task Unreadable_registry_values_show_an_error_line()
    {
        var details = new FakeDetails { Error = new UnauthorizedAccessException("denied") };
        var vm = await LoadedViewModel(new RecordingActions(), User(false), details, new FakeShell(), Program("Tool"));

        await Select(vm, "Tool");

        Assert.Empty(vm.DetailValues);
        Assert.Contains("denied", vm.DetailValuesError, StringComparison.Ordinal);
        Assert.False(vm.HasError); // detail problem, not a list error
    }

    [Fact]
    public async Task Store_rows_show_package_fields_instead_of_registry_values()
    {
        var details = new FakeDetails();
        var store = Program("Calculator", kind: ProgramKind.Store, scope: ProgramScope.User) with
        {
            RegistryKeyPath = "",
            PackageFullName = "Microsoft.WindowsCalculator_11.0.0.0_x64__8wekyb3d8bbwe",
            PackageFamilyName = "Microsoft.WindowsCalculator_8wekyb3d8bbwe",
            InstallLocation = @"C:\Program Files\WindowsApps\Calc",
        };
        var vm = await LoadedViewModel(new RecordingActions(), User(false), details, new FakeShell(), store);

        await Select(vm, "Calculator");

        Assert.Empty(details.Loaded);
        var data = vm.DetailValues.Select(v => v.Data).ToList();
        Assert.Contains("Microsoft.WindowsCalculator_11.0.0.0_x64__8wekyb3d8bbwe", data);
        Assert.Contains("Microsoft.WindowsCalculator_8wekyb3d8bbwe", data);
        Assert.Contains(@"C:\Program Files\WindowsApps\Calc", data);
        Assert.False(vm.OpenRegistryCommand.CanExecute(null));
    }

    [Fact]
    public async Task Open_folder_only_for_a_resolved_local_folder()
    {
        var shell = new FakeShell();
        shell.Folders.Add(@"C:\Apps\Tool");
        var vm = await LoadedViewModel(new RecordingActions(), User(false), new FakeDetails(), shell,
            Program("Tool") with { InstallLocation = @"C:\Apps\Tool" },
            Program("Remote Tool") with { InstallLocation = @"\\server\share\Tool" },
            Program("No Folder"));

        Assert.False(vm.OpenFolderCommand.CanExecute(null));

        await Select(vm, "Remote Tool");
        Assert.Null(vm.OpenableFolder);
        Assert.False(vm.OpenFolderCommand.CanExecute(null));

        await Select(vm, "No Folder");
        Assert.False(vm.OpenFolderCommand.CanExecute(null));

        await Select(vm, "Tool");
        Assert.Equal(@"C:\Apps\Tool", vm.OpenableFolder);
        Assert.True(vm.OpenFolderCommand.CanExecute(null));
        await vm.OpenFolderCommand.ExecuteAsync(null);

        Assert.Equal([@"folder:C:\Apps\Tool"], shell.Calls);
    }

    [Fact]
    public async Task Open_registry_passes_the_regedit_location_of_the_uninstall_key()
    {
        var shell = new FakeShell();
        var vm = await LoadedViewModel(new RecordingActions(), User(false), new FakeDetails(), shell,
            Program("Tool32") with { Arch = RegArch.X86 },
            Program("UserTool", scope: ProgramScope.User) with
            {
                RegistryKeyPath = @"HKU\S-1-5-21-1000-2000-3000-1001\Software\Microsoft\Windows\CurrentVersion\Uninstall\UserTool",
            });

        Assert.False(vm.OpenRegistryCommand.CanExecute(null));

        await Select(vm, "Tool32");
        Assert.True(vm.OpenRegistryCommand.CanExecute(null));
        await vm.OpenRegistryCommand.ExecuteAsync(null);

        await Select(vm, "UserTool");
        await vm.OpenRegistryCommand.ExecuteAsync(null);

        Assert.Equal(
        [
            @"regedit:Computer\HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Tool32",
            @"regedit:Computer\HKEY_USERS\S-1-5-21-1000-2000-3000-1001\Software\Microsoft\Windows\CurrentVersion\Uninstall\UserTool",
        ], shell.Calls);
    }

    private static Task<ProgramsViewModel> LoadedViewModel(params InstalledProgram[] programs) =>
        LoadedViewModel(new RecordingActions(), User(foreign: false), programs);

    private static Task<ProgramsViewModel> LoadedViewModel(
        RecordingActions actions, SessionUser user, params InstalledProgram[] programs) =>
        LoadedViewModel(actions, user, new FakeDetails(), new FakeShell(), programs);

    private static async Task<ProgramsViewModel> LoadedViewModel(
        RecordingActions actions, SessionUser user, FakeDetails details, FakeShell shell, params InstalledProgram[] programs)
    {
        var vm = new ProgramsViewModel(new FakeSource(new ProgramSnapshot(user, programs)), new NullIcons(), actions,
            details, shell, ProgramListMode.All);
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.False(vm.HasError, vm.ErrorMessage);
        return vm;
    }

    private static async Task Select(ProgramsViewModel vm, string name)
    {
        vm.Selected = Row(vm, name);
        await vm.DetailsLoading;
    }

    private sealed class FakeDetails : IProgramDetailsSource
    {
        public Exception? Error { get; init; }

        /// <summary>Loads of these programs block until the gate is released.</summary>
        public Dictionary<string, TaskCompletionSource> Gates { get; } = [];

        public List<string> Loaded { get; } = [];

        public IReadOnlyList<DetailValue> Load(InstalledProgram program)
        {
            if (Error is not null)
                throw Error;
            if (Gates.TryGetValue(program.DisplayName, out var gate))
                gate.Task.Wait(); // runs on the thread pool (Task.Run in the view model)
            lock (Loaded)
                Loaded.Add(program.DisplayName);
            return [new DetailValue("DisplayName", "REG_SZ", program.DisplayName)];
        }
    }

    /// <summary>Openable = exactly the folders in <see cref="Folders"/>; records every launch.</summary>
    private sealed class FakeShell : IShellLauncher
    {
        public HashSet<string> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Calls { get; } = [];

        public string? ResolveOpenableFolder(string? installLocation) =>
            installLocation is not null && Folders.Contains(installLocation) ? installLocation : null;

        public void OpenFolder(string folder) => Calls.Add($"folder:{folder}");

        public void OpenRegistryKey(string regeditKeyPath) => Calls.Add($"regedit:{regeditKeyPath}");
    }

    private static string[] Names(ProgramsViewModel vm) => vm.Rows.Select(r => r.Name).ToArray();

    private static ProgramRow Row(ProgramsViewModel vm, string name) => vm.Rows.Single(r => r.Name == name);

    private static SessionUser User(bool foreign) =>
        new("S-1-5-21-1000-2000-3000-1001", SessionAccount, @"C:\Users\anna", foreign);

    private static InstalledProgram Program(
        string name, string? publisher = "Publisher", ProgramKind kind = ProgramKind.Exe,
        ProgramScope scope = ProgramScope.Machine, bool isSystemComponent = false, bool hasParent = false,
        bool isBroken = false) =>
        new(Id: $"{kind}|{name}", DisplayName: name, Publisher: publisher, Version: "1.0", Kind: kind, Scope: scope,
            Arch: RegArch.X64, InstallLocation: null, UninstallString: null, QuietUninstallString: null,
            DisplayIcon: null, EstimatedSizeKb: null, InstallDate: null, ProductCode: null,
            RegistryKeyPath: $@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{name}",
            IsSystemComponent: isSystemComponent, HasParent: hasParent, BundleProviderKey: null,
            PackageFullName: null, PackageFamilyName: null)
        {
            IsBroken = isBroken,
        };

    private sealed class FakeSource : IProgramSource
    {
        private readonly ProgramSnapshot? _snapshot;
        private readonly Exception? _error;

        public FakeSource(ProgramSnapshot snapshot) => _snapshot = snapshot;

        public FakeSource(Exception error) => _error = error;

        public Task<ProgramSnapshot> LoadAsync() =>
            _error is null ? Task.FromResult(_snapshot!) : Task.FromException<ProgramSnapshot>(_error);
    }

    private sealed class NullIcons : IIconProvider
    {
        public ImageSource? Load(string? displayIcon) => null;
    }

    private sealed class RecordingActions(bool fail = false, string? unavailableReason = null) : IProgramActions
    {
        public List<string> Calls { get; } = [];

        public string? UnavailableReason { get; } = unavailableReason;

        public Task<bool> UninstallAsync(ProgramRow row) => Record("uninstall", row);

        public Task<bool> ForceRemoveAsync(ProgramRow row) => Record("force", row);

        private Task<bool> Record(string action, ProgramRow row)
        {
            if (fail)
                return Task.FromException<bool>(new InvalidOperationException("boom"));
            Calls.Add($"{action}:{row.Name}");
            return Task.FromResult(false);
        }
    }
}
