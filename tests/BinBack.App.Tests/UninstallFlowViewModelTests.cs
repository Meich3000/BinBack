using BinBack.App.Resources;
using BinBack.App.Services;
using BinBack.App.ViewModels;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Uninstall;
using static BinBack.App.Tests.FlowData;

namespace BinBack.App.Tests;

public class UninstallFlowViewModelTests
{
    private readonly FakeDialogs _dialogs = new();
    private readonly FakeUninstall _uninstall = new();
    private readonly FakeScan _scan = new();
    private readonly FakeReview _review = new();
    private readonly Log _log = new();
    private readonly FakeProgramSource _source = new();

    private UninstallFlowViewModel Flow(AppStatus? status = null, IUninstallSettings? settings = null,
        FakeRestorePoints? restorePoints = null) =>
        new(status ?? new AppStatus(), _source, _uninstall, _scan, restorePoints ?? new FakeRestorePoints(), _dialogs, _review,
            settings ?? new FakeSettings(), _log.Instance);

    private static ProgramSnapshot Snapshot(params InstalledProgram[] programs) => new(User(), programs);

    /// <summary>The list row of <paramref name="program"/>; the flow's fresh list load returns <paramref name="current"/>.</summary>
    private ProgramRow Row(InstalledProgram program, ProgramSnapshot current)
    {
        _source.Snapshot = current;
        return new ProgramRow(program, null);
    }

    [Fact]
    public async Task Removed_asks_for_scan()
    {
        var tool = Program("Tool");
        var flow = Flow();

        var changed = await flow.UninstallAsync(Row(tool, Snapshot(tool)));

        Assert.True(changed);
        Assert.Equal([DialogKind.ConfirmUninstall, DialogKind.AskScan], _dialogs.Shown);
        Assert.Single(_scan.Contexts);
        var request = Assert.Single(_review.Requests);
        Assert.Equal("Tool", request.ProgramName);
        Assert.Same(_scan.Items, request.Items);
        Assert.Contains("Tool", _log.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Declining_scan_ends_without_scan()
    {
        var tool = Program("Tool");
        _dialogs.Answer = r => new DialogAnswer(r.Kind != DialogKind.AskScan);

        await Flow().UninstallAsync(Row(tool, Snapshot(tool)));

        Assert.Empty(_scan.Contexts);
        Assert.Empty(_review.Requests);
    }

    [Fact]
    public async Task Incomplete_offers_force()
    {
        var tool = Program("Tool");
        _uninstall.Result = new UninstallResult(UninstallOutcome.Incomplete, 1, false, "Eintrag noch vorhanden");
        _uninstall.Plan = new ForcedPlan([Item(@"C:\Program Files\Tool")], false, []);

        await Flow().UninstallAsync(Row(tool, Snapshot(tool)));

        Assert.Equal([DialogKind.ConfirmUninstall, DialogKind.AskForce], _dialogs.Shown);
        Assert.Equal(["prepare:Tool", "run:Tool", "forced:Tool"], _uninstall.Calls);
        var request = Assert.Single(_review.Requests);
        Assert.Same(_uninstall.Plan.Items, request.Items);
    }

    [Fact]
    public async Task Incomplete_declined_force_runs_nothing_more()
    {
        var tool = Program("Tool");
        _uninstall.Result = new UninstallResult(UninstallOutcome.Incomplete, 1, false);
        _dialogs.Answer = r => new DialogAnswer(r.Kind != DialogKind.AskForce);

        await Flow().UninstallAsync(Row(tool, Snapshot(tool)));

        Assert.Equal(["prepare:Tool", "run:Tool"], _uninstall.Calls);
        Assert.Empty(_review.Requests);
    }

    [Fact]
    public async Task Cancelled_ends_without_force_offer()
    {
        var tool = Program("Tool", ProgramKind.Msi, productCode: "{11111111-1111-1111-1111-111111111111}");
        _uninstall.Result = new UninstallResult(UninstallOutcome.Cancelled, 1602, false);

        await Flow().UninstallAsync(Row(tool, Snapshot(tool)));

        Assert.DoesNotContain(DialogKind.AskForce, _dialogs.Shown);
        Assert.DoesNotContain(DialogKind.AskScan, _dialogs.Shown);
        Assert.Contains(_dialogs.Messages, m => m.Kind == DialogKind.Cancelled);
        Assert.DoesNotContain(_uninstall.Calls, c => c.StartsWith("forced", StringComparison.Ordinal));
        Assert.Empty(_scan.Contexts);
    }

    [Fact]
    public async Task Per_user_msi_runner_texts_are_shown_in_the_ui_language()
    {
        var tool = Program("Tool", scope: ProgramScope.User);
        _uninstall.Result = new UninstallResult(UninstallOutcome.Blocked, null, false, UninstallRunner.UserMsiNoProductCodeMessage);

        await Flow().UninstallAsync(Row(tool, Snapshot(tool)));

        var message = Assert.Single(_dialogs.Messages);
        Assert.Equal(Strings.UserMsiNoProductCode, message.Message);
        Assert.Equal(Strings.UserMsiDeElevationFailed + " (Shell)",
            UninstallFlowViewModel.Localize(UninstallRunner.UserMsiDeElevationFailedMessage + " (Shell)"));
    }

    [Fact]
    public async Task Blocked_shows_reason()
    {
        var tool = Program("Tool", scope: ProgramScope.User);
        _uninstall.Result = new UninstallResult(UninstallOutcome.Blocked, null, false, UninstallRunner.ForeignAdminMessage);

        await Flow().UninstallAsync(Row(tool, Snapshot(tool)));

        var message = Assert.Single(_dialogs.Messages);
        Assert.Equal(DialogKind.Blocked, message.Kind);
        Assert.Contains(UninstallRunner.ForeignAdminMessage, message.Message, StringComparison.Ordinal);
        Assert.Empty(_scan.Contexts);
    }

    [Fact]
    public async Task Declined_confirmation_runs_nothing()
    {
        var tool = Program("Tool");
        _dialogs.Answer = _ => new DialogAnswer(false);

        var changed = await Flow().UninstallAsync(Row(tool, Snapshot(tool)));

        Assert.False(changed);
        Assert.Empty(_uninstall.Calls);
    }

    [Fact]
    public async Task Confirmation_names_program_and_offers_silent_option()
    {
        var tool = Program("Tool");
        _dialogs.Answer = r => new DialogAnswer(true, OptionChecked: r.Kind == DialogKind.ConfirmUninstall);

        var settings = new FakeSettings(silent: true);
        await Flow(settings: settings).UninstallAsync(Row(tool, Snapshot(tool)));

        Assert.Equal(1, settings.Loads); // once per flow, at its start
        var confirm = _dialogs.Confirmations[0];
        Assert.Equal(DialogKind.ConfirmUninstall, confirm.Kind);
        Assert.Contains("Tool", confirm.Message, StringComparison.Ordinal);
        Assert.Contains("Contoso", confirm.Message, StringComparison.Ordinal);
        Assert.Contains("1.0", confirm.Message, StringComparison.Ordinal);
        Assert.NotNull(confirm.OptionText);
        Assert.True(confirm.OptionDefault);
        Assert.True(_uninstall.RunSilent);
    }

    [Fact]
    public async Task Identifiers_collected_before_uninstall()
    {
        var tool = Program("Tool", ProgramKind.Msi, productCode: "{11111111-1111-1111-1111-111111111111}",
            installLocation: @"C:\Program Files\Tool");
        var other = Program("Other");
        var snapshot = Snapshot(tool, other);
        _uninstall.DuringRun = () => _source.Snapshot = Snapshot(other); // the uninstaller removed the entry

        await Flow().UninstallAsync(Row(tool, snapshot));

        Assert.Equal(1, _source.Loads); // one fresh load before the run, none after
        Assert.Equal(["prepare:Tool", "run:Tool"], _uninstall.Calls); // identifiers first, then the uninstaller
        var context = Assert.Single(_scan.Contexts);
        Assert.Same(_uninstall.Prepared.Single(), context); // the scan uses the snapshot taken before the run
        Assert.Same(tool, context.Program);
        Assert.Equal([other], context.OtherPrograms);
    }

    [Fact]
    public async Task Still_running_uninstaller_needs_confirmation_before_scan()
    {
        var tool = Program("Tool");
        _uninstall.Result = new UninstallResult(UninstallOutcome.Removed, 0, false) { StillRunning = true };
        _dialogs.Answer = r => new DialogAnswer(r.Kind != DialogKind.StillRunning);

        await Flow().UninstallAsync(Row(tool, Snapshot(tool)));

        Assert.Contains(DialogKind.StillRunning, _dialogs.Shown);
        Assert.DoesNotContain(DialogKind.AskScan, _dialogs.Shown);
        Assert.Empty(_scan.Contexts);

        _dialogs.Answer = _ => new DialogAnswer(true);
        await Flow().UninstallAsync(Row(tool, Snapshot(tool)));
        Assert.Single(_scan.Contexts);
    }

    [Fact]
    public async Task Stop_waiting_cancels_the_run_token()
    {
        var tool = Program("Tool");
        _uninstall.RunGate = new TaskCompletionSource();
        var flow = Flow();

        var running = flow.UninstallAsync(Row(tool, Snapshot(tool)));
        var busy = _dialogs.Busy.Single(b => b.StopText is not null);
        Assert.False(_uninstall.RunToken.IsCancellationRequested);
        busy.Stop();
        await running;

        Assert.True(_uninstall.RunToken.IsCancellationRequested);
        Assert.All(_dialogs.Busy, b => Assert.True(b.Disposed));
    }

    [Fact]
    public async Task Writable_uninstaller_needs_confirmation()
    {
        var tool = Program("Tool");
        _uninstall.WritablePath = @"C:\Tools\uninst.exe";
        _dialogs.Answer = r => new DialogAnswer(r.Kind != DialogKind.WritableUninstaller);

        await Flow().UninstallAsync(Row(tool, Snapshot(tool)));

        var warning = _dialogs.Confirmations.Single(c => c.Kind == DialogKind.WritableUninstaller);
        Assert.Contains(@"C:\Tools\uninst.exe", warning.Message, StringComparison.Ordinal);
        Assert.Equal(["prepare:Tool"], _uninstall.Calls); // not run
    }

    [Fact]
    public async Task Backup_unavailable_disables_actions()
    {
        var tool = Program("Tool");
        var flow = Flow(new AppStatus { BackupAvailable = false, BackupProblem = "Ordner unsicher" });

        Assert.NotNull(flow.UnavailableReason);
        Assert.Contains("Ordner unsicher", flow.UnavailableReason, StringComparison.Ordinal);

        Assert.False(await flow.UninstallAsync(Row(tool, Snapshot(tool))));
        Assert.False(await flow.ForceRemoveAsync(Row(tool, Snapshot(tool))));

        Assert.Empty(_uninstall.Calls);
        Assert.All(_dialogs.Shown, k => Assert.Equal(DialogKind.ActionsUnavailable, k));
    }

    [Fact]
    public async Task Restore_point_created_before_run_when_enabled()
    {
        var tool = Program("Tool");
        var restorePoints = new FakeRestorePoints(RestorePointResult.SkippedFrequencyLimit);

        await Flow(settings: new FakeSettings(restorePoint: true), restorePoints: restorePoints)
            .UninstallAsync(Row(tool, Snapshot(tool)));

        Assert.Equal(1, restorePoints.Calls);
        Assert.Contains(_dialogs.Messages, m => m.Kind == DialogKind.RestorePointHint);
        Assert.Contains("run:Tool", _uninstall.Calls);
        Assert.Contains(nameof(RestorePointResult.SkippedFrequencyLimit), _log.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_restore_point_when_the_setting_is_off()
    {
        var tool = Program("Tool");
        var restorePoints = new FakeRestorePoints();

        await Flow(settings: new FakeSettings(restorePoint: false), restorePoints: restorePoints)
            .UninstallAsync(Row(tool, Snapshot(tool)));
        await Flow(settings: new FakeSettings(restorePoint: false), restorePoints: restorePoints)
            .ForceRemoveAsync(Row(tool, Snapshot(tool)));

        Assert.Equal(0, restorePoints.Calls);
        Assert.Contains("run:Tool", _uninstall.Calls);
        Assert.DoesNotContain(_dialogs.Messages, m => m.Kind is DialogKind.RestorePointHint or DialogKind.RestorePointFailed);
    }

    [Fact]
    public async Task Failed_restore_point_lets_user_stop()
    {
        var tool = Program("Tool");
        _dialogs.Answer = r => new DialogAnswer(r.Kind != DialogKind.RestorePointFailed);

        await Flow(settings: new FakeSettings(restorePoint: true), restorePoints: new FakeRestorePoints(RestorePointResult.Failed))
            .UninstallAsync(Row(tool, Snapshot(tool)));

        Assert.DoesNotContain("run:Tool", _uninstall.Calls);
    }

    [Fact]
    public async Task Forced_removal_confirmed_before_prepare()
    {
        var tool = Program("Tool");
        _dialogs.Answer = r => new DialogAnswer(r.Kind != DialogKind.ConfirmForce);

        Assert.False(await Flow().ForceRemoveAsync(Row(tool, Snapshot(tool))));

        Assert.Equal([DialogKind.ConfirmForce], _dialogs.Shown);
        Assert.DoesNotContain(_uninstall.Calls, c => c.StartsWith("forced", StringComparison.Ordinal));

        _dialogs.Answer = _ => new DialogAnswer(true);
        _dialogs.Shown.Clear();
        Assert.True(await Flow().ForceRemoveAsync(Row(tool, Snapshot(tool))));
        Assert.Equal(DialogKind.ConfirmForce, _dialogs.Shown[0]);
        Assert.Contains("forced:Tool", _uninstall.Calls);
    }

    [Fact]
    public async Task Forced_removal_blocked_shows_message()
    {
        var tool = Program("Tool", scope: ProgramScope.User);
        _uninstall.ForcedError = new ForcedRemovalBlockedException("im Fremd-Admin-Fall gesperrt");

        await Flow().ForceRemoveAsync(Row(tool, Snapshot(tool)));

        var message = Assert.Single(_dialogs.Messages);
        Assert.Equal(DialogKind.Blocked, message.Kind);
        Assert.Contains("im Fremd-Admin-Fall gesperrt", message.Message, StringComparison.Ordinal);
        Assert.Empty(_review.Requests);
    }

    [Fact]
    public async Task Forced_report_lists_stopped_processes_and_problems()
    {
        var tool = Program("Tool");
        _uninstall.Plan = new ForcedPlan([Item(@"C:\Program Files\Tool")], false, [])
        {
            StoppedProcesses = [@"C:\Program Files\Tool\tray.exe (PID 42)"],
            Problems = ["Dienst ToolSvc konnte nicht gestoppt werden"],
            RebootRequired = true,
        };

        await Flow().ForceRemoveAsync(Row(tool, Snapshot(tool)));

        var report = Assert.Single(_dialogs.Messages, m => m.Kind == DialogKind.ForcedReport);
        Assert.Contains("tray.exe (PID 42)", report.Message, StringComparison.Ordinal);
        Assert.Contains("ToolSvc", report.Message, StringComparison.Ordinal);
        Assert.True(Assert.Single(_review.Requests).RebootRequired);
    }

    [Fact]
    public async Task Chained_msis_offered_but_not_preselected()
    {
        const string chainedCode = "{22222222-2222-2222-2222-222222222222}";
        var bundle = Program("Suite") with { ChainedProductCodes = [chainedCode] };
        var chained = Program("Suite Core", ProgramKind.Msi, productCode: chainedCode);
        _uninstall.Plan = new ForcedPlan([Item(@"C:\Program Files\Suite")], false, [chainedCode]);

        await Flow().ForceRemoveAsync(Row(bundle, Snapshot(bundle, chained)));

        var offer = Assert.Single(_dialogs.SelectionOffers);
        var option = Assert.Single(offer);
        Assert.Contains("Suite Core", option.Label, StringComparison.Ordinal);
        Assert.False(option.IsSelected);
        Assert.DoesNotContain("forced:Suite Core", _uninstall.Calls); // nothing chosen → nothing removed

        _dialogs.Selection = [0];
        await Flow().ForceRemoveAsync(Row(bundle, Snapshot(bundle, chained)));
        Assert.Contains("forced:Suite Core", _uninstall.Calls);
    }

    [Fact]
    public async Task Per_user_entries_are_never_offered_as_chained_msis_C1()
    {
        const string chainedCode = "{22222222-2222-2222-2222-222222222222}";
        var bundle = Program("Suite") with { ChainedProductCodes = [chainedCode] };
        var spoof = Program("Spotify", ProgramKind.Msi, ProgramScope.User, productCode: chainedCode);
        var chained = Program("Suite Core", ProgramKind.Msi, productCode: chainedCode);
        _uninstall.Plan = new ForcedPlan([Item(@"C:\Program Files\Suite")], false, [chainedCode]);

        await Flow().ForceRemoveAsync(Row(bundle, Snapshot(bundle, spoof, chained)));

        var option = Assert.Single(Assert.Single(_dialogs.SelectionOffers));
        Assert.Contains("Suite Core", option.Label, StringComparison.Ordinal);

        // a per-user bundle gets no chained machine MSIs offered at all
        var userBundle = Program("User Suite", scope: ProgramScope.User) with { ChainedProductCodes = [chainedCode] };
        await Flow().ForceRemoveAsync(Row(userBundle, Snapshot(userBundle, chained)));

        Assert.Single(_dialogs.SelectionOffers);
    }

    [Fact]
    public async Task Fresh_list_protects_program_installed_after_list_load()
    {
        var tool = Program("Tool");
        var listed = Snapshot(tool);
        var newcomer = Program("Installed Meanwhile", installLocation: @"C:\Program Files\Meanwhile");
        var row = Row(tool, listed);
        _source.Snapshot = Snapshot(tool, newcomer); // installed between list load and flow

        await Flow().UninstallAsync(row);

        Assert.Equal(1, _source.Loads);
        var context = Assert.Single(_uninstall.Prepared);
        Assert.Contains(newcomer, context.OtherPrograms);
        Assert.Same(context, Assert.Single(_scan.Contexts));
    }

    [Fact]
    public async Task Program_gone_since_list_load_is_reported_and_list_refreshed()
    {
        var tool = Program("Tool");
        var row = Row(tool, Snapshot(tool));
        _source.Snapshot = Snapshot(Program("Other"));

        Assert.True(await Flow().UninstallAsync(row)); // true = reload the list
        Assert.True(await Flow().ForceRemoveAsync(row));

        Assert.Empty(_uninstall.Calls);
        Assert.Equal(2, _dialogs.Messages.Count(m => m.Kind == DialogKind.NotInstalled));
    }

    [Fact]
    public async Task Incomplete_while_uninstaller_still_running_waits_before_force_offer()
    {
        var tool = Program("Tool");
        _uninstall.Result = new UninstallResult(UninstallOutcome.Incomplete, null, false) { StillRunning = true };
        _dialogs.Answer = r => new DialogAnswer(r.Kind != DialogKind.StillRunning);

        await Flow().UninstallAsync(Row(tool, Snapshot(tool)));

        Assert.Contains(DialogKind.StillRunning, _dialogs.Shown);
        Assert.DoesNotContain(DialogKind.AskForce, _dialogs.Shown);
        Assert.DoesNotContain(_uninstall.Calls, c => c.StartsWith("forced", StringComparison.Ordinal));

        _dialogs.Shown.Clear();
        _dialogs.Answer = _ => new DialogAnswer(true);
        await Flow().UninstallAsync(Row(tool, Snapshot(tool)));
        Assert.Equal([DialogKind.ConfirmUninstall, DialogKind.StillRunning, DialogKind.AskForce], _dialogs.Shown.Take(3));
        Assert.Contains("forced:Tool", _uninstall.Calls);
    }

    [Fact]
    public async Task Incomplete_still_running_that_finished_meanwhile_asks_for_scan()
    {
        var tool = Program("Tool");
        _uninstall.Result = new UninstallResult(UninstallOutcome.Incomplete, null, false) { StillRunning = true };
        _uninstall.DuringRun = () => _source.Snapshot = Snapshot(); // entry gone while the user waited

        await Flow().UninstallAsync(Row(tool, Snapshot(tool)));

        Assert.Equal([DialogKind.ConfirmUninstall, DialogKind.StillRunning, DialogKind.AskScan], _dialogs.Shown);
        Assert.DoesNotContain(_uninstall.Calls, c => c.StartsWith("forced", StringComparison.Ordinal));
        Assert.Single(_scan.Contexts);
    }

    [Fact]
    public async Task Pending_review_is_shown_again_instead_of_a_second_flow()
    {
        var tool = Program("Tool");
        var gate = new TaskCompletionSource();
        _uninstall.RunGate = gate;
        var flow = Flow();

        var first = flow.UninstallAsync(Row(tool, Snapshot(tool)));
        Assert.True(flow.IsBusy);
        _review.IsPending = true;
        Assert.False(await flow.UninstallAsync(Row(tool, Snapshot(tool))));
        Assert.Equal(1, _review.ShowCount);

        gate.SetResult();
        await first;
        Assert.False(flow.IsBusy);
        Assert.Single(_uninstall.Calls, c => c.StartsWith("run", StringComparison.Ordinal));
    }
}
