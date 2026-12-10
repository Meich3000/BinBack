using BinBack.App.Services;
using BinBack.App.ViewModels;
using BinBack.Core.Settings;

namespace BinBack.App.Tests;

public class SettingsViewModelTests
{
    private const string Backups = @"C:\ProgramData\BinBack\Backups";
    private const string Logs = @"C:\ProgramData\BinBack\Logs";

    private readonly FakeSettingsStore _store = new();
    private readonly FakeDialogs _dialogs = new();
    private readonly FlowData.Log _log = new();

    private SettingsViewModel Vm(IDialogService? dialogs = null) => new(_store, dialogs ?? _dialogs, _log.Instance, Backups, Logs);

    [Fact]
    public async Task Failing_message_dialog_is_logged_and_the_toggle_still_reverts()
    {
        var vm = Vm(new ThrowingDialogs());
        await vm.LoadAsync();
        _store.FailSave = true;

        vm.SilentByDefault = true;
        await vm.PendingSave; // does not fault

        Assert.False(vm.SilentByDefault);
        Assert.Contains("Meldung nicht anzeigbar", _log.Text, StringComparison.Ordinal);
    }

    private sealed class ThrowingDialogs : IDialogService
    {
        public Task<DialogAnswer> ConfirmAsync(DialogRequest request) => throw new InvalidOperationException("no host");

        public Task ShowMessageAsync(DialogKind kind, string title, string message) =>
            Task.FromException(new InvalidOperationException("no host"));

        public Task<IReadOnlyList<int>> SelectAsync(DialogRequest request, IReadOnlyList<SelectableOption> options) =>
            throw new InvalidOperationException("no host");

        public IBusyIndicator ShowBusy(string title, string message, string? stopText = null, Action? onStop = null) =>
            throw new InvalidOperationException("no host");
    }

    [Fact]
    public async Task Shows_stored_settings_and_folders()
    {
        _store.Stored = new AppSettings { SilentByDefault = true };
        var vm = Vm();

        await vm.LoadAsync();

        Assert.False(vm.CreateRestorePoint);
        Assert.True(vm.SilentByDefault);
        Assert.Equal(Backups, vm.BackupFolder);
        Assert.Equal(Logs, vm.LogFolder);
        Assert.False(string.IsNullOrWhiteSpace(vm.Version));
        Assert.Empty(_store.Saves); // loading does not write
    }

    [Fact]
    public async Task Toggling_saves_the_settings()
    {
        var vm = Vm();
        await vm.LoadAsync();

        vm.CreateRestorePoint = true;
        await vm.PendingSave;
        vm.SilentByDefault = true;
        await vm.PendingSave;

        Assert.Equal(new AppSettings { CreateRestorePoint = true, SilentByDefault = true }, _store.Stored);
        Assert.Equal(2, _store.Saves.Count);
        Assert.Empty(_dialogs.Shown);
    }

    [Fact]
    public async Task Failed_save_is_reported_and_the_toggle_shows_the_stored_value_again()
    {
        var vm = Vm();
        await vm.LoadAsync();
        _store.FailSave = true;

        vm.CreateRestorePoint = true;
        await vm.PendingSave;

        Assert.False(vm.CreateRestorePoint);
        Assert.Equal([DialogKind.SettingsSaveFailed], _dialogs.Shown);
        Assert.Single(_store.Saves); // reverting does not save again
    }

    [Fact]
    public async Task Uninstall_flow_reads_the_stored_settings()
    {
        var settings = new StoredUninstallSettings(_store);
        Assert.Equal(AppSettings.Default, await settings.LoadAsync());

        _store.Stored = new AppSettings { CreateRestorePoint = true, SilentByDefault = true };

        Assert.Equal(_store.Stored, await settings.LoadAsync());
    }
}
