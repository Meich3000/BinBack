namespace BinBack.App.Services;

/// <summary>Which question or message a dialog is (lets tests answer without parsing texts).</summary>
public enum DialogKind
{
    ConfirmUninstall,
    WritableUninstaller,
    RestorePointHint,
    RestorePointFailed,
    AskScan,
    StillRunning,
    AskForce,
    ConfirmForce,
    ForcedReport,
    ChainedPackages,
    NoLeftovers,
    RebootRequired,
    Cancelled,
    Blocked,
    Error,
    ConfirmDelete,
    LargeBackup,
    WithoutBackup,
    ActionsUnavailable,
    NotInstalled,
    ConfirmUndo,
    UndoReport,
    ConfirmDeleteBackups,
    DeleteBackupsReport,
    NoOldBackups,
    SettingsSaveFailed,
    ResultsUnavailable,
}

/// <summary>
/// A yes/no dialog. <paramref name="CloseText"/> = the "no" button. <see cref="OptionText"/>: optional check box (e.g.
/// "Still deinstallieren") with its initial state <see cref="OptionDefault"/>.
/// </summary>
public sealed record DialogRequest(DialogKind Kind, string Title, string Message, string PrimaryText, string CloseText)
{
    public string? OptionText { get; init; }

    public bool OptionDefault { get; init; }
}

/// <summary>Answer of a <see cref="DialogRequest"/>: primary button pressed, and the state of the check box.</summary>
public sealed record DialogAnswer(bool Confirmed, bool OptionChecked = false);

/// <summary>One entry of a selection dialog; <see cref="IsSelected"/> = initial state of its check box.</summary>
public sealed record SelectableOption(string Label, bool IsSelected);

/// <summary>A running operation shown to the user; disposing it closes the indicator.</summary>
public interface IBusyIndicator : IDisposable
{
    /// <summary>Replaces the status line (may be called from any thread).</summary>
    void Report(string text);
}

/// <summary>Content dialogs of the uninstall flow (WPF-UI <c>ContentDialog</c> in the app, fakes in tests).</summary>
public interface IDialogService
{
    Task<DialogAnswer> ConfirmAsync(DialogRequest request);

    Task ShowMessageAsync(DialogKind kind, string title, string message);

    /// <summary>Returns the indices of the options the user checked (empty if the dialog was closed).</summary>
    Task<IReadOnlyList<int>> SelectAsync(DialogRequest request, IReadOnlyList<SelectableOption> options);

    /// <summary>
    /// Shows a progress indicator. With <paramref name="stopText"/>, it has a button that calls <paramref name="onStop"/>
    /// (e.g. "Nicht mehr warten").
    /// </summary>
    IBusyIndicator ShowBusy(string title, string message, string? stopText = null, Action? onStop = null);
}
