namespace BinBack.Core.Settings;

/// <summary>Loads and saves <see cref="AppSettings"/>. Neither method throws.</summary>
public interface ISettingsStore
{
    /// <summary>The stored settings; <see cref="AppSettings.Default"/> if there are none or they cannot be trusted/read.</summary>
    AppSettings Load();

    /// <summary>Replaces the stored settings. False (and logged) if they could not be written.</summary>
    bool Save(AppSettings settings);
}
