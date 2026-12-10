using System.IO;
using BinBack.Core.Backup;
using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Platform;
using BinBack.Core.Scan;
using BinBack.Core.Uninstall;

namespace BinBack.App.Services;

// Thin adapters from the flow seams to the Core classes. Every blocking Core call runs on the thread pool.

/// <summary><see cref="IUninstallService"/> over <see cref="UninstallRunner"/>, <see cref="ScanContextBuilder"/> and the planner.</summary>
public sealed class CoreUninstallService(CoreSessionFactory sessions, UninstallRunner runner, IMsiApi msi,
    IServiceView services, INativeFileOps files) : IUninstallService
{
    public Task<UninstallPreparation> PrepareAsync(InstalledProgram program, ProgramSnapshot population) => Task.Run(() =>
    {
        var session = sessions.For(population.User);
        var context = ScanContextBuilder.Build(program, population, session.Resolver.Resolve, msi, services);
        var writable = UninstallerLocationCheck.FindWritableUninstaller(program, files, File.Exists);
        return new UninstallPreparation(context, writable);
    });

    public Task<UninstallResult> RunAsync(InstalledProgram program, bool silent, SessionUser user,
        CancellationToken stopWaiting, IProgress<string>? progress) =>
        Task.Run(() => runner.RunAsync(program, new UninstallOptions(silent), user, stopWaiting, progress));

    public Task<ForcedPlan> PrepareForcedAsync(InstalledProgram program, ScanContext context) =>
        Task.Run(() => sessions.For(context.User).Planner.PrepareAsync(program, context));
}

/// <summary><see cref="IScanService"/> over <see cref="LeftoverScanner"/>.</summary>
public sealed class CoreScanService(CoreSessionFactory sessions) : IScanService
{
    public Task<IReadOnlyList<Leftover>> ScanAsync(ScanContext context) =>
        Task.Run(() => sessions.For(context.User).Scanner.Scan(context));
}

/// <summary><see cref="IBackupService"/> over <see cref="BackupService"/>.</summary>
public sealed class CoreBackupService(BackupService backups) : IBackupService
{
    public Task<BackupEstimate> EstimateAsync(IReadOnlyList<Leftover> items) => Task.Run(() => backups.Estimate(items));

    public Task<BackupSet> CreateAsync(string programName, IReadOnlyList<Leftover> items) =>
        Task.Run(() => backups.Create(programName, items));
}

/// <summary><see cref="IBackupHistory"/> over <see cref="BackupService"/>.</summary>
public sealed class CoreBackupHistory(BackupService backups) : IBackupHistory
{
    public Task<IReadOnlyList<BackupSet>> ListAsync() => Task.Run(backups.List);

    public Task<IReadOnlyList<BackupSet>> OlderThanAsync(TimeSpan age) => Task.Run(() => backups.OlderThan(age));

    public Task<RestoreReport> RestoreAsync(BackupSet set) => Task.Run(() => backups.Restore(set));

    public Task<BackupDeleteReport> DeleteAsync(BackupSet set) => Task.Run(() => backups.Delete(set));
}

/// <summary><see cref="IRemovalService"/> over <see cref="LeftoverRemover"/>.</summary>
public sealed class CoreRemovalService(CoreSessionFactory sessions) : IRemovalService
{
    public Task<IReadOnlyList<RemovalResult>> RemoveAsync(IReadOnlyList<Leftover> items, BackupSet backup,
        IReadOnlyCollection<Leftover> confirmedWithoutBackup, SessionUser user) =>
        Task.Run(() => sessions.For(user).Remover.Remove(items, backup, confirmedWithoutBackup));
}

/// <summary><see cref="IRestorePointCreator"/> over <see cref="RestorePointService.TryCreateAsync"/>.</summary>
public sealed class CoreRestorePointCreator(RestorePointService restorePoints) : IRestorePointCreator
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<RestorePointOutcome> CreateAsync(string description)
    {
        await _gate.WaitAsync().ConfigureAwait(false); // LastError belongs to the call that just ended
        try
        {
            var result = await restorePoints.TryCreateAsync(description, CancellationToken.None).ConfigureAwait(false);
            return new RestorePointOutcome(result, result == RestorePointResult.Created ? null : restorePoints.LastError);
        }
        finally
        {
            _gate.Release();
        }
    }
}
