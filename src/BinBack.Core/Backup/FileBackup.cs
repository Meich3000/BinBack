using System.IO.Abstractions;
using System.IO.Compression;
using System.Security;
using BinBack.Core.Platform;

namespace BinBack.Core.Backup;

/// <summary>
/// File system part of a backup: sizes, packs and restores <see cref="Model.LeftoverKind.Directory"/>/<c>File</c>/
/// <c>Shortcut</c>/<c>CachedMsi</c> findings via <c>files.zip</c>.
/// <para>
/// Review Focus 5: reparse points (junctions, symbolic links, other tags) are never followed — neither when sizing nor
/// when packing. A reparse point is recorded with its target (if readable) and no content; restore recreates it as a
/// symbolic link only if the recorded target exists.
/// </para>
/// <para>
/// R40: restore writes only through <see cref="IRestoreTarget"/> (no path-based writes, nothing that follows junctions
/// or symbolic links). The reparse points on the way to each finding are recorded at backup time
/// (<see cref="BackupItem.ReparseAncestors"/>) and are the only ones a restore may follow.
/// </para>
/// <para>
/// I2: the ancestors are recorded BEFORE anything is read and compared with the scan's record
/// (<see cref="Model.Leftover.ScanAncestors"/>); a difference (e.g. a folder swapped for a junction after the search)
/// means nothing is read and the item is <see cref="BackupFailureReasons.ChangedSinceScan"/>.
/// </para>
/// <para>
/// A file that cannot be read (locked, access denied) is recorded with <see cref="BackupFileEntry.BackedUp"/> = false
/// and the walk continues. Errors while writing the ZIP (backup target full or broken) are not caught: they abort the
/// whole backup instead of being mistaken for unreadable source files.
/// </para>
/// </summary>
internal sealed class FileBackup(IFileSystem fs, IRestoreTarget target)
{
    /// <summary>Attributes put back on restore; everything else (compression, encryption, reparse, …) is not restorable.</summary>
    private const FileAttributes RestorableAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System
                                                        | FileAttributes.Archive | FileAttributes.NotContentIndexed;

    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    /// <summary>Sum of all file sizes of the finding; reparse points are neither descended nor counted; errors count 0.</summary>
    public long Measure(string path)
    {
        long total = 0;
        var pending = new Stack<IFileSystemInfo>();
        if (Open(path) is { } root)
            pending.Push(root);

        while (pending.Count > 0)
        {
            var info = pending.Pop();
            try
            {
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (info is IDirectoryInfo dir)
                {
                    foreach (var child in dir.EnumerateFileSystemInfos())
                        pending.Push(child);
                }
                else if (info is IFileInfo file)
                {
                    total += file.Length;
                }
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                // unreadable: not counted
            }
        }
        return total;
    }

    /// <summary>
    /// Packs the finding into the ZIP (created on first use by <paramref name="zip"/>). <paramref name="written"/> maps
    /// entry names already handled in this backup to their result, so overlapping findings share one entry.
    /// </summary>
    /// <param name="scanAncestors">
    /// I2: the reparse ancestors the scan recorded for this finding (<see cref="Model.Leftover.ScanAncestors"/>), or null
    /// (not recorded: not compared). If the state now differs, nothing is read: <see cref="BackupFailureReasons.ChangedSinceScan"/>.
    /// </param>
    public BackupItem Backup(BackupItem item, Func<ZipArchive> zip, Dictionary<string, BackupFileEntry> written,
        IReadOnlyList<ReparseAncestor>? scanAncestors = null)
    {
        IReadOnlyList<ReparseAncestor> ancestors = [];
        if (fs.Path.GetDirectoryName(fs.Path.GetFullPath(item.Path)) is { } parent)
            ancestors = target.RecordAncestors(parent);
        var recorded = ancestors.Count > 0 ? ancestors : null;

        if (scanAncestors is not null && !ReparseAncestor.SameChain(scanAncestors, ancestors))
        {
            return item with
            {
                BackedUp = false, FailureReason = BackupFailureReasons.ChangedSinceScan, Files = [],
                ReparseAncestors = recorded,
            };
        }

        if (Open(item.Path) is not { } root)
            return item with { BackedUp = false, FailureReason = BackupFailureReasons.NotFound, Files = [], ReparseAncestors = recorded };

        var entries = new List<BackupFileEntry>();
        var pending = new Stack<IFileSystemInfo>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var info = pending.Pop();
            FileAttributes attributes;
            try
            {
                attributes = info.Attributes;
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                entries.Add(new BackupFileEntry { Path = info.FullName, FailureReason = Classify(ex) });
                continue;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                var target = LinkTarget(info);
                entries.Add(new BackupFileEntry
                {
                    Path = info.FullName, IsDirectory = info is IDirectoryInfo, Attributes = attributes,
                    ReparsePoint = true, LinkTarget = target, BackedUp = target is not null,
                    FailureReason = target is null ? BackupFailureReasons.ReparseTargetUnknown : null,
                });
            }
            else if (info is IDirectoryInfo dir)
            {
                entries.Add(BackupDirectory(dir, attributes, pending));
            }
            else if (info is IFileInfo file)
            {
                entries.Add(BackupFile(file, attributes, zip, written));
            }
        }

        var first = entries[0];
        var failure = entries.FirstOrDefault(e => !e.BackedUp);
        return item with
        {
            BackedUp = failure is null,
            FailureReason = failure?.FailureReason,
            ReparsePoint = first.ReparsePoint,
            LinkTarget = first.LinkTarget,
            ZipEntry = first.ReparsePoint || EntryName(first.Path) is not { } name ? null : name + (first.IsDirectory ? "/" : ""),
            Files = entries,
            ReparseAncestors = recorded,
        };
    }

    private static BackupFileEntry BackupDirectory(IDirectoryInfo dir, FileAttributes attributes, Stack<IFileSystemInfo> pending)
    {
        var entry = new BackupFileEntry
        {
            Path = dir.FullName, IsDirectory = true, Attributes = attributes, LastWriteTimeUtc = dir.LastWriteTimeUtc,
            BackedUp = true,
        };
        try
        {
            var children = dir.EnumerateFileSystemInfos().OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
            for (var i = children.Count - 1; i >= 0; i--)
                pending.Push(children[i]); // popped in name order: folder first, then its contents
            return entry;
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            return entry with { BackedUp = false, FailureReason = Classify(ex) };
        }
    }

    private BackupFileEntry BackupFile(IFileInfo file, FileAttributes attributes, Func<ZipArchive> zip,
        Dictionary<string, BackupFileEntry> written)
    {
        var entry = new BackupFileEntry
        {
            Path = file.FullName, Attributes = attributes, LastWriteTimeUtc = file.LastWriteTimeUtc, Length = file.Length,
        };
        if (EntryName(file.FullName) is not { } name)
            return entry with { FailureReason = BackupFailureReasons.ReadError };
        if (written.TryGetValue(name, out var previous))
            return entry with { BackedUp = previous.BackedUp, ZipEntry = previous.ZipEntry, FailureReason = previous.FailureReason };

        string? failure = null;
        Stream source;
        try
        {
            source = fs.File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            var failed = entry with { FailureReason = Classify(ex) };
            written[name] = failed;
            return failed;
        }

        using (source)
        {
            using var target = zip().CreateEntry(name, CompressionLevel.Optimal).Open();
            var buffer = new byte[81920];
            while (true)
            {
                int read;
                try
                {
                    read = source.Read(buffer, 0, buffer.Length);
                }
                catch (Exception ex) when (IsReadError(ex))
                {
                    failure = Classify(ex); // partial entry stays in the ZIP but is not referenced by the manifest
                    break;
                }
                if (read == 0)
                    break;
                target.Write(buffer, 0, read); // write errors (backup target) abort the backup
            }
        }

        var result = failure is null
            ? entry with { BackedUp = true, ZipEntry = name }
            : entry with { FailureReason = failure };
        written[name] = result;
        return result;
    }

    private IFileSystemInfo? Open(string path)
    {
        try
        {
            if (fs.Directory.Exists(path))
                return fs.DirectoryInfo.New(path);
            if (fs.File.Exists(path))
                return fs.FileInfo.New(path);
        }
        catch (Exception ex) when (IsReadError(ex) || ex is ArgumentException)
        {
            // invalid or unreachable path: treated as missing
        }
        return null;
    }

    private static string? EntryName(string path)
    {
        try
        {
            return ZipEntryNames.FromPath(path);
        }
        catch (ArgumentException)
        {
            return null; // not mappable (e.g. alternate data stream syntax): reported as not backed up
        }
    }

    private static string? LinkTarget(IFileSystemInfo info)
    {
        try
        {
            var target = info.LinkTarget;
            return string.IsNullOrEmpty(target) ? null : target;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsReadError(Exception ex) => ex is IOException or UnauthorizedAccessException or SecurityException;

    private static string Classify(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => BackupFailureReasons.NotFound,
        UnauthorizedAccessException or SecurityException => BackupFailureReasons.AccessDenied,
        IOException { HResult: SharingViolation or LockViolation } => BackupFailureReasons.Locked,
        _ => BackupFailureReasons.ReadError,
    };

    // ---- Restore ----

    /// <summary>
    /// Restores the entries of a file system finding. Target paths come from the manifest only and must lie within the
    /// finding's folder; ZIP entry names are only used for lookup and must pass <see cref="ZipEntryNames.IsSafe"/>.
    /// Existing files, folders-in-the-way and links are conflicts and never overwritten; existing folders are merged.
    /// All writes go through the restore target (R40), which refuses paths with junctions/symbolic links other than the
    /// recorded <see cref="BackupItem.ReparseAncestors"/>.
    /// </summary>
    public void Restore(ZipArchive? zip, BackupItem item, RestoreLog log, HashSet<string> handled)
    {
        if (item.Files is null)
            return;
        if (!fs.Path.IsPathFullyQualified(item.Path))
        {
            log.Error(item.Path, "not an absolute path");
            return;
        }

        var root = FullPath(item.Path);
        var allowed = item.ReparseAncestors ?? [];
        foreach (var entry in item.Files)
        {
            if (!fs.Path.IsPathFullyQualified(entry.Path) || !IsWithin(FullPath(entry.Path), root))
            {
                log.Error(entry.Path, "outside of the finding");
                continue;
            }

            var path = FullPath(entry.Path);
            if (!handled.Add(path))
                continue;
            try
            {
                if (entry.ReparsePoint)
                    RestoreLink(entry, path, allowed, log);
                else if (entry.IsDirectory)
                    RestoreDirectory(entry, path, allowed, log);
                else
                    RestoreFile(zip, entry, path, allowed, log);
            }
            catch (Exception ex)
            {
                log.Error(path, ex.Message);
            }
        }
    }

    /// <summary>Normalized absolute path (".." resolved) without trailing separator, except for a drive root (<c>C:\</c>).</summary>
    private string FullPath(string path)
    {
        var full = fs.Path.GetFullPath(path);
        return full.Length > 3 ? full.TrimEnd('\\') : full;
    }

    private static bool IsWithin(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root.EndsWith('\\') ? root : root + "\\", StringComparison.OrdinalIgnoreCase);

    private void RestoreDirectory(BackupFileEntry entry, string path, IReadOnlyList<ReparseAncestor> allowed, RestoreLog log)
    {
        var result = target.CreateDirectory(path, entry.Attributes & RestorableAttributes, allowed);
        if (result.Status == RestoreTargetStatus.Created)
            log.Restored(path);
        else if (result.Status != RestoreTargetStatus.AlreadyExists) // existing folder: merge
            Report(path, result, log);
    }

    private void RestoreFile(ZipArchive? zip, BackupFileEntry entry, string path, IReadOnlyList<ReparseAncestor> allowed, RestoreLog log)
    {
        if (!entry.BackedUp || entry.ZipEntry is null)
        {
            log.Error(path, $"not in the backup ({entry.FailureReason})");
            return;
        }
        if (!ZipEntryNames.IsSafe(entry.ZipEntry) || entry.ZipEntry.EndsWith('/'))
        {
            log.Error(path, $"invalid entry name '{entry.ZipEntry}'");
            return;
        }
        if (zip?.GetEntry(entry.ZipEntry) is not { } source)
        {
            log.Error(path, $"'{entry.ZipEntry}' missing in files.zip");
            return;
        }

        RestoreTargetResult result;
        using (var content = source.Open())
            result = target.CreateFile(path, content, entry.Attributes & RestorableAttributes, entry.LastWriteTimeUtc, allowed);
        if (result.Status == RestoreTargetStatus.Created)
            log.Restored(path);
        else
            Report(path, result, log);
    }

    private void RestoreLink(BackupFileEntry entry, string path, IReadOnlyList<ReparseAncestor> allowed, RestoreLog log)
    {
        if (entry.LinkTarget is not { } linkTarget)
        {
            log.Error(path, "link target unknown, cannot recreate");
            return;
        }

        // condition only (the link is created through the restore target, never followed here)
        var parent = fs.Path.GetDirectoryName(path);
        var resolved = parent is null ? null : SafePathWalker.Resolve(parent, linkTarget);
        if (resolved is null || !(entry.IsDirectory ? fs.Directory.Exists(resolved) : fs.File.Exists(resolved)))
        {
            log.Error(path, $"link target '{linkTarget}' does not exist, link not recreated");
            return;
        }

        var result = target.CreateSymbolicLink(path, linkTarget, entry.IsDirectory, allowed);
        if (result.Status == RestoreTargetStatus.Created)
            log.Restored(path);
        else
            Report(path, result, log);
    }

    private static void Report(string path, RestoreTargetResult result, RestoreLog log)
    {
        switch (result.Status)
        {
            case RestoreTargetStatus.AlreadyExists:
                log.Conflict(path);
                break;
            case RestoreTargetStatus.Conflict:
                log.Conflict(result.Detail is { } blocking && !blocking.Equals(path, StringComparison.OrdinalIgnoreCase)
                    ? $"{path} ({blocking})"
                    : path);
                break;
            default:
                log.Error(path, result.Detail ?? "refused");
                break;
        }
    }
}
