using BinBack.App.ViewModels;

namespace BinBack.App.Services;

/// <summary>Uninstall and forced-removal flows started from the program list (<see cref="UninstallFlowViewModel"/>).</summary>
public interface IProgramActions
{
    /// <summary>
    /// Why no uninstall/forced removal is possible at all (e.g. backups unavailable, R38); null if they are possible.
    /// </summary>
    string? UnavailableReason { get; }

    /// <param name="row">The selected program (the flow re-reads the program list itself, R57).</param>
    /// <returns>True if the system or the list may have changed (the list should be reloaded).</returns>
    Task<bool> UninstallAsync(ProgramRow row);

    /// <inheritdoc cref="UninstallAsync"/>
    Task<bool> ForceRemoveAsync(ProgramRow row);
}
