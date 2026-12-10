using BinBack.Core.Backup;
using BinBack.Core.Model;

namespace BinBack.App.Services;

/// <summary>Seam over <see cref="BackupService.Estimate"/> and <see cref="BackupService.Create"/>; runs off the UI thread.</summary>
public interface IBackupService
{
    Task<BackupEstimate> EstimateAsync(IReadOnlyList<Leftover> items);

    /// <summary>Throws if the backup cannot be created — then nothing may be deleted.</summary>
    Task<BackupSet> CreateAsync(string programName, IReadOnlyList<Leftover> items);
}
