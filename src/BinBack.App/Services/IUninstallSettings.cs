using BinBack.Core.Settings;

namespace BinBack.App.Services;

/// <summary>
/// Settings the uninstall flow reads once at the start of each flow (changed on the settings page):
/// <see cref="AppSettings.CreateRestorePoint"/> (spec §7.2 step 2) and <see cref="AppSettings.SilentByDefault"/>
/// (default of the "Still deinstallieren" option). Both default to off.
/// </summary>
public interface IUninstallSettings
{
    /// <summary>The current settings, read off the UI thread; never fails (defaults instead).</summary>
    Task<AppSettings> LoadAsync();
}

/// <summary>
/// The stored settings (<see cref="ISettingsStore"/>), so a flow uses what the settings page saved last. Untrusted or
/// broken settings read as the defaults (off).
/// </summary>
public sealed class StoredUninstallSettings(ISettingsStore store) : IUninstallSettings
{
    public Task<AppSettings> LoadAsync() => Task.Run(store.Load);
}
