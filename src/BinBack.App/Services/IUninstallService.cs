using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Scan;
using BinBack.Core.Uninstall;

namespace BinBack.App.Services;

/// <summary>
/// Everything collected about a program BEFORE its uninstaller runs (spec §7.3: the Uninstall entry is gone afterwards).
/// </summary>
/// <param name="Context">Scan context from the program list snapshot (install folder, other programs, services, cached MSI).</param>
/// <param name="WritableUninstallerPath">
/// Machine-scope programs only: the uninstaller executable if it — or a folder on its path — can be changed by
/// non-administrators (it would run elevated); null otherwise.
/// </param>
public sealed record UninstallPreparation(ScanContext Context, string? WritableUninstallerPath);

/// <summary>Seam over <see cref="UninstallRunner"/> and <see cref="ForcedRemovalPlanner"/>; all work runs off the UI thread.</summary>
public interface IUninstallService
{
    /// <summary>Collects the identifiers from <paramref name="population"/> (never re-reads the registry for the program).</summary>
    Task<UninstallPreparation> PrepareAsync(InstalledProgram program, ProgramSnapshot population);

    /// <summary><see cref="UninstallRunner.RunAsync"/>.</summary>
    Task<UninstallResult> RunAsync(InstalledProgram program, bool silent, SessionUser user, CancellationToken stopWaiting,
        IProgress<string>? progress);

    /// <summary><see cref="ForcedRemovalPlanner.PrepareAsync"/>; stops services/processes and calls the MSI API.</summary>
    /// <exception cref="ForcedRemovalBlockedException">Fremd-Admin-Fall.</exception>
    Task<ForcedPlan> PrepareForcedAsync(InstalledProgram program, ScanContext context);
}
