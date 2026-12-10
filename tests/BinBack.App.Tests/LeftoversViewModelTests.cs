using System.IO;
using BinBack.App.Resources;
using BinBack.App.Services;
using BinBack.App.ViewModels;
using BinBack.Core.Backup;
using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Scan;
using static BinBack.App.Tests.FlowData;

namespace BinBack.App.Tests;

public class LeftoversViewModelTests
{
    private const long OneGb = 1024L * 1024 * 1024;

    private readonly FakeBackup _backup = new();
    private readonly FakeRemoval _removal = new();
    private readonly FakeDialogs _dialogs = new();
    private readonly FakeNavigator _navigator = new();
    private readonly Log _log = new();

    private LeftoversViewModel Vm() => new(_backup, _removal, _dialogs, _navigator, _log.Instance);

    private static LeftoverReviewRequest Request(params Leftover[] items) => new("Tool", items, User(), false);

    private static LeftoverRow Row(LeftoversViewModel vm, string path) => vm.Rows.Single(r => r.Item.Path == path);

    [Fact]
    public void Leftovers_preselect_safe_and_likely_not_unsafe()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(
            Item(@"C:\Program Files\Tool", Confidence.Safe),
            Item(@"C:\ProgramData\Tool", Confidence.Likely),
            Item(@"C:\ProgramData\Contoso", Confidence.Unsafe, reason: ScanReasonKeys.PublisherOnly)));

        Assert.True(Row(vm, @"C:\Program Files\Tool").IsSelected);
        Assert.True(Row(vm, @"C:\ProgramData\Tool").IsSelected);
        var unsafeRow = Row(vm, @"C:\ProgramData\Contoso");
        Assert.False(unsafeRow.IsSelected);
        Assert.True(unsafeRow.IsSelectable); // may be chosen manually
        unsafeRow.IsSelected = true;
        Assert.True(unsafeRow.IsSelected);
        Assert.Equal(["leftovers"], _navigator.Calls);
    }

    [Fact]
    public void Protected_and_info_items_not_selectable()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(
            Item(@"C:\Program Files\Tool\locked.dll", Confidence.Safe, LeftoverKind.File, locked: true),
            Item(@"C:\Program Files\Common Files", Confidence.Safe, isProtected: true),
            new Leftover(LeftoverKind.InfoOnly, @"HKLM\SYSTEM\CurrentControlSet\Services\tooldrv", null, Confidence.Unsafe,
                ScanReasonKeys.ServiceDriverInfo)));

        foreach (var row in vm.Rows)
        {
            Assert.False(row.IsSelectable);
            Assert.False(row.IsSelected);
            row.IsSelected = true;
            Assert.False(row.IsSelected);
        }
        Assert.Equal(Strings.Leftover_Locked, Row(vm, @"C:\Program Files\Tool\locked.dll").StateText);
        Assert.Equal(Strings.Leftover_Protected, Row(vm, @"C:\Program Files\Common Files").StateText);
        Assert.False(vm.DeleteSelectedCommand.CanExecute(null));

        vm.SelectAllSafeCommand.Execute(null);
        Assert.All(vm.Rows, r => Assert.False(r.IsSelected));
    }

    [Fact]
    public void Findings_grouped_with_reason_texts()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(
            new Leftover(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Contoso\Tool", null, Confidence.Safe,
                ScanReasonKeys.PublisherProductKey),
            new Leftover(LeftoverKind.MsiRegistration, @"HKLM\SOFTWARE\Classes\Installer\Products\1", null, Confidence.Safe,
                MsiReasonKeys.Product),
            Item(@"C:\Program Files\Tool"),
            new Leftover(LeftoverKind.Service, @"HKLM\SYSTEM\CurrentControlSet\Services\ToolSvc", null, Confidence.Safe,
                ScanReasonKeys.Service),
            new Leftover(LeftoverKind.ScheduledTask, @"\Tool Update", null, Confidence.Safe, ScanReasonKeys.Task),
            new Leftover(LeftoverKind.Shortcut, @"C:\Users\anna\Desktop\Tool.lnk", null, Confidence.Safe,
                ScanReasonKeys.Shortcut),
            new Leftover(LeftoverKind.InfoOnly, "PATH", null, Confidence.Unsafe, ScanReasonKeys.InfoPath)));

        Assert.Equal(
            [Strings.LeftoverGroup_Registry, Strings.LeftoverGroup_Files, Strings.LeftoverGroup_ServicesTasks,
                Strings.LeftoverGroup_Shortcuts, Strings.LeftoverGroup_InfoOnly],
            vm.Groups.Select(g => g.Title));
        Assert.Equal(2, vm.Groups[0].Rows.Count);
        Assert.Equal(2, vm.Groups[2].Rows.Count);
        Assert.Equal(Strings.Reason_scan_inInstallFolder, Row(vm, @"C:\Program Files\Tool").ReasonText);
    }

    [Fact]
    public void Select_all_safe_selects_safe_rows_only()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(
            Item(@"C:\Program Files\Tool", Confidence.Safe),
            Item(@"C:\ProgramData\Tool", Confidence.Likely),
            Item(@"C:\ProgramData\Contoso", Confidence.Unsafe)));
        foreach (var row in vm.Rows)
            row.IsSelected = false;

        vm.SelectAllSafeCommand.Execute(null);

        Assert.True(Row(vm, @"C:\Program Files\Tool").IsSelected);
        Assert.False(Row(vm, @"C:\ProgramData\Tool").IsSelected);
        Assert.False(Row(vm, @"C:\ProgramData\Contoso").IsSelected);
    }

    [Fact]
    public async Task Delete_backs_up_then_removes_selected_and_shows_results()
    {
        var vm = Vm();
        var review = vm.ReviewAsync(Request(
            Item(@"C:\Program Files\Tool", Confidence.Safe),
            Item(@"C:\ProgramData\Tool", Confidence.Likely),
            Item(@"C:\ProgramData\Contoso", Confidence.Unsafe)));
        _removal.PendingReboot.Add(@"C:\ProgramData\Tool");

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.Contains(DialogKind.ConfirmDelete, _dialogs.Shown);
        var created = Assert.Single(_backup.Created);
        Assert.Equal([@"C:\Program Files\Tool", @"C:\ProgramData\Tool"], created.Select(i => i.Path));
        var removal = Assert.Single(_removal.Calls);
        Assert.Same(created, removal.Items);
        Assert.Empty(removal.WithoutBackup);

        Assert.Equal(LeftoverStage.Done, vm.Stage);
        Assert.Equal(Strings.Result_Removed, Row(vm, @"C:\Program Files\Tool").ResultText);
        Assert.Equal(Strings.Result_PendingReboot, Row(vm, @"C:\ProgramData\Tool").ResultText);
        Assert.Null(Row(vm, @"C:\ProgramData\Contoso").ResultText);
        Assert.True(vm.RebootRequired);
        Assert.Contains(@"C:\ProgramData\BinBack\Backups\20261210-120000_Tool", _log.Text, StringComparison.Ordinal);
        Assert.Contains(@"C:\ProgramData\Tool", _log.Text, StringComparison.Ordinal);

        Assert.False(review.IsCompleted);
        vm.FinishCommand.Execute(null);
        await review;
        Assert.Equal(["leftovers", "return"], _navigator.Calls);
    }

    [Fact]
    public async Task Removal_errors_are_shown_per_item()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(Item(@"C:\Program Files\Tool")));
        _removal.Errors[@"C:\Program Files\Tool"] = LeftoverRemover.ProtectedMessage;

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        var row = Row(vm, @"C:\Program Files\Tool");
        Assert.True(row.HasError);
        Assert.Contains(LeftoverRemover.ProtectedMessage, row.ResultText, StringComparison.Ordinal);
        Assert.False(vm.RebootRequired);
    }

    [Fact]
    public async Task Uninstall_reboot_requirement_is_shown_with_results()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(Item(@"C:\Program Files\Tool")) with { RebootRequired = true });

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.True(vm.RebootRequired);
    }

    [Fact]
    public async Task Over_2GB_backup_requires_confirmation()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(Item(@"C:\Program Files\Tool")));
        _backup.Estimate = BackupEstimate.Evaluate(3 * OneGb, 500 * OneGb);
        _dialogs.Answer = r => new DialogAnswer(r.Kind != DialogKind.LargeBackup);

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.Contains(DialogKind.LargeBackup, _dialogs.Shown);
        Assert.Empty(_backup.Created);
        Assert.Empty(_removal.Calls);
        Assert.Equal(LeftoverStage.Review, vm.Stage);

        _dialogs.Answer = _ => new DialogAnswer(true);
        await vm.DeleteSelectedCommand.ExecuteAsync(null);
        Assert.Single(_backup.Created);
        Assert.Single(_removal.Calls);
    }

    [Fact]
    public async Task Small_backup_needs_no_size_confirmation()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(Item(@"C:\Program Files\Tool")));
        _backup.Estimate = BackupEstimate.Evaluate(OneGb, 500 * OneGb);

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.DoesNotContain(DialogKind.LargeBackup, _dialogs.Shown);
        Assert.Single(_removal.Calls);
    }

    [Fact]
    public async Task Items_without_backup_need_extra_confirmation()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(
            Item(@"C:\Program Files\Tool"),
            Item(@"C:\Program Files\Tool\locked.dll", kind: LeftoverKind.File)));
        _backup.NotBackedUp[@"C:\Program Files\Tool\locked.dll"] = BackupFailureReasons.Locked;
        _dialogs.Answer = r => new DialogAnswer(r.Kind != DialogKind.WithoutBackup);

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        var question = _dialogs.Confirmations.Single(c => c.Kind == DialogKind.WithoutBackup);
        Assert.Contains(@"C:\Program Files\Tool\locked.dll", question.Message, StringComparison.Ordinal);
        Assert.Contains(Strings.Reason_backup_locked, question.Message, StringComparison.Ordinal);
        Assert.Empty(_removal.Calls.Single().WithoutBackup); // declined: not confirmed

        _dialogs.Answer = _ => new DialogAnswer(true);
        var second = Vm();
        _ = second.ReviewAsync(Request(
            Item(@"C:\Program Files\Tool"),
            Item(@"C:\Program Files\Tool\locked.dll", kind: LeftoverKind.File)));
        await second.DeleteSelectedCommand.ExecuteAsync(null);
        var confirmed = _removal.Calls[1].WithoutBackup;
        Assert.Equal([@"C:\Program Files\Tool\locked.dll"], confirmed.Select(i => i.Path));
    }

    [Fact]
    public async Task Folder_with_vanished_and_locked_files_needs_confirmation()
    {
        const string folder = @"C:\Program Files\Tool";
        var vm = Vm();
        _ = vm.ReviewAsync(Request(Item(folder)));
        _backup.NotBackedUp[folder] = BackupFailureReasons.NotFound; // first failure: a file that vanished
        _backup.Files[folder] =
        [
            new BackupFileEntry { Path = folder, IsDirectory = true, BackedUp = true },
            new BackupFileEntry { Path = folder + @"\gone.txt", BackedUp = false, FailureReason = BackupFailureReasons.NotFound },
            new BackupFileEntry { Path = folder + @"\locked.dll", BackedUp = false, FailureReason = BackupFailureReasons.Locked },
        ];

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        var question = _dialogs.Confirmations.Single(c => c.Kind == DialogKind.WithoutBackup);
        Assert.Contains(folder, question.Message, StringComparison.Ordinal);
        Assert.Contains(Strings.Reason_backup_locked, question.Message, StringComparison.Ordinal);
        Assert.Equal([folder], _removal.Calls.Single().WithoutBackup.Select(i => i.Path));
    }

    [Fact]
    public async Task Folder_with_only_vanished_files_needs_no_confirmation()
    {
        const string folder = @"C:\Program Files\Tool";
        var vm = Vm();
        _ = vm.ReviewAsync(Request(Item(folder)));
        _backup.NotBackedUp[folder] = BackupFailureReasons.NotFound;
        _backup.Files[folder] =
        [
            new BackupFileEntry { Path = folder, IsDirectory = true, BackedUp = true },
            new BackupFileEntry { Path = folder + @"\gone.txt", BackedUp = false, FailureReason = BackupFailureReasons.NotFound },
        ];

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.DoesNotContain(DialogKind.WithoutBackup, _dialogs.Shown);
        Assert.Empty(_removal.Calls.Single().WithoutBackup);
    }

    [Fact]
    public async Task Removal_failure_returns_to_review()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(Item(@"C:\Program Files\Tool")));
        _removal.Error = new InvalidOperationException("Fund nicht in der Sicherung");

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.Equal(LeftoverStage.Review, vm.Stage);
        Assert.Null(vm.StatusText);
        Assert.Contains(_dialogs.Messages, m => m.Kind == DialogKind.Error
            && m.Message.Contains("Fund nicht in der Sicherung", StringComparison.Ordinal));
        Assert.True(vm.DeleteSelectedCommand.CanExecute(null));
    }

    [Fact]
    public async Task Estimate_failure_returns_to_review()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(Item(@"C:\Program Files\Tool")));
        _backup.EstimateError = new IOException("Laufwerk fehlt");

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.Equal(LeftoverStage.Review, vm.Stage);
        Assert.Empty(_backup.Created);
        Assert.Contains(_dialogs.Messages, m => m.Kind == DialogKind.Error);
    }

    [Fact]
    public async Task Result_display_failure_after_deletion_is_never_reported_as_failed_deletion()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(Item(@"C:\Program Files\Tool")));
        _removal.Results = [null!]; // the deletion ran; showing its result throws

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.Single(_removal.Calls);
        Assert.DoesNotContain(_dialogs.Messages, m => m.Message.Contains(
            Strings.RemoveFailed.Split('{')[0].Trim(), StringComparison.Ordinal));
        Assert.Contains(_dialogs.Messages, m => m.Kind == DialogKind.ResultsUnavailable && m.Message == Strings.ResultsUnavailable);
        Assert.DoesNotContain(_dialogs.Messages, m => m.Kind == DialogKind.Error);
        Assert.Equal(LeftoverStage.Done, vm.Stage); // never back to the review: the items may be gone
        Assert.Equal(Strings.ResultsUnavailable, vm.Summary);
    }

    [Fact]
    public async Task Backup_failure_deletes_nothing()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(Item(@"C:\Program Files\Tool")));
        _backup.CreateError = new UnauthorizedAccessException("kein Zugriff");

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.Empty(_removal.Calls);
        Assert.Contains(_dialogs.Messages, m => m.Kind == DialogKind.Error && m.Message.Contains("kein Zugriff", StringComparison.Ordinal));
        Assert.Equal(LeftoverStage.Review, vm.Stage);
    }

    [Fact]
    public async Task Declined_delete_confirmation_changes_nothing()
    {
        var vm = Vm();
        _ = vm.ReviewAsync(Request(Item(@"C:\Program Files\Tool")));
        _dialogs.Answer = _ => new DialogAnswer(false);

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.Empty(_backup.Created);
        Assert.Empty(_removal.Calls);
    }

    [Fact]
    public async Task Cancel_ends_review_without_deleting()
    {
        var vm = Vm();
        var review = vm.ReviewAsync(Request(Item(@"C:\Program Files\Tool")));
        Assert.True(vm.IsPending);

        vm.CancelCommand.Execute(null);
        await review;

        Assert.False(vm.IsPending);
        Assert.Empty(_backup.Created);
        Assert.Equal(["leftovers", "return"], _navigator.Calls);
    }
}
