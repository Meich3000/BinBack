using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using BinBack.App.Resources;
using BinBack.App.Services;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.App.ViewModels;

/// <summary>Which programs a list shows: everything (page "Programme") or only Store apps (page "Store-Apps").</summary>
public enum ProgramListMode { All, StoreOnly }

/// <summary>
/// Program list (spec §7.1): loads the inventory off the UI thread, filters by search text and the
/// "Systemeinträge anzeigen" switch, and starts uninstall/forced removal through <see cref="IProgramActions"/>.
/// </summary>
public sealed partial class ProgramsViewModel : ObservableObject
{
    private const int IconBatchSize = 16;

    private readonly IProgramSource _source;
    private readonly IIconProvider _icons;
    private readonly IProgramActions _actions;
    private readonly IProgramDetailsSource _details;
    private readonly IShellLauncher _shell;
    private List<ProgramRow> _allRows = [];
    private int _loadGeneration;
    private int _detailsGeneration;
    private bool _filtering;

    public ProgramsViewModel(IProgramSource source, IIconProvider icons, IProgramActions actions,
        IProgramDetailsSource details, IShellLauncher shell, ProgramListMode mode)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(icons);
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(details);
        ArgumentNullException.ThrowIfNull(shell);
        _source = source;
        _icons = icons;
        _actions = actions;
        _details = details;
        _shell = shell;
        Mode = mode;
    }

    public ProgramListMode Mode { get; }

    /// <summary>The visible (filtered) rows, sorted by name.</summary>
    public ObservableCollection<ProgramRow> Rows { get; } = [];

    /// <summary>Case-insensitive substring of name or publisher; blank = no filter.</summary>
    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    /// <summary>Also show system components and updates/patches (hidden by default).</summary>
    [ObservableProperty]
    public partial bool ShowSystemEntries { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(ActionBlockedReason), nameof(ForceBlockedReason))]
    [NotifyCanExecuteChangedFor(nameof(UninstallCommand), nameof(ForceRemoveCommand), nameof(OpenRegistryCommand))]
    public partial ProgramRow? Selected { get; set; }

    /// <summary>Detail area: all values of the Uninstall key, or the package fields of a Store app.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<DetailValue> DetailValues { get; set; } = [];

    /// <summary>Why the registry values of the selection could not be read; null otherwise.</summary>
    [ObservableProperty]
    public partial string? DetailValuesError { get; set; }

    /// <summary>The selection's install folder if it may be opened (<see cref="IShellLauncher.ResolveOpenableFolder"/>).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenFolderCommand))]
    public partial string? OpenableFolder { get; set; }

    /// <summary>The detail load started by the last selection change (awaited by tests).</summary>
    internal Task DetailsLoading { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorTitle { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; set; }

    /// <summary>Session user of the last successful load (null before); needed by the uninstall flows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsForeignAdmin), nameof(ForeignAdminMessage))]
    public partial SessionUser? SessionUser { get; set; }

    /// <summary>True once a load has finished successfully (pages load lazily on first navigation).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial bool HasLoaded { get; set; }

    public bool HasError
    {
        get => ErrorMessage is not null;
        set
        {
            if (!value)
                ClearError(); // InfoBar closed by the user
        }
    }

    public bool HasSelection => Selected is not null;

    /// <summary>Why the selection cannot be uninstalled/removed (row blocked, or no backups possible); null otherwise.</summary>
    public string? ActionBlockedReason => Selected is null ? null : Selected.BlockedReason ?? _actions.UnavailableReason;

    /// <summary>
    /// Tooltip of "Erzwungen entfernen": <see cref="ActionBlockedReason"/>, else for an intact entry that forced removal
    /// is only for broken entries (R63; after a failed uninstall it is offered by the flow); null if possible.
    /// </summary>
    public string? ForceBlockedReason => Selected is null
        ? null
        : ActionBlockedReason ?? (Selected.IsBroken ? null : Strings.BlockedReason_ForceOnlyBroken);

    public bool IsEmpty => HasLoaded && !IsLoading && Rows.Count == 0;

    /// <summary>Banner: the tool runs under another admin account than the signed-in user.</summary>
    public bool IsForeignAdmin => SessionUser?.IsForeignAdmin == true;

    public string ForeignAdminMessage => SessionUser is { IsForeignAdmin: true } user
        ? string.Format(CultureInfo.CurrentCulture, Strings.ForeignAdmin_Message, user.AccountName)
        : "";

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnShowSystemEntriesChanged(bool value) => ApplyFilter();

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));

    partial void OnSelectedChanged(ProgramRow? value)
    {
        if (!_filtering)
            DetailsLoading = LoadDetailsAsync(value);
    }

    /// <summary>
    /// Registry values and the openable folder are read on the thread pool; a later selection discards an earlier
    /// result. Store rows show their package fields (no registry key).
    /// </summary>
    private async Task LoadDetailsAsync(ProgramRow? row)
    {
        var generation = ++_detailsGeneration;
        DetailValues = [];
        DetailValuesError = null;
        OpenableFolder = null;
        if (row is null)
            return;

        var program = row.Program;
        var isStore = program.Kind == ProgramKind.Store;
        if (isStore)
            DetailValues = PackageFields(program);

        var (values, error, folder) = await Task.Run(() =>
        {
            string? openable;
            try
            {
                openable = _shell.ResolveOpenableFolder(program.InstallLocation);
            }
            catch (Exception)
            {
                openable = null;
            }

            if (isStore)
                return ((IReadOnlyList<DetailValue>?)null, (string?)null, openable);
            try
            {
                return (_details.Load(program), null, openable);
            }
            catch (Exception ex)
            {
                return (null, ex.Message, openable);
            }
        });

        if (generation != _detailsGeneration)
            return;
        if (values is not null)
            DetailValues = values;
        if (error is not null)
            DetailValuesError = string.Format(CultureInfo.CurrentCulture, Strings.Detail_ValuesError, error);
        OpenableFolder = folder;
    }

    private static List<DetailValue> PackageFields(InstalledProgram program) =>
        new (string Name, string? Data)[]
            {
                (Strings.Detail_PackageFullName, program.PackageFullName),
                (Strings.Detail_PackageFamilyName, program.PackageFamilyName),
                (Strings.Column_Publisher, program.Publisher),
                (Strings.Column_Version, program.Version),
                (Strings.Detail_InstallLocation, program.InstallLocation),
                (Strings.Column_Date, program.InstallDate?.ToString("d", CultureInfo.CurrentCulture)),
            }
            .Where(f => !string.IsNullOrWhiteSpace(f.Data))
            .Select(f => new DetailValue(f.Name, "", f.Data!))
            .ToList();

    private bool CanOpenFolder() => OpenableFolder is not null;

    private bool CanOpenRegistry() =>
        Selected?.Program is { Kind: not ProgramKind.Store } p && !string.IsNullOrWhiteSpace(p.RegistryKeyPath);

    [RelayCommand(CanExecute = nameof(CanOpenFolder))]
    private Task OpenFolderAsync() =>
        OpenableFolder is { } folder ? RunShellAsync(() => _shell.OpenFolder(folder)) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanOpenRegistry))]
    private Task OpenRegistryAsync()
    {
        if (!CanOpenRegistry() || Selected?.Program is not { } program)
            return Task.CompletedTask;
        var location = RegeditPath.For(program.RegistryKeyPath, program.Arch);
        return RunShellAsync(() => _shell.OpenRegistryKey(location));
    }

    /// <summary>Registry write and process start run on the thread pool, never on the dispatcher.</summary>
    private async Task RunShellAsync(Action action)
    {
        ClearError();
        try
        {
            await Task.Run(action);
        }
        catch (Exception ex)
        {
            ShowError(Strings.ActionError_Title, ex);
        }
    }

    /// <summary>Loads the list once (first navigation); later loads only through <see cref="RefreshCommand"/>.</summary>
    public Task EnsureLoadedAsync() =>
        HasLoaded || RefreshCommand.IsRunning ? Task.CompletedTask : RefreshCommand.ExecuteAsync(null);

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var generation = ++_loadGeneration;
        IsLoading = true;
        ClearError();
        try
        {
            var snapshot = await _source.LoadAsync();
            SessionUser = snapshot.User;
            _allRows = BuildRows(snapshot);
            ApplyFilter();
            HasLoaded = true;
            _ = LoadIconsAsync(_allRows, generation);
        }
        catch (Exception ex)
        {
            ShowError(Strings.LoadError_Title, ex);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private bool CanUninstallSelected() => Selected?.CanUninstall == true && _actions.UnavailableReason is null;

    private bool CanForceSelected() => Selected?.CanForce == true && _actions.UnavailableReason is null;

    [RelayCommand(CanExecute = nameof(CanUninstallSelected))]
    private Task UninstallAsync() => RunActionAsync(_actions.UninstallAsync, r => r.CanUninstall);

    [RelayCommand(CanExecute = nameof(CanForceSelected))]
    private Task ForceRemoveAsync() => RunActionAsync(_actions.ForceRemoveAsync, r => r.CanForce);

    /// <summary>Runs a flow for the selection; reloads the list afterwards if the flow says the system may have changed.</summary>
    private async Task RunActionAsync(Func<ProgramRow, Task<bool>> action, Func<ProgramRow, bool> allowed)
    {
        // re-checked: the command may have been invoked without CanExecute
        if (Selected is not { } row || !allowed(row) || _actions.UnavailableReason is not null)
            return;
        ClearError();
        bool changed;
        Exception? error = null;
        try
        {
            changed = await action(row);
        }
        catch (Exception ex)
        {
            error = ex;
            changed = true; // unknown how far the flow got
        }
        if (changed)
            await RefreshAsync();
        if (error is not null)
            ShowError(Strings.ActionError_Title, error); // after the reload, which clears earlier errors
    }

    private List<ProgramRow> BuildRows(ProgramSnapshot snapshot)
    {
        var user = snapshot.User;
        var blockedReason = user.IsForeignAdmin
            ? string.Format(CultureInfo.CurrentCulture, Strings.BlockedReason_ForeignAdmin, user.AccountName)
            : null;

        var rows = snapshot.Programs
            .Where(p => Mode == ProgramListMode.All || p.Kind == ProgramKind.Store)
            .Select(p => new ProgramRow(p, p.Scope == ProgramScope.User ? blockedReason : null))
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        LinkBundles(rows);
        return rows;
    }

    /// <summary>Bundle rows list their chained MSI packages, chained MSI rows name their bundle(s) (spec §7.1).</summary>
    private static void LinkBundles(List<ProgramRow> rows)
    {
        // C1: chained codes are machine MSIs; a per-user entry with the same (user-controlled) code is not one of them
        var byProductCode = rows
            .Where(r => r.Program.ProductCode is not null && r.Program.Scope == ProgramScope.Machine)
            .ToLookup(r => r.Program.ProductCode!, StringComparer.OrdinalIgnoreCase);

        var bundlesOf = new Dictionary<ProgramRow, List<string>>();
        foreach (var bundle in rows.Where(r => r.Program.ChainedProductCodes.Count > 0))
        {
            var names = new List<string>();
            foreach (var code in bundle.Program.ChainedProductCodes)
            {
                var chained = byProductCode[code].ToList();
                if (chained.Count == 0)
                {
                    names.Add(code);
                    continue;
                }
                foreach (var row in chained)
                {
                    names.Add(row.Name);
                    if (!bundlesOf.TryGetValue(row, out var list))
                        bundlesOf[row] = list = [];
                    list.Add(bundle.Name);
                }
            }
            bundle.ChainedPackages = string.Join(", ", names.Distinct(StringComparer.Ordinal));
        }

        foreach (var (row, bundles) in bundlesOf)
            row.BelongsTo = string.Join(", ", bundles.Distinct(StringComparer.Ordinal));
    }

    private void ApplyFilter()
    {
        var search = SearchText.Trim();
        var visible = _allRows.Where(r =>
            (ShowSystemEntries || !r.IsSystemEntry)
            && (search.Length == 0
                || r.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase)
                || r.Publisher.Contains(search, StringComparison.CurrentCultureIgnoreCase)));

        // Rows.Clear() makes the DataGrid push Selected = null through the TwoWay binding; while rebuilding, selection
        // changes do not reload the details, so a search keystroke that keeps the selected row visible costs no reload.
        var selected = Selected;
        _filtering = true;
        try
        {
            Rows.Clear();
            foreach (var row in visible)
                Rows.Add(row);
            Selected = selected is not null && Rows.Contains(selected) ? selected : null;
        }
        finally
        {
            _filtering = false;
        }
        if (!ReferenceEquals(Selected, selected))
            DetailsLoading = LoadDetailsAsync(Selected);
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>
    /// Icons are extracted on the thread pool in small batches and assigned on the caller's (UI) context; a newer load
    /// stops an older one. Failures only leave the default glyph.
    /// </summary>
    private async Task LoadIconsAsync(IReadOnlyList<ProgramRow> rows, int generation)
    {
        try
        {
            for (var start = 0; start < rows.Count && generation == _loadGeneration; start += IconBatchSize)
            {
                var batch = rows.Skip(start).Take(IconBatchSize).ToList();
                var icons = await Task.Run(() => batch.Select(r => _icons.Load(r.Program.DisplayIcon)).ToList());
                if (generation != _loadGeneration)
                    return;
                for (var i = 0; i < batch.Count; i++)
                    batch[i].Icon = icons[i];
            }
        }
        catch (Exception)
        {
            // cosmetic only
        }
    }

    private void ShowError(string title, Exception ex)
    {
        ErrorTitle = title;
        ErrorMessage = ex.Message;
    }

    private void ClearError()
    {
        ErrorTitle = null;
        ErrorMessage = null;
    }
}
