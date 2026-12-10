using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using BinBack.App.Resources;
using BinBack.App.Services;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Scan;
using BinBack.Core.Settings;
using BinBack.Core.Uninstall;

namespace BinBack.App.ViewModels;

/// <summary>
/// Uninstall and forced-removal flow (spec §7.2, §7.4). State sequence:
/// <c>Confirm → [RestorePoint] → Running → (Removed → AskScan → Scan → Review) | (Incomplete → AskForce → Forced) |
/// Cancelled | Blocked</c>; the review (backup → delete → done) belongs to <see cref="ILeftoverReview"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Nothing starts while backups are unavailable (<see cref="AppStatus.BackupAvailable"/>, R38).</item>
/// <item>R57: each flow starts from a FRESH program list (programs installed since the list was shown are protected
///   too); the identifiers are collected from it BEFORE the uninstaller runs and the scan uses that snapshot, never a
///   registry state re-read afterwards. A program that is no longer listed is reported, nothing runs.</item>
/// <item>A machine-scope uninstaller that non-administrators can change needs an extra confirmation (it runs elevated).</item>
/// <item>Forced removal: confirmation BEFORE <see cref="IUninstallService.PrepareForcedAsync"/> (it stops services and
///   processes); afterwards stopped processes/services and problems are reported; chained MSI packages are offered as
///   separate, unselected entries.</item>
/// <item>All Core work runs off the UI thread (behind the service seams); one flow at a time.</item>
/// </list>
/// Every step is written to the <see cref="ActionLog"/>.
/// </remarks>
public sealed partial class UninstallFlowViewModel : ObservableObject, IProgramActions
{
    private readonly AppStatus _status;
    private readonly IProgramSource _programs;
    private readonly IUninstallService _uninstall;
    private readonly IScanService _scan;
    private readonly IRestorePointCreator _restorePoints;
    private readonly IDialogService _dialogs;
    private readonly ILeftoverReview _review;
    private readonly IUninstallSettings _settings;
    private readonly ActionLog _log;

    /// <summary>Settings of the running flow, read once at its start (off the UI thread).</summary>
    private AppSettings _flowSettings = AppSettings.Default;

    public UninstallFlowViewModel(AppStatus status, IProgramSource programs, IUninstallService uninstall, IScanService scan,
        IRestorePointCreator restorePoints, IDialogService dialogs, ILeftoverReview review, IUninstallSettings settings,
        ActionLog log)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(programs);
        ArgumentNullException.ThrowIfNull(uninstall);
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(restorePoints);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(log);
        _status = status;
        _programs = programs;
        _uninstall = uninstall;
        _scan = scan;
        _restorePoints = restorePoints;
        _dialogs = dialogs;
        _review = review;
        _settings = settings;
        _log = log;
    }

    /// <summary>A flow is running (including its leftover review).</summary>
    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public string? UnavailableReason => _status.BackupAvailable
        ? null
        : string.Format(CultureInfo.CurrentCulture, Strings.Flow_Unavailable_Message, _status.BackupProblem);

    public Task<bool> UninstallAsync(ProgramRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return RunExclusiveAsync(() => UninstallCoreAsync(row.Program));
    }

    public Task<bool> ForceRemoveAsync(ProgramRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return RunExclusiveAsync(() => ForceCoreAsync(row.Program));
    }

    /// <summary>One flow at a time; a second request shows the pending review again.</summary>
    private async Task<bool> RunExclusiveAsync(Func<Task<bool>> flow)
    {
        if (UnavailableReason is { } reason)
        {
            await _dialogs.ShowMessageAsync(DialogKind.ActionsUnavailable, Strings.Flow_Unavailable_Title, reason);
            return false;
        }
        if (IsBusy)
        {
            if (_review.IsPending)
                _review.Show();
            return false;
        }

        IsBusy = true;
        try
        {
            _flowSettings = await _settings.LoadAsync();
            return await flow();
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---- Uninstall ----

    private async Task<bool> UninstallCoreAsync(InstalledProgram listed)
    {
        var program = listed;
        var confirm = await _dialogs.ConfirmAsync(new DialogRequest(DialogKind.ConfirmUninstall,
            Strings.ConfirmUninstall_Title,
            Format(Strings.ConfirmUninstall_Message, program.DisplayName, program.Publisher ?? Strings.Unknown,
                program.Version ?? Strings.Unknown),
            Strings.Uninstall, Strings.Cancel)
        {
            OptionText = program.Kind == ProgramKind.Store ? null : Strings.ConfirmUninstall_Silent,
            OptionDefault = program.Kind != ProgramKind.Store && _flowSettings.SilentByDefault,
        });
        if (!confirm.Confirmed)
            return false;
        var silent = program.Kind != ProgramKind.Store && confirm.OptionChecked;
        _log.Write("Deinstallation bestätigt", $"{Describe(program)}{(silent ? ", still" : "")}");

        var (start, gone) = await StartAsync(listed);
        if (start is null)
            return gone;
        (program, var snapshot, var preparation) = start;

        if (preparation.WritableUninstallerPath is { } writable)
        {
            var answer = await _dialogs.ConfirmAsync(new DialogRequest(DialogKind.WritableUninstaller,
                Strings.WritableUninstaller_Title, Format(Strings.WritableUninstaller_Message, writable),
                Strings.Continue, Strings.Cancel));
            _log.Write("Deinstaller an ungeschütztem Ort", $"{writable}: {(answer.Confirmed ? "fortgesetzt" : "abgebrochen")}");
            if (!answer.Confirmed)
                return false;
        }

        if (!await CreateRestorePointAsync(program))
            return false;

        var result = await RunUninstallerAsync(program, silent, snapshot.User);
        _log.Write("Deinstallation", (
            $"{Describe(program)}: {result.Outcome}, Exit-Code {result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "-"}"
            + $"{(result.RebootRequired ? ", Neustart erforderlich" : "")}{(result.StillRunning ? ", läuft noch" : "")}"
            + $"{(result.Detail is null ? "" : $" – {result.Detail}")}"));

        switch (result.Outcome)
        {
            case UninstallOutcome.Removed:
                await AfterRemovedAsync(program, preparation.Context, result);
                return true;
            case UninstallOutcome.Incomplete:
                if (result.StillRunning)
                {
                    // M3: the uninstaller may still finish its work – never offer force before it has ended
                    var finished = await _dialogs.ConfirmAsync(new DialogRequest(DialogKind.StillRunning,
                        Strings.StillRunning_Title, Format(Strings.StillRunningIncomplete_Message, program.DisplayName),
                        Strings.StillRunningIncomplete_Confirm, Strings.Cancel));
                    if (!finished.Confirmed)
                    {
                        _log.Write("Erzwungen entfernen", $"{Describe(program)}: nicht angeboten, Deinstaller läuft noch");
                        if (result.RebootRequired)
                            await ShowRebootHintAsync();
                        return true;
                    }
                    if (await IsGoneAsync(program))
                    {
                        _log.Write("Deinstallation", $"{Describe(program)}: Eintrag nach dem Warten entfernt");
                        await AfterRemovedAsync(program, preparation.Context, result with { StillRunning = false });
                        return true;
                    }
                }
                var force = await _dialogs.ConfirmAsync(new DialogRequest(DialogKind.AskForce, Strings.AskForce_Title,
                    Format(Strings.AskForce_Message, program.DisplayName, DetailSuffix(Localize(result.Detail))),
                    Strings.ForceRemove, Strings.Cancel));
                if (force.Confirmed)
                {
                    _log.Write("Erzwungenes Entfernen bestätigt", Describe(program));
                    await ForcedAfterConfirmAsync(program, snapshot, preparation.Context, restorePointDone: true,
                        result.RebootRequired);
                }
                else if (result.RebootRequired)
                {
                    await ShowRebootHintAsync();
                }
                return true;
            case UninstallOutcome.Cancelled:
                await _dialogs.ShowMessageAsync(DialogKind.Cancelled, Strings.Cancelled_Title,
                    Format(Strings.Cancelled_Message, program.DisplayName) + DetailSuffix(Localize(result.Detail)));
                return true;
            default:
                await _dialogs.ShowMessageAsync(DialogKind.Blocked, Strings.Blocked_Title,
                    Localize(result.Detail) ?? UninstallRunner.ForeignAdminMessage);
                return false;
        }
    }

    private sealed record FlowStart(InstalledProgram Program, ProgramSnapshot Snapshot, UninstallPreparation Preparation);

    /// <summary>
    /// R57: a FRESH program list (off the UI thread) – the population protects programs installed since the list was
    /// shown – and the identifiers of the program's current entry. Null if it is no longer installed (<c>Gone</c>,
    /// reported; the list should be reloaded) or after a failure (reported).
    /// </summary>
    private async Task<(FlowStart? Start, bool Gone)> StartAsync(InstalledProgram listed)
    {
        InstalledProgram? program;
        ProgramSnapshot snapshot;
        UninstallPreparation? preparation = null;
        try
        {
            using (_dialogs.ShowBusy(Strings.PleaseWait, Strings.Preparing_Message))
            {
                snapshot = await _programs.LoadAsync();
                program = Find(snapshot, listed);
                if (program is not null)
                    preparation = await _uninstall.PrepareAsync(program, snapshot);
            }
        }
        catch (Exception ex)
        {
            _log.Write("Kennungen sammeln fehlgeschlagen", $"{Describe(listed)}: {ex.Message}");
            await _dialogs.ShowMessageAsync(DialogKind.Error, Strings.ActionError_Title, ex.Message);
            return (null, false);
        }

        if (program is null || preparation is null)
        {
            _log.Write("Nicht mehr installiert", Describe(listed));
            await _dialogs.ShowMessageAsync(DialogKind.NotInstalled, Strings.NotInstalled_Title,
                Format(Strings.NotInstalled_Message, listed.DisplayName));
            return (null, true);
        }
        return (new FlowStart(program, snapshot, preparation), false);
    }

    /// <summary>The program's entry in <paramref name="snapshot"/>: same Id, else same registry key; null if gone.</summary>
    private static InstalledProgram? Find(ProgramSnapshot snapshot, InstalledProgram program) =>
        snapshot.Programs.FirstOrDefault(p => p is not null && string.Equals(p.Id, program.Id, StringComparison.Ordinal))
        ?? (string.IsNullOrWhiteSpace(program.RegistryKeyPath)
            ? null
            : snapshot.Programs.FirstOrDefault(p => p is not null && p.Kind == program.Kind && p.Arch == program.Arch
                && string.Equals(p.RegistryKeyPath, program.RegistryKeyPath, StringComparison.OrdinalIgnoreCase)));

    /// <summary>True if a fresh list no longer contains the program (a failed load counts as "still there").</summary>
    private async Task<bool> IsGoneAsync(InstalledProgram program)
    {
        try
        {
            using (_dialogs.ShowBusy(Strings.PleaseWait, Strings.Preparing_Message))
                return Find(await _programs.LoadAsync(), program) is null;
        }
        catch (Exception ex)
        {
            _log.Write("Programmliste lesen fehlgeschlagen", $"{Describe(program)}: {ex.Message}");
            return false;
        }
    }

    private async Task<UninstallResult> RunUninstallerAsync(InstalledProgram program, bool silent, SessionUser user)
    {
        using var stopWaiting = new CancellationTokenSource();
        using var busy = _dialogs.ShowBusy(Format(Strings.Running_Title, program.DisplayName), Strings.Running_Message,
            Strings.StopWaiting, () => CancelQuietly(stopWaiting));
        var progress = new Progress<string>(busy.Report);
        return await _uninstall.RunAsync(program, silent, user, stopWaiting.Token, progress);
    }

    private static void CancelQuietly(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // the run has already ended
        }
    }

    private async Task AfterRemovedAsync(InstalledProgram program, ScanContext context, UninstallResult result)
    {
        var answer = result.StillRunning
            ? await _dialogs.ConfirmAsync(new DialogRequest(DialogKind.StillRunning, Strings.StillRunning_Title,
                Format(Strings.StillRunning_Message, program.DisplayName), Strings.StillRunning_Confirm, Strings.DontSearch))
            : await _dialogs.ConfirmAsync(new DialogRequest(DialogKind.AskScan, Strings.AskScan_Title,
                Format(Strings.AskScan_Message, program.DisplayName), Strings.Yes, Strings.No));
        if (!answer.Confirmed)
        {
            _log.Write("Restsuche", $"{Describe(program)}: nicht gewünscht");
            if (result.RebootRequired)
                await ShowRebootHintAsync();
            return;
        }
        await ScanAndReviewAsync(program, context, result.RebootRequired);
    }

    private async Task ScanAndReviewAsync(InstalledProgram program, ScanContext context, bool rebootRequired)
    {
        IReadOnlyList<Leftover> items;
        try
        {
            using (_dialogs.ShowBusy(Strings.PleaseWait, Strings.Scanning_Message))
                items = await _scan.ScanAsync(context);
        }
        catch (Exception ex)
        {
            _log.Write("Restsuche fehlgeschlagen", $"{Describe(program)}: {ex.Message}");
            await _dialogs.ShowMessageAsync(DialogKind.Error, Strings.ActionError_Title, Format(Strings.ScanFailed, ex.Message));
            return;
        }
        _log.Write("Restsuche", string.Create(CultureInfo.InvariantCulture, $"{Describe(program)}: {items.Count} Funde"));
        await ReviewAsync(program, items, context.User, rebootRequired);
    }

    private async Task ReviewAsync(InstalledProgram program, IReadOnlyList<Leftover> items, SessionUser user,
        bool rebootRequired)
    {
        if (items.Count == 0)
        {
            await _dialogs.ShowMessageAsync(DialogKind.NoLeftovers, Strings.NoLeftovers_Title,
                Format(Strings.NoLeftovers_Message, program.DisplayName));
            if (rebootRequired)
                await ShowRebootHintAsync();
            return;
        }
        await _review.ReviewAsync(new LeftoverReviewRequest(program.DisplayName, items, user, rebootRequired));
    }

    // ---- Forced removal ----

    private async Task<bool> ForceCoreAsync(InstalledProgram listed)
    {
        var program = listed;
        var confirm = await _dialogs.ConfirmAsync(new DialogRequest(DialogKind.ConfirmForce, Strings.ConfirmForce_Title,
            Format(Strings.ConfirmForce_Message, program.DisplayName), Strings.ForceRemove, Strings.Cancel));
        if (!confirm.Confirmed)
            return false;
        _log.Write("Erzwungenes Entfernen bestätigt", Describe(program));

        var (start, gone) = await StartAsync(listed);
        if (start is null)
            return gone;
        (program, var snapshot, var preparation) = start;
        return await ForcedAfterConfirmAsync(program, snapshot, preparation.Context, restorePointDone: false,
            rebootRequired: false);
    }

    /// <returns>False if nothing was changed.</returns>
    private async Task<bool> ForcedAfterConfirmAsync(InstalledProgram program, ProgramSnapshot snapshot,
        ScanContext context, bool restorePointDone, bool rebootRequired)
    {
        if (!restorePointDone && !await CreateRestorePointAsync(program))
            return false;

        ForcedPlan plan;
        try
        {
            using (_dialogs.ShowBusy(Strings.PleaseWait, Strings.Forcing_Message))
                plan = await _uninstall.PrepareForcedAsync(program, context);
        }
        catch (ForcedRemovalBlockedException ex)
        {
            _log.Write("Erzwungenes Entfernen gesperrt", $"{Describe(program)}: {ex.Message}");
            await _dialogs.ShowMessageAsync(DialogKind.Blocked, Strings.Blocked_Title, ex.Message);
            return false;
        }
        catch (Exception ex)
        {
            _log.Write("Erzwungenes Entfernen fehlgeschlagen", $"{Describe(program)}: {ex.Message}");
            await _dialogs.ShowMessageAsync(DialogKind.Error, Strings.ActionError_Title, ex.Message);
            return true; // services/processes may have been stopped
        }

        _log.Write("Erzwungenes Entfernen vorbereitet", (
            $"{Describe(program)}: MSI-API {(plan.MsiApiRemoved ? "entfernt" : "nicht entfernt")}, "
            + $"Prozesse [{string.Join(", ", plan.StoppedProcesses)}], Dienste [{string.Join(", ", plan.StoppedServices)}], "
            + $"Probleme [{string.Join("; ", plan.Problems)}]{(plan.RebootRequired ? ", Neustart erforderlich" : "")}"));
        _log.Write("Restsuche", string.Create(CultureInfo.InvariantCulture, $"{Describe(program)}: {plan.Items.Count} Funde"));

        if (ForcedReport(plan) is { } report)
            await _dialogs.ShowMessageAsync(DialogKind.ForcedReport, Strings.ForcedReport_Title, report);

        await ReviewAsync(program, plan.Items, context.User, rebootRequired || plan.RebootRequired);
        await OfferChainedAsync(program, snapshot, plan.ChainedProductCodes);
        return true;
    }

    private static string? ForcedReport(ForcedPlan plan)
    {
        if (plan.StoppedProcesses.Count == 0 && plan.StoppedServices.Count == 0 && plan.Problems.Count == 0)
            return null;
        var text = new StringBuilder();
        AppendSection(text, Strings.ForcedReport_Processes, plan.StoppedProcesses);
        AppendSection(text, Strings.ForcedReport_Services, plan.StoppedServices);
        AppendSection(text, Strings.ForcedReport_Problems, plan.Problems);
        return text.ToString().TrimEnd();
    }

    private static void AppendSection(StringBuilder text, string heading, IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
            return;
        text.AppendLine(heading);
        foreach (var line in lines)
            text.Append("• ").AppendLine(line);
        text.AppendLine();
    }

    /// <summary>
    /// Chained MSI packages of a bundle: offered separately, none preselected; each one runs its own forced flow.
    /// C1: only for a machine bundle, and only machine MSI entries match a chained code — a per-user entry carrying the
    /// same (user-controlled) product code is never offered.
    /// </summary>
    private async Task OfferChainedAsync(InstalledProgram bundle, ProgramSnapshot snapshot,
        IReadOnlyList<string> chainedProductCodes)
    {
        if (bundle.Scope != ProgramScope.Machine)
            return;

        var chained = snapshot.Programs
            .Where(p => p is not null && !string.Equals(p.Id, bundle.Id, StringComparison.Ordinal)
                        && p.Scope == ProgramScope.Machine && p.Kind == ProgramKind.Msi
                        && p.ProductCode is { } code
                        && chainedProductCodes.Contains(code, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (chained.Count == 0)
            return;

        var options = chained
            .Select(p => new SelectableOption($"{p.DisplayName} {p.Version} ({p.ProductCode})".Replace("  ", " ", StringComparison.Ordinal), false))
            .ToList();
        var chosen = await _dialogs.SelectAsync(new DialogRequest(DialogKind.ChainedPackages, Strings.ChainedPackages_Title,
            Format(Strings.ChainedPackages_Message, bundle.DisplayName), Strings.ChainedPackages_Confirm, Strings.Close),
            options);
        _log.Write("Verkettete Pakete", $"{Describe(bundle)}: angeboten {chained.Count}, gewählt {chosen.Count}");

        foreach (var index in chosen.Where(i => i >= 0 && i < chained.Count).Distinct())
            await ForceCoreAsync(chained[index]); // own fresh list and identifiers
    }

    // ---- Shared steps ----

    /// <summary>Optional restore point (setting); false if the user stops after a failure.</summary>
    private async Task<bool> CreateRestorePointAsync(InstalledProgram program)
    {
        if (!_flowSettings.CreateRestorePoint)
            return true;

        RestorePointOutcome outcome;
        using (_dialogs.ShowBusy(Strings.RestorePoint_Title, Strings.RestorePoint_Busy))
            outcome = await _restorePoints.CreateAsync($"BinBack: {program.DisplayName}");
        _log.Write("Wiederherstellungspunkt", $"{Describe(program)}: {outcome.Result}{DetailSuffix(outcome.Note, " – ")}");

        switch (outcome.Result)
        {
            case RestorePointResult.Created:
                return true;
            case RestorePointResult.ProtectionOff:
                await _dialogs.ShowMessageAsync(DialogKind.RestorePointHint, Strings.RestorePoint_Title,
                    Strings.RestorePoint_ProtectionOff);
                return true;
            case RestorePointResult.SkippedFrequencyLimit:
                await _dialogs.ShowMessageAsync(DialogKind.RestorePointHint, Strings.RestorePoint_Title,
                    Strings.RestorePoint_Skipped);
                return true;
            default:
                var answer = await _dialogs.ConfirmAsync(new DialogRequest(DialogKind.RestorePointFailed,
                    Strings.RestorePoint_Title, Format(Strings.RestorePoint_Failed, outcome.Note ?? Strings.Unknown),
                    Strings.Continue, Strings.Cancel));
                return answer.Confirmed;
        }
    }

    private Task ShowRebootHintAsync() =>
        _dialogs.ShowMessageAsync(DialogKind.RebootRequired, Strings.Reboot_Title, Strings.Reboot_Message);

    private static string Describe(InstalledProgram program) =>
        $"{program.DisplayName} {program.Version} ({program.Kind}, {program.RegistryKeyPath})".Replace("  ", " ", StringComparison.Ordinal);

    /// <summary>Runner texts with a translation (EN+DE): the German core text is replaced, a technical suffix stays.</summary>
    internal static string? Localize(string? detail)
    {
        if (detail is null)
            return null;
        (string Core, string Text)[] known =
        [
            (UninstallRunner.UserMsiNoProductCodeMessage, Strings.UserMsiNoProductCode),
            (UninstallRunner.UserMsiDeElevationFailedMessage, Strings.UserMsiDeElevationFailed),
        ];
        foreach (var (core, text) in known)
        {
            if (detail.StartsWith(core, StringComparison.Ordinal))
                return text + detail[core.Length..];
        }
        return detail;
    }

    private static string DetailSuffix(string? detail, string separator = "\n\n") =>
        string.IsNullOrWhiteSpace(detail) ? "" : separator + detail;

    private static string Format(string format, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, format, args);
}
