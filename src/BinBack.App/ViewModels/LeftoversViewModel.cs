using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using BinBack.App.Resources;
using BinBack.App.Services;
using BinBack.Core.Backup;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.App.ViewModels;

public enum LeftoverStage { Review, Working, Done }

/// <summary>
/// Leftovers page (spec §7.3 "Darstellung", §7.5): grouped findings with check boxes → backup → delete → results.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Preselected: "Sicher" and "Wahrscheinlich"; "Unsicher" only manually; protected, locked and info-only findings
///   can never be selected.</item>
/// <item>"Ausgewählte löschen": confirmation → size estimate (more than 2 GB or not enough/unknown free space: extra
///   confirmation) → backup (failure: nothing is deleted) → findings the backup could not save completely need their own
///   confirmation (only those confirmed are passed as <c>confirmedWithoutBackup</c>) → delete → result per finding and a
///   restart hint (pending deletions or the uninstall's own reboot requirement).</item>
/// <item>Blocking Core work runs behind the service seams off the UI thread; every step goes to the <see cref="ActionLog"/>.</item>
/// </list>
/// </remarks>
public sealed partial class LeftoversViewModel : ObservableObject, ILeftoverReview
{
    private readonly IBackupService _backup;
    private readonly IRemovalService _removal;
    private readonly IDialogService _dialogs;
    private readonly IPageNavigator _navigator;
    private readonly ActionLog _log;
    private LeftoverReviewRequest? _request;
    private TaskCompletionSource? _completion;

    public LeftoversViewModel(IBackupService backup, IRemovalService removal, IDialogService dialogs,
        IPageNavigator navigator, ActionLog log)
    {
        ArgumentNullException.ThrowIfNull(backup);
        ArgumentNullException.ThrowIfNull(removal);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(navigator);
        ArgumentNullException.ThrowIfNull(log);
        _backup = backup;
        _removal = removal;
        _dialogs = dialogs;
        _navigator = navigator;
        _log = log;
    }

    public ObservableCollection<LeftoverGroup> Groups { get; } = [];

    public IEnumerable<LeftoverRow> Rows => Groups.SelectMany(g => g.Rows);

    [ObservableProperty]
    public partial string Title { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReview), nameof(IsWorking), nameof(IsDone))]
    [NotifyCanExecuteChangedFor(nameof(SelectAllSafeCommand), nameof(DeleteSelectedCommand), nameof(CancelCommand),
        nameof(FinishCommand))]
    public partial LeftoverStage Stage { get; set; }

    public bool IsReview => Stage == LeftoverStage.Review;

    public bool IsWorking => Stage == LeftoverStage.Working;

    public bool IsDone => Stage == LeftoverStage.Done;

    /// <summary>Current step while working ("Sicherung wird angelegt …").</summary>
    [ObservableProperty]
    public partial string? StatusText { get; set; }

    [ObservableProperty]
    public partial string SelectionText { get; set; } = "";

    /// <summary>Result line after deleting (counts and backup folder).</summary>
    [ObservableProperty]
    public partial string? Summary { get; set; }

    /// <summary>Show "Neustart erforderlich" with the results.</summary>
    [ObservableProperty]
    public partial bool RebootRequired { get; set; }

    public bool IsPending => _completion is not null;

    public void Show() => _navigator.ShowLeftovers();

    public Task ReviewAsync(LeftoverReviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_completion is not null)
            throw new InvalidOperationException("A leftover review is already pending.");

        _request = request;
        foreach (var row in Rows)
            row.PropertyChanged -= OnRowChanged;
        Groups.Clear();
        foreach (var (title, kinds) in GroupOrder())
        {
            var rows = request.Items.Where(i => kinds.Contains(i.Kind)).Select(i => new LeftoverRow(i)).ToList();
            if (rows.Count > 0)
                Groups.Add(new LeftoverGroup(title, rows));
        }
        foreach (var row in Rows)
            row.PropertyChanged += OnRowChanged;

        Title = string.Format(CultureInfo.CurrentCulture, Strings.Leftovers_Title, request.ProgramName);
        Summary = null;
        StatusText = null;
        RebootRequired = false;
        Stage = LeftoverStage.Review;
        UpdateSelection();

        _completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _navigator.ShowLeftovers();
        return _completion.Task;
    }

    /// <summary>Groups in display order (texts read on each call: UI culture).</summary>
    private static (string Title, LeftoverKind[] Kinds)[] GroupOrder() =>
    [
        (Strings.LeftoverGroup_Registry, [LeftoverKind.RegistryKey, LeftoverKind.RegistryValue, LeftoverKind.MsiRegistration]),
        (Strings.LeftoverGroup_Files, [LeftoverKind.Directory, LeftoverKind.File, LeftoverKind.CachedMsi]),
        (Strings.LeftoverGroup_ServicesTasks, [LeftoverKind.Service, LeftoverKind.ScheduledTask]),
        (Strings.LeftoverGroup_Shortcuts, [LeftoverKind.Shortcut]),
        (Strings.LeftoverGroup_InfoOnly, [LeftoverKind.InfoOnly]),
    ];

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LeftoverRow.IsSelected))
            UpdateSelection();
    }

    private void UpdateSelection()
    {
        SelectionText = string.Format(CultureInfo.CurrentCulture, Strings.Leftovers_Selected, Rows.Count(r => r.IsSelected));
        DeleteSelectedCommand.NotifyCanExecuteChanged();
    }

    private bool CanEdit() => Stage == LeftoverStage.Review && _request is not null;

    private bool CanDelete() => CanEdit() && Rows.Any(r => r.IsSelected);

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void SelectAllSafe()
    {
        foreach (var row in Rows.Where(r => r.Item.Confidence == Confidence.Safe))
            row.IsSelected = true; // ignored for rows that cannot be selected
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void Cancel()
    {
        _log.Write("Reste", $"{_request?.ProgramName}: nichts gelöscht (abgebrochen)");
        Complete();
    }

    [RelayCommand(CanExecute = nameof(IsDone))]
    private void Finish() => Complete();

    private void Complete()
    {
        var completion = _completion;
        _completion = null;
        _navigator.ReturnFromLeftovers();
        completion?.TrySetResult();
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteSelectedAsync()
    {
        if (_request is not { } request || !CanDelete())
            return;
        var selected = Rows.Where(r => r.IsSelected).ToList();
        var items = selected.Select(r => r.Item).ToList();

        var confirm = await _dialogs.ConfirmAsync(new DialogRequest(DialogKind.ConfirmDelete, Strings.ConfirmDelete_Title,
            Format(Strings.ConfirmDelete_Message, items.Count), Strings.ConfirmDelete_Primary, Strings.Cancel));
        if (!confirm.Confirmed)
            return;

        // M2: whatever fails after this point, the page returns to the review (or shows the results) – never stays busy
        Stage = LeftoverStage.Working;
        var done = false;
        BackupSet? backup = null;
        IReadOnlyList<RemovalResult>? results = null;
        try
        {
            StatusText = Strings.Working_Estimating;
            var estimate = await _backup.EstimateAsync(items);
            if (estimate.NeedsConfirmation && !await ConfirmLargeBackupAsync(estimate))
            {
                _log.Write("Sicherung", string.Create(CultureInfo.InvariantCulture,
                    $"{request.ProgramName}: {estimate.Bytes} Bytes nicht bestätigt – nichts gelöscht"));
                return;
            }

            StatusText = Strings.Working_BackingUp;
            backup = await _backup.CreateAsync(request.ProgramName, items);
            _log.Write("Sicherung", string.Create(CultureInfo.InvariantCulture,
                $"{request.ProgramName}: {backup.Folder} ({backup.Manifest.Items.Count} Einträge)"));

            var confirmedWithoutBackup = await ConfirmWithoutBackupAsync(items, backup);

            StatusText = Strings.Working_Removing;
            results = await _removal.RemoveAsync(items, backup, confirmedWithoutBackup, request.User);
            done = true; // T15: from here on the deletion has run – a display problem is never "deleting failed"
        }
        catch (Exception ex)
        {
            if (backup is null)
            {
                _log.Write("Sicherung fehlgeschlagen", $"{request.ProgramName}: {ex.Message} – nichts gelöscht");
                await _dialogs.ShowMessageAsync(DialogKind.Error, Strings.ActionError_Title, Format(Strings.BackupFailed, ex.Message));
            }
            else
            {
                _log.Write("Löschen fehlgeschlagen", $"{request.ProgramName}: {ex.Message}");
                await _dialogs.ShowMessageAsync(DialogKind.Error, Strings.ActionError_Title, Format(Strings.RemoveFailed, ex.Message));
            }
        }
        finally
        {
            StatusText = null;
            Stage = done ? LeftoverStage.Done : LeftoverStage.Review;
        }

        if (done && results is not null && backup is not null)
            await ShowResultsSafelyAsync(request, selected, results, backup);
    }

    /// <summary>T15: the results of a deletion that ran; a failure here only means they cannot be shown.</summary>
    private async Task ShowResultsSafelyAsync(LeftoverReviewRequest request, IReadOnlyList<LeftoverRow> selected,
        IReadOnlyList<RemovalResult> results, BackupSet backup)
    {
        try
        {
            ShowResults(request, selected, results, backup);
        }
        catch (Exception ex)
        {
            _log.Write("Ergebnis anzeigen fehlgeschlagen", $"{request.ProgramName}: {ex.Message}; Sicherung {backup.Folder}");
            Summary = Strings.ResultsUnavailable;
            await _dialogs.ShowMessageAsync(DialogKind.ResultsUnavailable, Strings.ResultsUnavailable_Title,
                Strings.ResultsUnavailable);
        }
    }

    private async Task<bool> ConfirmLargeBackupAsync(BackupEstimate estimate)
    {
        var answer = await _dialogs.ConfirmAsync(new DialogRequest(DialogKind.LargeBackup, Strings.LargeBackup_Title,
            Format(Strings.LargeBackup_Message, FormatBytes(estimate.Bytes),
                estimate.FreeBytesOnTarget > 0 ? FormatBytes(estimate.FreeBytesOnTarget) : Strings.Unknown),
            Strings.LargeBackup_Primary, Strings.Cancel));
        return answer.Confirmed;
    }

    /// <summary>
    /// Findings the remover deletes only with a separate confirmation (Core rule
    /// <see cref="LeftoverRemover.NeedsConfirmationWithoutBackup"/>): one confirmation for all; declined = none of them is
    /// deleted.
    /// </summary>
    private async Task<IReadOnlyCollection<Leftover>> ConfirmWithoutBackupAsync(IReadOnlyList<Leftover> items, BackupSet backup)
    {
        var unsaved = new List<(Leftover Item, string? Reason)>();
        foreach (var item in items)
        {
            if (LeftoverRemover.NeedsConfirmationWithoutBackup(backup.Manifest, item, out var reason))
                unsaved.Add((item, reason));
        }
        if (unsaved.Count == 0)
            return [];

        var list = new StringBuilder();
        foreach (var (item, reason) in unsaved)
        {
            list.Append("• ").Append(new LeftoverRow(item).DisplayPath);
            if (reason is not null)
                list.Append(" (").Append(ReasonTexts.For(reason)).Append(')');
            list.AppendLine();
        }
        var answer = await _dialogs.ConfirmAsync(new DialogRequest(DialogKind.WithoutBackup, Strings.WithoutBackup_Title,
            Format(Strings.WithoutBackup_Message, list.ToString().TrimEnd()), Strings.WithoutBackup_Primary,
            Strings.WithoutBackup_Close));
        _log.Write("Ohne Sicherung", (
            $"{_request?.ProgramName}: {unsaved.Count} Einträge {(answer.Confirmed ? "zum Löschen bestätigt" : "behalten")}: "
            + string.Join("; ", unsaved.Select(u => u.Item.Path))));
        return answer.Confirmed ? unsaved.Select(u => u.Item).ToList() : [];
    }

    private void ShowResults(LeftoverReviewRequest request, IReadOnlyList<LeftoverRow> selected,
        IReadOnlyList<RemovalResult> results, BackupSet backup)
    {
        int removed = 0, pending = 0, failed = 0;
        for (var i = 0; i < selected.Count && i < results.Count; i++)
        {
            var row = selected[i];
            var result = results[i];
            string text;
            if (result.Removed && result.PendingReboot)
            {
                pending++;
                text = Strings.Result_PendingReboot;
            }
            else if (result.Removed)
            {
                removed++;
                text = Strings.Result_Removed;
            }
            else
            {
                failed++;
                text = Strings.Result_NotRemoved;
            }
            if (!string.IsNullOrWhiteSpace(result.Error))
                text = $"{text}: {result.Error}";
            row.ResultText = text;
            row.HasError = !result.Removed;
            _log.Write("Löschen", $"{row.DisplayPath}: {text}");
        }

        RebootRequired = request.RebootRequired || pending > 0;
        Summary = Format(Strings.Leftovers_Summary, removed, pending, failed, backup.Folder);
        _log.Write("Löschen abgeschlossen", (
            $"{request.ProgramName}: {removed} entfernt, {pending} beim Neustart, {failed} nicht entfernt"
            + $"{(RebootRequired ? ", Neustart erforderlich" : "")}; Sicherung {backup.Folder}"));
    }

    private static string FormatBytes(long bytes) => ProgramRow.FormatSize(Math.Max(1, (bytes + 1023) / 1024));

    private static string Format(string format, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, format, args);
}
