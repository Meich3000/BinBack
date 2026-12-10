using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using BinBack.App.Resources;
using BinBack.App.Services;
using BinBack.Core.Platform;
using BinBack.Core.Settings;

namespace BinBack.App.ViewModels;

/// <summary>
/// Page "Einstellungen": the two settings (restore point, silent uninstall by default), saved on every change through
/// <see cref="ISettingsStore"/> (off the UI thread, one save at a time); the data folders (read-only), version, license
/// and source repository. A failed save is reported and the toggles show the stored values again.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsStore _store;
    private readonly IDialogService _dialogs;
    private readonly ActionLog _log;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private bool _applying;

    public SettingsViewModel(ISettingsStore store, IDialogService dialogs, ActionLog log, string backupFolder, string logFolder)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(log);
        _store = store;
        _dialogs = dialogs;
        _log = log;
        BackupFolder = backupFolder;
        LogFolder = logFolder;
    }

    [ObservableProperty]
    public partial bool CreateRestorePoint { get; set; }

    [ObservableProperty]
    public partial bool SilentByDefault { get; set; }

    public string BackupFolder { get; }

    public string LogFolder { get; }

    /// <summary>Product version of the app (without build metadata).</summary>
    public string Version { get; } = ReadVersion();

    public string License => Strings.Settings_LicenseValue;

    public string RepositoryUrl => Strings.Settings_RepositoryUrl;

    /// <summary>Third-party notices and the GPL text, read from the EXE on first use (about 260 KB).</summary>
    public string LicenseTexts => _licenseTexts.Value;

    private readonly Lazy<string> _licenseTexts = new(Services.LicenseTexts.Load);

    /// <summary>The last save started by a toggle (completed if none).</summary>
    internal Task PendingSave { get; private set; } = Task.CompletedTask;

    /// <summary>Shows the stored settings (read off the UI thread).</summary>
    public async Task LoadAsync()
    {
        await _saveGate.WaitAsync(); // after a running save
        try
        {
            Apply(await Task.Run(_store.Load));
        }
        finally
        {
            _saveGate.Release();
        }
    }

    partial void OnCreateRestorePointChanged(bool value) => SaveOnChange();

    partial void OnSilentByDefaultChanged(bool value) => SaveOnChange();

    private void SaveOnChange()
    {
        if (!_applying)
            PendingSave = SaveAsync();
    }

    private async Task SaveAsync()
    {
        await _saveGate.WaitAsync();
        try
        {
            // the values at the time this save runs: a later toggle is never overwritten by an earlier one
            var settings = new AppSettings { CreateRestorePoint = CreateRestorePoint, SilentByDefault = SilentByDefault };
            if (await Task.Run(() => _store.Save(settings)))
                return;

            try
            {
                await _dialogs.ShowMessageAsync(DialogKind.SettingsSaveFailed, Strings.Settings_SaveFailed_Title,
                    Strings.Settings_SaveFailed_Message);
            }
            catch (Exception ex)
            {
                // this save is not awaited by anyone: never let the dialog fault it
                _log.Write("Einstellungen: Meldung nicht anzeigbar", ex.Message);
            }
            Apply(await Task.Run(_store.Load)); // Load never throws
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private void Apply(AppSettings settings)
    {
        _applying = true;
        try
        {
            CreateRestorePoint = settings.CreateRestorePoint;
            SilentByDefault = settings.SilentByDefault;
        }
        finally
        {
            _applying = false;
        }
    }

    private static string ReadVersion()
    {
        var assembly = typeof(SettingsViewModel).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? assembly.GetName().Version?.ToString()
                      ?? "";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus >= 0 ? version[..plus] : version;
    }
}
