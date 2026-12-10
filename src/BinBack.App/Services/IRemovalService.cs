using BinBack.Core.Backup;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.App.Services;

/// <summary>Seam over <see cref="LeftoverRemover.Remove"/>; runs off the UI thread.</summary>
public interface IRemovalService
{
    /// <param name="user">Session user the findings were scanned for (protection rules use the user's folders).</param>
    Task<IReadOnlyList<RemovalResult>> RemoveAsync(IReadOnlyList<Leftover> items, BackupSet backup,
        IReadOnlyCollection<Leftover> confirmedWithoutBackup, SessionUser user);
}
