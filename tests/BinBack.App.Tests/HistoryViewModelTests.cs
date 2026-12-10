using BinBack.App.Services;
using BinBack.App.ViewModels;
using BinBack.Core.Backup;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using static BinBack.App.Tests.FlowData;

namespace BinBack.App.Tests;

public class HistoryViewModelTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private readonly FakeBackupHistory _history = new() { Now = Now };
    private readonly FakeDialogs _dialogs = new();
    private readonly Log _log = new();

    private HistoryViewModel Vm(AppStatus? status = null) => new(status ?? new AppStatus(), _history, _dialogs, _log.Instance);

    private static BackupItem FileItem(string path, params long[] sizes) => new()
    {
        Kind = LeftoverKind.Directory,
        Path = path,
        ReasonKey = "scan.test",
        BackedUp = true,
        Files = [new BackupFileEntry { Path = path, IsDirectory = true, BackedUp = true },
            .. sizes.Select((s, i) => new BackupFileEntry { Path = $@"{path}\f{i}", Length = s, BackedUp = true })],
    };

    private static BackupItem RegItem(string path) =>
        new() { Kind = LeftoverKind.RegistryKey, Path = path, ReasonKey = "scan.test", BackedUp = true };

    [Fact]
    public async Task Lists_backups_newest_first()
    {
        _history.Sets.Add(FakeBackupHistory.Set("Middle", Now.AddDays(-3), RegItem(@"HKLM\SOFTWARE\Middle")));
        _history.Sets.Add(FakeBackupHistory.Set("Oldest", Now.AddDays(-40)));
        _history.Sets.Add(FakeBackupHistory.Set("Newest", Now.AddHours(-1),
            FileItem(@"C:\Program Files\Newest", 2048, 1024), RegItem(@"HKLM\SOFTWARE\Newest")));
        var vm = Vm();

        await vm.LoadAsync();

        Assert.Equal(["Newest", "Middle", "Oldest"], vm.Backups.Select(b => b.ProgramName));
        var newest = vm.Backups[0];
        Assert.Equal(2, newest.ItemCount);
        Assert.Equal(3072, newest.SizeBytes);
        Assert.Equal("3 KB", newest.SizeText);
        Assert.Null(vm.Backups[1].SizeBytes); // registry only: size unknown
        Assert.Equal(Now.AddHours(-1).ToLocalTime(), newest.CreatedLocal);
        Assert.False(vm.IsEmpty);
        Assert.Null(vm.ErrorText);
    }

    [Fact]
    public async Task Load_error_is_shown_not_thrown()
    {
        _history.ListError = new UnsafeBackupFolderException(@"C:\ProgramData\BinBack\Backups", "fake");
        var vm = Vm();

        await vm.LoadAsync();

        Assert.Empty(vm.Backups);
        Assert.Contains("fake", vm.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Undo_reports_conflicts()
    {
        var set = FakeBackupHistory.Set("Tool", Now.AddDays(-1), FileItem(@"C:\Program Files\Tool", 10));
        _history.Sets.Add(set);
        _history.Report = new RestoreReport(
            [@"C:\Program Files\Tool"],
            [@"C:\Program Files\Tool\tool.exe", @"HKLM\SOFTWARE\Tool [Path]"],
            [@"\Tool\Update: task could not be registered"]);
        var vm = Vm();
        await vm.LoadAsync();

        await vm.UndoCommand.ExecuteAsync(vm.Backups[0]);

        Assert.Equal([DialogKind.ConfirmUndo, DialogKind.UndoReport], _dialogs.Shown);
        Assert.Equal([set], _history.Restored);
        var report = _dialogs.Messages.Single().Message;
        Assert.Contains(@"C:\Program Files\Tool\tool.exe", report, StringComparison.Ordinal);
        Assert.Contains(@"HKLM\SOFTWARE\Tool [Path]", report, StringComparison.Ordinal);
        Assert.Contains(@"\Tool\Update: task could not be registered", report, StringComparison.Ordinal);
        Assert.Contains(@"C:\Program Files\Tool", report, StringComparison.Ordinal);
        Assert.Contains("Rückgängig", _log.Text, StringComparison.Ordinal);
        Assert.Contains(@"Konflikt: C:\Program Files\Tool\tool.exe", _log.Text, StringComparison.Ordinal);
        Assert.Single(_dialogs.Busy);
        Assert.True(_dialogs.Busy[0].Disposed);
    }

    [Fact]
    public async Task Undo_needs_confirmation()
    {
        _history.Sets.Add(FakeBackupHistory.Set("Tool", Now.AddDays(-1)));
        _dialogs.Answer = _ => new DialogAnswer(false);
        var vm = Vm();
        await vm.LoadAsync();

        await vm.UndoCommand.ExecuteAsync(vm.Backups[0]);

        Assert.Empty(_history.Restored);
        Assert.Equal([DialogKind.ConfirmUndo], _dialogs.Shown);
    }

    [Fact]
    public async Task Undo_failure_is_reported()
    {
        _history.Sets.Add(FakeBackupHistory.Set("Tool", Now.AddDays(-1)));
        _history.RestoreError = new UnsafeBackupFolderException(@"C:\x", "manifest missing or not trusted");
        var vm = Vm();
        await vm.LoadAsync();

        await vm.UndoCommand.ExecuteAsync(vm.Backups[0]);

        Assert.Equal(DialogKind.Error, _dialogs.Messages.Single().Kind);
        Assert.Contains("manifest missing or not trusted", _dialogs.Messages.Single().Message, StringComparison.Ordinal);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Undo_and_cleanup_are_disabled_without_a_safe_backup_folder()
    {
        _history.Sets.Add(FakeBackupHistory.Set("Tool", Now.AddDays(-40)));
        var vm = Vm(new AppStatus { BackupAvailable = false, BackupProblem = "owner wrong" });
        await vm.LoadAsync();
        var row = new BackupRow(_history.Sets[0]);

        Assert.False(vm.UndoCommand.CanExecute(row));
        Assert.False(vm.DeleteOldCommand.CanExecute(null));
        await vm.UndoCommand.ExecuteAsync(row);
        await vm.DeleteOldCommand.ExecuteAsync(null);
        await vm.OfferCleanupAtStartupAsync();

        Assert.Empty(_history.Restored);
        Assert.Empty(_history.Deleted);
        Assert.Empty(_history.OlderThanCalls);
        Assert.All(_dialogs.Shown, k => Assert.Equal(DialogKind.ActionsUnavailable, k));
        Assert.Contains("owner wrong", vm.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Offers_cleanup_for_backups_older_than_30_days()
    {
        var old = FakeBackupHistory.Set("OldTool", Now.AddDays(-45));
        var recent = FakeBackupHistory.Set("RecentTool", Now.AddDays(-10));
        _history.Sets.AddRange([old, recent]);
        var vm = Vm();
        await vm.LoadAsync();

        await vm.DeleteOldCommand.ExecuteAsync(null);

        Assert.Equal([TimeSpan.FromDays(30)], _history.OlderThanCalls);
        var confirm = _dialogs.Confirmations.Single();
        Assert.Equal(DialogKind.ConfirmDeleteBackups, confirm.Kind);
        Assert.Contains("OldTool", confirm.Message, StringComparison.Ordinal);
        Assert.Contains(old.Folder, confirm.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("RecentTool", confirm.Message, StringComparison.Ordinal);
        Assert.Equal([old], _history.Deleted);
        Assert.Equal(DialogKind.DeleteBackupsReport, _dialogs.Messages.Single().Kind);
        Assert.Equal(["RecentTool"], vm.Backups.Select(b => b.ProgramName));
        Assert.Contains("Sicherung gelöscht", _log.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Undo_is_rejected_while_the_cleanup_runs()
    {
        var old = FakeBackupHistory.Set("OldTool", Now.AddDays(-45));
        var recent = FakeBackupHistory.Set("RecentTool", Now.AddDays(-1));
        _history.Sets.AddRange([old, recent]);
        var vm = Vm();
        await vm.LoadAsync();
        var recentRow = vm.Backups.Single(b => b.ProgramName == "RecentTool");
        _history.DeleteGate = new TaskCompletionSource();

        var cleanup = vm.DeleteOldCommand.ExecuteAsync(null);
        Assert.True(vm.IsBusy);
        Assert.False(vm.UndoCommand.CanExecute(recentRow));
        await vm.UndoCommand.ExecuteAsync(recentRow); // even if invoked anyway

        _history.DeleteGate.SetResult();
        await cleanup;

        Assert.Empty(_history.Restored);
        Assert.DoesNotContain(DialogKind.ConfirmUndo, _dialogs.Shown);
        Assert.False(vm.IsBusy);
        Assert.True(vm.UndoCommand.CanExecute(recentRow));
    }

    [Fact]
    public async Task List_is_reloaded_after_a_declined_or_empty_cleanup()
    {
        var vm = Vm();
        await vm.LoadAsync();
        _history.Sets.Add(FakeBackupHistory.Set("NewTool", Now.AddDays(-1)));

        await vm.DeleteOldCommand.ExecuteAsync(null);

        Assert.Equal(["NewTool"], vm.Backups.Select(b => b.ProgramName));
    }

    [Fact]
    public async Task Declined_cleanup_deletes_nothing()
    {
        _history.Sets.Add(FakeBackupHistory.Set("OldTool", Now.AddDays(-45)));
        _dialogs.Answer = _ => new DialogAnswer(false);

        await Vm().DeleteOldCommand.ExecuteAsync(null);

        Assert.Empty(_history.Deleted);
        Assert.Equal([DialogKind.ConfirmDeleteBackups], _dialogs.Shown);
    }

    [Fact]
    public async Task Cleanup_reports_what_was_kept()
    {
        var old = FakeBackupHistory.Set("OldTool", Now.AddDays(-45));
        _history.Sets.Add(old);
        _history.KeepOnDelete[old.Folder] = $@"{old.Folder}\notes.txt: unexpected file";

        await Vm().DeleteOldCommand.ExecuteAsync(null);

        Assert.Contains($@"{old.Folder}\notes.txt: unexpected file", _dialogs.Messages.Single().Message, StringComparison.Ordinal);
        Assert.Contains("notes.txt", _log.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Startup_offer_is_silent_without_old_backups_and_the_command_says_so()
    {
        _history.Sets.Add(FakeBackupHistory.Set("RecentTool", Now.AddDays(-10)));
        var vm = Vm();

        await vm.OfferCleanupAtStartupAsync();
        Assert.Empty(_dialogs.Shown);

        await vm.DeleteOldCommand.ExecuteAsync(null);
        Assert.Equal([DialogKind.NoOldBackups], _dialogs.Shown);
        Assert.Empty(_history.Deleted);
    }

    [Fact]
    public async Task Startup_offer_asks_for_old_backups()
    {
        _history.Sets.Add(FakeBackupHistory.Set("OldTool", Now.AddDays(-31)));

        await Vm().OfferCleanupAtStartupAsync();

        Assert.Equal([DialogKind.ConfirmDeleteBackups, DialogKind.DeleteBackupsReport], _dialogs.Shown);
        Assert.Single(_history.Deleted);
    }
}
