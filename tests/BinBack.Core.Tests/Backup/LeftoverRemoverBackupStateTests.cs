using BinBack.Core.Backup;
using BinBack.Core.Model;
using BinBack.Core.Scan;

namespace BinBack.Core.Tests.Backup;

public class LeftoverRemoverBackupStateTests
{
    [Fact]
    public void Needs_confirmation_without_backup_follows_the_remover_rules()
    {
        var manifest = new BackupManifest
        {
            Items =
            [
                // first failing file vanished, a later one is locked: incomplete
                new BackupItem
                {
                    Kind = LeftoverKind.Directory, Path = @"C:\App\Mixed", BackedUp = false,
                    FailureReason = BackupFailureReasons.NotFound,
                    Files =
                    [
                        File(@"C:\App\Mixed", true),
                        File(@"C:\App\Mixed\gone.txt", false, BackupFailureReasons.NotFound),
                        File(@"C:\App\Mixed\locked.dll", false, BackupFailureReasons.Locked),
                    ],
                },
                // only vanished files: complete
                new BackupItem
                {
                    Kind = LeftoverKind.Directory, Path = @"C:\App\Vanished", BackedUp = false,
                    FailureReason = BackupFailureReasons.NotFound,
                    Files = [File(@"C:\App\Vanished", true), File(@"C:\App\Vanished\gone.txt", false, BackupFailureReasons.NotFound)],
                },
                // did not exist at backup time
                new BackupItem
                {
                    Kind = LeftoverKind.Directory, Path = @"C:\App\Missing", BackedUp = false,
                    FailureReason = BackupFailureReasons.NotFound,
                },
                new BackupItem
                {
                    Kind = LeftoverKind.RegistryKey, Path = @"HKLM\SOFTWARE\App", BackedUp = false,
                    FailureReason = BackupFailureReasons.AccessDenied,
                },
                new BackupItem { Kind = LeftoverKind.Directory, Path = @"C:\App\Saved", BackedUp = true },
            ],
        };

        Assert.True(LeftoverRemover.NeedsConfirmationWithoutBackup(manifest, Dir(@"c:\app\mixed\"), out var reason));
        Assert.Equal(BackupFailureReasons.Locked, reason);
        Assert.True(LeftoverRemover.NeedsConfirmationWithoutBackup(manifest,
            new Leftover(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\App", null, Confidence.Safe, ScanReasonKeys.ExactNameKey),
            out reason));
        Assert.Equal(BackupFailureReasons.AccessDenied, reason);
        Assert.False(LeftoverRemover.NeedsConfirmationWithoutBackup(manifest, Dir(@"C:\App\Vanished"), out _));
        Assert.False(LeftoverRemover.NeedsConfirmationWithoutBackup(manifest, Dir(@"C:\App\Missing"), out _));
        Assert.False(LeftoverRemover.NeedsConfirmationWithoutBackup(manifest, Dir(@"C:\App\Saved"), out _));
        Assert.False(LeftoverRemover.NeedsConfirmationWithoutBackup(manifest, Dir(@"C:\App\Other"), out _));
    }

    private static BackupFileEntry File(string path, bool backedUp, string? reason = null) =>
        new() { Path = path, BackedUp = backedUp, FailureReason = reason };

    private static Leftover Dir(string path) =>
        new(LeftoverKind.Directory, path, null, Confidence.Safe, ScanReasonKeys.InInstallFolder);
}
