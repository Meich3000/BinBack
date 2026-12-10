using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using BinBack.App.Resources;
using BinBack.App.Services;
using BinBack.Core.Backup;
using BinBack.Core.Platform;

namespace BinBack.App.ViewModels;

/// <summary>
/// Page "Verlauf" (spec §7.5): the backups, newest first, with "Rückgängig" and the cleanup of backups older than
/// 30 days (offered at startup and by a button).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Undo: confirmation → <see cref="IBackupHistory.RestoreAsync"/> → report with every restored entry, every
///   conflict (existing files/values/tasks are never overwritten) and every error.</item>
/// <item>Cleanup: the backups older than <see cref="CleanupAge"/> are listed in a confirmation (permanent deletion) and
///   deleted one by one by <see cref="IBackupHistory.DeleteAsync"/>; what could not be deleted is reported.</item>
/// <item>Nothing runs while the backup folder failed the safety check (<see cref="AppStatus.BackupAvailable"/>, R38).
///   All backup work runs behind the seam off the UI thread; every step goes to the <see cref="ActionLog"/>.</item>
/// </list>
/// </remarks>
public sealed partial class HistoryViewModel : ObservableObject
{
    /// <summary>Backups older than this are offered for deletion (spec §7.5).</summary>
    public static readonly TimeSpan CleanupAge = TimeSpan.FromDays(30);

    /// <summary>Lines per list in a dialog; the rest is summarized (everything is in the log).</summary>
    private const int MaxListedLines = 20;

    private readonly AppStatus _status;
    private readonly IBackupHistory _history;
    private readonly IDialogService _dialogs;
    private readonly ActionLog _log;

    public HistoryViewModel(AppStatus status, IBackupHistory history, IDialogService dialogs, ActionLog log)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(log);
        _status = status;
        _history = history;
        _dialogs = dialogs;
        _log = log;
    }

    /// <summary>The backups, newest first (manifest creation time).</summary>
    public ObservableCollection<BackupRow> Backups { get; } = [];

    /// <summary>Loading, restoring or deleting.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAct), nameof(IsEmpty))]
    [NotifyCanExecuteChangedFor(nameof(UndoCommand), nameof(DeleteOldCommand), nameof(RefreshCommand))]
    public partial bool IsBusy { get; set; }

    /// <summary>Why the list is unavailable (unsafe backup folder, read error); null if it was read.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(HasError))]
    public partial string? ErrorText { get; set; }

    public bool HasError => ErrorText is not null;

    /// <summary>The list was read and contains no backup.</summary>
    public bool IsEmpty => !IsBusy && ErrorText is null && Backups.Count == 0;

    public bool CanAct => _status.BackupAvailable && !IsBusy;

    public string? UnavailableReason => _status.BackupAvailable
        ? null
        : Format(Strings.History_Unavailable, _status.BackupProblem);

    /// <summary>(Re)reads the backups; errors end up in <see cref="ErrorText"/>.</summary>
    public async Task LoadAsync()
    {
        if (IsBusy)
            return;
        IsBusy = true;
        try
        {
            await LoadCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync() => LoadAsync();

    private bool CanRefresh() => !IsBusy;

    private async Task LoadCoreAsync()
    {
        if (UnavailableReason is { } reason)
        {
            Backups.Clear();
            ErrorText = reason;
            OnPropertyChanged(nameof(IsEmpty));
            return;
        }

        try
        {
            var sets = await _history.ListAsync();
            Backups.Clear();
            foreach (var set in sets.OrderByDescending(s => s.Manifest.CreatedUtc)
                         .ThenByDescending(s => s.Folder, StringComparer.OrdinalIgnoreCase))
                Backups.Add(new BackupRow(set));
            ErrorText = null;
        }
        catch (Exception ex)
        {
            Backups.Clear();
            ErrorText = Format(Strings.History_LoadError, ex.Message);
            _log.Write("Verlauf nicht lesbar", ex.Message);
        }
        OnPropertyChanged(nameof(IsEmpty));
    }

    // ---- Undo ----

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task UndoAsync(BackupRow? row)
    {
        if (row is null)
            return;
        if (UnavailableReason is { } reason)
        {
            await _dialogs.ShowMessageAsync(DialogKind.ActionsUnavailable, Strings.Flow_Unavailable_Title, reason);
            return;
        }
        if (IsBusy)
            return;

        IsBusy = true;
        try
        {
            await UndoCoreAsync(row);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanUndo(BackupRow? row) => row is not null && CanAct;

    private async Task UndoCoreAsync(BackupRow row)
    {
        var folder = row.Set.Folder;
        var confirm = await _dialogs.ConfirmAsync(new DialogRequest(DialogKind.ConfirmUndo, Strings.ConfirmUndo_Title,
            Format(Strings.ConfirmUndo_Message, row.ItemCount, row.ProgramName, row.DateText),
            Strings.ConfirmUndo_Primary, Strings.Cancel));
        if (!confirm.Confirmed)
            return;
        _log.Write("Rückgängig bestätigt", $"{row.ProgramName}: {folder}");

        RestoreReport report;
        try
        {
            using (_dialogs.ShowBusy(Strings.ConfirmUndo_Title, Strings.Undo_Busy))
            {
                report = await _history.RestoreAsync(row.Set);
                await WriteLogAsync(RestoreLogLines(folder, report)); // may be thousands of lines: off the UI thread
            }
        }
        catch (Exception ex)
        {
            _log.Write("Rückgängig fehlgeschlagen", $"{folder}: {ex.Message}");
            await _dialogs.ShowMessageAsync(DialogKind.Error, Strings.ActionError_Title, Format(Strings.UndoFailed, ex.Message));
            return;
        }

        await _dialogs.ShowMessageAsync(DialogKind.UndoReport, Strings.UndoReport_Title, ReportText(report));
    }

    private static List<(string Action, string Detail)> RestoreLogLines(string folder, RestoreReport report)
    {
        var lines = new List<(string, string)>
        {
            ("Rückgängig", $"{folder}: wiederhergestellt {report.Restored.Count}, Konflikte {report.Conflicts.Count}, "
                           + $"Fehler {report.Errors.Count}"),
        };
        lines.AddRange(report.Restored.Select(line => ("Rückgängig", $"Wiederhergestellt: {line}")));
        lines.AddRange(report.Conflicts.Select(line => ("Rückgängig", $"Konflikt: {line}")));
        lines.AddRange(report.Errors.Select(line => ("Rückgängig", $"Fehler: {line}")));
        return lines;
    }

    /// <summary>Writes the lines on the thread pool (<see cref="ActionLog.Write"/> is thread-safe and never throws).</summary>
    private Task WriteLogAsync(IReadOnlyList<(string Action, string Detail)> lines) => Task.Run(() =>
    {
        foreach (var (action, detail) in lines)
            _log.Write(action, detail);
    });

    private static string ReportText(RestoreReport report)
    {
        var text = new StringBuilder(Format(Strings.UndoReport_Summary, report.Restored.Count, report.Conflicts.Count,
            report.Errors.Count));
        AppendSection(text, Strings.UndoReport_Conflicts, report.Conflicts);
        AppendSection(text, Strings.UndoReport_Errors, report.Errors);
        AppendSection(text, Strings.UndoReport_Restored, report.Restored);
        return text.ToString();
    }

    // ---- Cleanup of old backups ----

    [RelayCommand(CanExecute = nameof(CanAct))]
    private Task DeleteOldAsync() => OfferCleanupAsync(atStartup: false);

    /// <summary>
    /// Spec §7.5: at startup, backups older than 30 days are offered for deletion. Silent if there are none or the
    /// backup folder is unavailable (the startup already reported that).
    /// </summary>
    public Task OfferCleanupAtStartupAsync() => OfferCleanupAsync(atStartup: true);

    private async Task OfferCleanupAsync(bool atStartup)
    {
        if (UnavailableReason is { } reason)
        {
            if (!atStartup)
                await _dialogs.ShowMessageAsync(DialogKind.ActionsUnavailable, Strings.Flow_Unavailable_Title, reason);
            return;
        }
        if (IsBusy)
            return;

        IsBusy = true;
        try
        {
            await CleanupCoreAsync(atStartup);
        }
        finally
        {
            try
            {
                await LoadCoreAsync(); // in every case: the list shows what is left (never throws)
            }
            finally
            {
                IsBusy = false;
            }
        }
    }

    private async Task CleanupCoreAsync(bool atStartup)
    {
        IReadOnlyList<BackupSet> old;
        try
        {
            old = await _history.OlderThanAsync(CleanupAge);
        }
        catch (Exception ex)
        {
            _log.Write("Alte Sicherungen nicht ermittelt", ex.Message);
            if (!atStartup)
                await _dialogs.ShowMessageAsync(DialogKind.Error, Strings.ActionError_Title, Format(Strings.DeleteOld_Failed, ex.Message));
            return;
        }

        if (old.Count == 0)
        {
            if (!atStartup)
                await _dialogs.ShowMessageAsync(DialogKind.NoOldBackups, Strings.DeleteOld_Title, Strings.DeleteOld_None);
            return;
        }

        var rows = old.Select(s => new BackupRow(s)).OrderByDescending(r => r.Set.Manifest.CreatedUtc).ToList();
        var confirm = await _dialogs.ConfirmAsync(new DialogRequest(DialogKind.ConfirmDeleteBackups, Strings.DeleteOld_Title,
            Format(Strings.DeleteOld_Message, rows.Count, Lines(rows.Select(r => r.Describe()).ToList())),
            Strings.DeleteOld_Primary, Strings.DeleteOld_Keep));
        if (!confirm.Confirmed)
        {
            _log.Write("Alte Sicherungen behalten", $"{rows.Count} angeboten");
            return;
        }
        _log.Write("Alte Sicherungen löschen bestätigt", $"{rows.Count} Sicherungen");

        var deleted = 0;
        var kept = new List<string>();
        var logLines = new List<(string Action, string Detail)>();
        using (_dialogs.ShowBusy(Strings.DeleteOld_Title, Strings.DeleteOld_Busy))
        {
            foreach (var row in rows)
            {
                var folder = row.Set.Folder;
                try
                {
                    var result = await _history.DeleteAsync(row.Set);
                    if (result.FolderRemoved)
                    {
                        deleted++;
                        logLines.Add(("Sicherung gelöscht", $"{row.ProgramName}: {folder}"));
                    }
                    else
                    {
                        logLines.Add(("Sicherung nicht vollständig gelöscht", $"{folder}: {string.Join("; ", result.Kept)}"));
                    }
                    kept.AddRange(result.Kept);
                }
                catch (Exception ex)
                {
                    kept.Add($"{folder}: {ex.Message}");
                    logLines.Add(("Sicherung nicht gelöscht", $"{folder}: {ex.Message}"));
                }
            }
            await WriteLogAsync(logLines);
        }

        var text = new StringBuilder(Format(Strings.DeleteOld_Report, deleted, rows.Count));
        AppendSection(text, Strings.DeleteOld_Kept, kept);
        await _dialogs.ShowMessageAsync(DialogKind.DeleteBackupsReport, Strings.DeleteOld_Title, text.ToString());
    }

    // ---- Text helpers ----

    private static void AppendSection(StringBuilder text, string heading, IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
            return;
        text.Append("\n\n").Append(heading).Append('\n').Append(Lines(lines));
    }

    /// <summary>Bulleted lines, at most <see cref="MaxListedLines"/>; the rest as "… and N more".</summary>
    private static string Lines(IReadOnlyList<string> lines)
    {
        var text = new StringBuilder();
        foreach (var line in lines.Take(MaxListedLines))
            text.Append("• ").Append(line).Append('\n');
        if (lines.Count > MaxListedLines)
            text.Append(Format(Strings.List_More, lines.Count - MaxListedLines)).Append('\n');
        return text.ToString().TrimEnd('\n');
    }

    private static string Format(string format, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, format, args);
}
