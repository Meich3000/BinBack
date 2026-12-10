using BinBack.Core.Backup;

namespace BinBack.App.Services;

/// <summary>
/// Seam over <see cref="BackupService.List"/>, <see cref="BackupService.OlderThan"/>, <see cref="BackupService.Restore"/>
/// and <see cref="BackupService.Delete"/> for the history page; every call runs off the UI thread. Errors (e.g.
/// <see cref="BinBack.Core.Platform.UnsafeBackupFolderException"/>) surface through the returned task.
/// </summary>
public interface IBackupHistory
{
    Task<IReadOnlyList<BackupSet>> ListAsync();

    Task<IReadOnlyList<BackupSet>> OlderThanAsync(TimeSpan age);

    Task<RestoreReport> RestoreAsync(BackupSet set);

    Task<BackupDeleteReport> DeleteAsync(BackupSet set);
}
