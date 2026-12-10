namespace BinBack.App.Services;

/// <summary>Detail-area actions that start Windows tools (spec §7.1: Installationsordner öffnen, in Regedit öffnen).</summary>
public interface IShellLauncher
{
    /// <summary>
    /// The normalized folder if <paramref name="installLocation"/> is an existing directory on a local fixed drive
    /// (machine variables only, no UNC, no comma — R56, final component no reparse point); otherwise null. Blocking file-system checks:
    /// call off the UI thread. Never throws.
    /// </summary>
    string? ResolveOpenableFolder(string? installLocation);

    /// <summary>Opens a folder returned by <see cref="ResolveOpenableFolder"/> in Explorer.</summary>
    void OpenFolder(string folder);

    /// <summary>
    /// Opens Regedit at <paramref name="regeditKeyPath"/> (<c>Computer\HKEY_…\…</c>, see <see cref="RegeditPath"/>) by
    /// setting Regedit's <c>LastKey</c> and starting a new Regedit instance.
    /// </summary>
    void OpenRegistryKey(string regeditKeyPath);
}
