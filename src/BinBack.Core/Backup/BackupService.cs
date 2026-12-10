using System.IO.Abstractions;
using System.IO.Compression;
using System.Text;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.Core.Backup;

/// <summary>Size of a planned backup and whether the user has to confirm it (spec 7.5).</summary>
/// <param name="Bytes">Sum of the file sizes to pack (registry and task exports are negligible and not counted).</param>
/// <param name="FreeBytesOnTarget">Free space on the backup drive; 0 if it cannot be determined.</param>
/// <param name="NeedsConfirmation">More than 2 GB, more than the free space, or free space unknown.</param>
public sealed record BackupEstimate(long Bytes, long FreeBytesOnTarget, bool NeedsConfirmation)
{
    /// <summary>2 GB; a backup strictly larger than this needs confirmation.</summary>
    public const long ConfirmationThresholdBytes = 2L * 1024 * 1024 * 1024;

    /// <param name="freeBytesOnTarget">Null = unknown (→ 0 and confirmation needed).</param>
    public static BackupEstimate Evaluate(long bytes, long? freeBytesOnTarget) =>
        new(bytes, freeBytesOnTarget ?? 0,
            freeBytesOnTarget is not { } free || bytes > ConfirmationThresholdBytes || bytes > free);
}

/// <summary>One backup folder and its manifest.</summary>
public sealed record BackupSet(string Folder, BackupManifest Manifest);

/// <summary>
/// Result of <see cref="BackupService.Restore"/>, as human-readable strings: file paths, registry keys
/// (<c>HKLM\…</c>), registry values (<c>HKLM\…\Key [Name]</c>, default value <c>[@]</c>) and task paths (<c>\…</c>).
/// Errors are "<c>path: reason</c>".
/// </summary>
public sealed record RestoreReport(IReadOnlyList<string> Restored, IReadOnlyList<string> Conflicts, IReadOnlyList<string> Errors);

/// <summary>
/// Result of <see cref="BackupService.Delete"/>: the deleted files (full paths, manifest last), whether the backup
/// folder itself is gone, and what was left with "<c>path: reason</c>".
/// </summary>
public sealed record BackupDeleteReport(bool FolderRemoved, IReadOnlyList<string> Deleted, IReadOnlyList<string> Kept);

/// <summary>Collects the lines of a <see cref="RestoreReport"/>.</summary>
internal sealed class RestoreLog
{
    private readonly List<string> _restored = [];
    private readonly List<string> _conflicts = [];
    private readonly List<string> _errors = [];

    public void Restored(string what) => _restored.Add(what);

    public void Conflict(string what) => _conflicts.Add(what);

    public void Error(string what, string reason) => _errors.Add($"{what}: {reason}");

    public RestoreReport ToReport() => new(_restored, _conflicts, _errors);
}

/// <summary>
/// Backup before deleting and undo (spec 7.5). One folder per operation:
/// <c>&lt;backupRoot&gt;\&lt;yyyyMMdd-HHmmss&gt;_&lt;Programm&gt;\</c> with <c>reg\NNNN.reg</c> (regedit format),
/// <c>tasks\NNNN.xml</c>, <c>files.zip</c> and <c>manifest.json</c> (written last; NNNN = position of the finding).
/// <list type="bullet">
/// <item>Registry findings are exported in the 64-bit view: a value finding only that value, a key/MSI/service finding
/// the whole key tree; services additionally get their configuration (<see cref="ServiceConfig"/>) in the manifest.</item>
/// <item>Scheduled tasks: their XML. Files/folders/shortcuts/cached MSIs: <see cref="FileBackup"/>.</item>
/// <item><see cref="LeftoverKind.InfoOnly"/> findings are never deleted and therefore skipped.</item>
/// <item>Whatever cannot be saved completely is recorded with <see cref="BackupItem.BackedUp"/> = false and a reason;
/// the backup continues.</item>
/// </list>
/// Restore never overwrites: an existing file, registry value or task is reported as a conflict and skipped; missing
/// folders and keys are created. A restored service key is read by the Service Control Manager at the next start.
/// Old backups are listed by <see cref="OlderThan"/> and deleted only one at a time by <see cref="Delete"/> (after the
/// user's confirmation).
/// <para>
/// R38: <see cref="Create"/>, <see cref="List"/>/<see cref="OlderThan"/> and <see cref="Restore"/> first require the
/// backup root to pass <see cref="ISecureFolder.EnsureSecure"/> and throw <see cref="UnsafeBackupFolderException"/>
/// otherwise. A new backup folder is created through the same check and refused if any level below the root is a
/// reparse point. Everything written into a backup folder is created through <see cref="ISecureFolder"/> with owner
/// Administrators (R41). <see cref="List"/> skips backup folders and manifests that are reparse points or not owned by
/// Administrators/SYSTEM (<see cref="TrustedOwners"/>); <see cref="Restore"/> only accepts such a folder directly below
/// the root and re-reads its manifest from there (M1). A failed <see cref="Create"/> removes its own partial folder.
/// </para>
/// <para>
/// R40: restored files, folders and links are written only through <see cref="IRestoreTarget"/>, which never follows
/// junctions or symbolic links except those recorded at backup time.
/// </para>
/// </summary>
public sealed class BackupService(IFileSystem fs, IRegistryView reg, ITaskView tasks, string backupRoot,
    ISecureFolder secureFolder, IRestoreTarget restoreTarget, TimeProvider? clock = null)
{
    public const string ManifestFileName = "manifest.json";
    public const string FilesZipName = "files.zip";
    private const int MaxProgramNameLength = 60;
    private const string FallbackProgramName = "Programm";

    /// <summary>P3: restore error for a file finding Windows would delete again at the next start.</summary>
    public const string PendingDeleteMessage =
        "beim nächsten Start zum Löschen vorgemerkt – erst nach einem Neustart wiederherstellbar";

    private const string SessionManagerKey = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager";
    private static readonly string[] PendingOperationValues = ["PendingFileRenameOperations", "PendingFileRenameOperations2"];

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly FileBackup _files = new(fs, restoreTarget);
    private readonly RegistryBackup _registry = new(reg);

    public BackupEstimate Estimate(IReadOnlyList<Leftover> items)
    {
        long bytes = 0;
        foreach (var item in items.Where(i => IsFileKind(i.Kind)))
            bytes += _files.Measure(item.Path);
        return BackupEstimate.Evaluate(bytes, FreeBytesOnTarget());
    }

    private long? FreeBytesOnTarget()
    {
        try
        {
            var root = fs.Path.GetPathRoot(fs.Path.GetFullPath(backupRoot));
            if (string.IsNullOrEmpty(root))
                return null;
            var drive = fs.DriveInfo.New(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception)
        {
            return null; // UNC path, drive not ready, …
        }
    }

    /// <summary>
    /// Creates the backup folder and saves every finding. Throws if the backup folder itself cannot be written or is
    /// unsafe (<see cref="UnsafeBackupFolderException"/>) — then nothing may be deleted.
    /// </summary>
    public BackupSet Create(string programName, IReadOnlyList<Leftover> items)
    {
        secureFolder.EnsureSecure(backupRoot);
        var folder = NewFolderPath(programName);
        var created = false;
        try
        {
            // owner Administrators + protected DACL (Windows); N5: must be new, a folder that appeared meanwhile is not ours
            created = secureFolder.CreateDirectory(folder);
            if (!created)
                throw new IOException($"Backup folder '{folder}' was created by someone else at the same time.");
            secureFolder.EnsureSecure(folder); // checks it
            if (FirstReparsePointBelowRoot(folder) is { } reparse)
                throw new UnsafeBackupFolderException(reparse, "is a junction or symbolic link");
            return Fill(folder, programName, items);
        }
        catch (Exception)
        {
            if (created)
                DeletePartialFolder(folder); // M8: no half backups (nothing has been deleted yet); N5: only our own folder
            throw;
        }
    }

    private BackupSet Fill(string folder, string programName, IReadOnlyList<Leftover> items)
    {
        var backedUp = new List<BackupItem>();
        Stream? zipStream = null;
        ZipArchive? zip = null;
        ZipArchive Zip() => zip ??= new ZipArchive(
            zipStream = secureFolder.CreateFile(fs.Path.Combine(folder, FilesZipName)), ZipArchiveMode.Create);
        var written = new Dictionary<string, BackupFileEntry>(StringComparer.Ordinal); // M3: case-sensitive folders

        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.Kind == LeftoverKind.InfoOnly)
                    continue;

                var number = (i + 1).ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
                var entry = new BackupItem
                {
                    Kind = item.Kind, Path = item.Path, ValueName = item.ValueName, Confidence = item.Confidence,
                    ReasonKey = item.ReasonKey,
                };
                backedUp.Add(item.Kind switch
                {
                    LeftoverKind.ScheduledTask => BackupTask(folder, number, entry),
                    _ when IsFileKind(item.Kind) => _files.Backup(entry, Zip, written, item.ScanAncestors), // I2
                    _ => BackupRegistry(folder, number, item, entry),
                });
            }
        }
        finally
        {
            zip?.Dispose(); // writes the central directory
            zipStream?.Dispose();
        }

        var manifest = new BackupManifest
        {
            ProgramName = programName,
            CreatedUtc = _clock.GetUtcNow().UtcDateTime,
            Items = backedUp,
        };
        WriteNewFile(fs.Path.Combine(folder, ManifestFileName), new UTF8Encoding(false).GetBytes(manifest.Serialize()));
        return new BackupSet(folder, manifest);
    }

    private void WriteNewFile(string path, byte[] content)
    {
        using var stream = secureFolder.CreateFile(path);
        stream.Write(content);
    }

    private string NewFolderPath(string programName)
    {
        var invalid = fs.Path.GetInvalidFileNameChars();
        string Clean(string s) => s.Trim().TrimEnd('.', ' '); // M6: Windows drops trailing dots and spaces
        var name = Clean(string.Concat(programName.Select(c => invalid.Contains(c) ? '_' : c)));
        if (name.Length > MaxProgramNameLength)
            name = Clean(name[..MaxProgramNameLength]);
        if (name.Length == 0)
            name = FallbackProgramName;

        var baseName = $"{_clock.GetLocalNow():yyyyMMdd-HHmmss}_{name}";
        var folder = fs.Path.Combine(backupRoot, baseName);
        for (var suffix = 2; fs.Directory.Exists(folder) || fs.File.Exists(folder); suffix++)
            folder = fs.Path.Combine(backupRoot, $"{baseName}-{suffix}");
        return folder;
    }

    /// <summary>
    /// Removes a partial backup folder of a failed <see cref="Create"/>: only a folder directly below the backup root;
    /// reparse points are removed as links, never followed. Best effort.
    /// </summary>
    private void DeletePartialFolder(string folder)
    {
        try
        {
            var root = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(backupRoot));
            var full = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(folder));
            if (!string.Equals(fs.Path.GetDirectoryName(full), root, StringComparison.OrdinalIgnoreCase)
                || (!fs.Directory.Exists(full) && !fs.File.Exists(full)))
                return;
            DeleteWithoutFollowing(full);
        }
        catch (Exception)
        {
            // leave it: List() ignores folders without a valid manifest
        }
    }

    private void DeleteWithoutFollowing(string path)
    {
        var attributes = fs.File.GetAttributes(path);
        if ((attributes & FileAttributes.Directory) == 0)
        {
            if ((attributes & FileAttributes.ReadOnly) != 0)
                fs.File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            fs.File.Delete(path);
            return;
        }
        if ((attributes & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var child in fs.Directory.EnumerateFileSystemEntries(path).ToList())
                DeleteWithoutFollowing(child);
        }
        fs.Directory.Delete(path); // a junction/link: only the link itself
    }

    /// <summary>The first level from <paramref name="path"/> up to (excluding) the backup root that is a reparse point.</summary>
    private string? FirstReparsePointBelowRoot(string path)
    {
        var root = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(backupRoot));
        var current = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(path));
        while (current.Length > root.Length && current.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
        {
            if (IsReparsePoint(current))
                return current;
            current = fs.Path.GetDirectoryName(current) ?? root;
        }
        return null;
    }

    private bool IsReparsePoint(string path)
    {
        try
        {
            return (fs.File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception)
        {
            return true; // unknown counts as unsafe
        }
    }

    /// <summary>A backup folder or manifest may be trusted: no reparse point, trusted owner (<see cref="TrustedOwners"/>).</summary>
    private bool IsTrustedEntry(string path) => !IsReparsePoint(path) && secureFolder.HasTrustedOwner(path);

    private BackupItem BackupRegistry(string folder, string number, Leftover item, BackupItem entry)
    {
        RegistrySnapshot snapshot;
        try
        {
            snapshot = _registry.Snapshot(item);
        }
        catch (Exception)
        {
            return entry with { BackedUp = false, FailureReason = BackupFailureReasons.ReadError };
        }

        string? regFile = null;
        if (snapshot.Keys.Count > 0)
        {
            regFile = $"reg/{number}.reg";
            secureFolder.CreateDirectory(fs.Path.Combine(folder, "reg"));
            using var stream = secureFolder.CreateFile(fs.Path.Combine(folder, "reg", $"{number}.reg"));
            RegFileWriter.Write(stream, snapshot.Keys);
        }

        return entry with
        {
            BackedUp = snapshot.Complete,
            FailureReason = snapshot.FailureReason,
            RegFile = regFile,
            Service = item.Kind == LeftoverKind.Service && snapshot.Keys.Count > 0 ? ServiceConfigOf(item.Path, snapshot.Keys[0]) : null,
        };
    }

    private static ServiceConfig ServiceConfigOf(string path, RegFileKey key)
    {
        object? Value(string name) =>
            key.Values.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Data;

        var name = path.TrimEnd('\\');
        name = name[(name.LastIndexOf('\\') + 1)..];
        return new ServiceConfig(name, Value("ImagePath") as string, Value("Start") as int?, Value("DependOnService") as string[]);
    }

    private BackupItem BackupTask(string folder, string number, BackupItem entry)
    {
        string? xml;
        try
        {
            xml = tasks.ExportXml(entry.Path);
        }
        catch (Exception)
        {
            xml = null;
        }
        if (xml is null)
            return entry with { BackedUp = false, FailureReason = BackupFailureReasons.TaskExportFailed };

        secureFolder.CreateDirectory(fs.Path.Combine(folder, "tasks"));
        var encoding = new UnicodeEncoding(false, true);
        WriteNewFile(fs.Path.Combine(folder, "tasks", $"{number}.xml"), [.. encoding.GetPreamble(), .. encoding.GetBytes(xml)]);
        return entry with { BackedUp = true, TaskFile = $"tasks/{number}.xml" };
    }

    private static bool IsFileKind(LeftoverKind kind) =>
        kind is LeftoverKind.Directory or LeftoverKind.File or LeftoverKind.Shortcut or LeftoverKind.CachedMsi;

    // ---- Restore ----

    /// <summary>
    /// Restores everything the backup contains, without overwriting anything. Only <see cref="BackupSet.Folder"/> is
    /// used from <paramref name="set"/>: the manifest is re-read from that (checked, normalized) folder (M1). Failures of
    /// single items end up in the report; the only exception is <see cref="UnsafeBackupFolderException"/> (unsafe root,
    /// or a folder/manifest that is not a trusted backup directly below the root) — then nothing is restored.
    /// </summary>
    public RestoreReport Restore(BackupSet set)
    {
        var (folder, manifestPath) = TrustedFolder(set);
        var log = new RestoreLog();
        if (ReadManifest(manifestPath) is not { } manifest)
        {
            log.Error(manifestPath, "invalid manifest");
            return log.ToReport();
        }

        var handledFiles = new HashSet<string>(StringComparer.Ordinal); // M3: case-sensitive folders
        var handledRegistry = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ZipArchive? zip = null;
        try
        {
            var zipPath = fs.Path.Combine(folder, FilesZipName);
            if (manifest.Items.Any(i => i.Files is { Count: > 0 }) && fs.File.Exists(zipPath))
                zip = new ZipArchive(fs.File.OpenRead(zipPath), ZipArchiveMode.Read);
        }
        catch (Exception ex)
        {
            log.Error(FilesZipName, ex.Message);
        }

        var pending = manifest.Items.Any(i => IsFileKind(i.Kind)) ? PendingOperationPaths() : [];
        using (zip)
        {
            foreach (var item in manifest.Items)
            {
                try
                {
                    if (item.Kind == LeftoverKind.InfoOnly)
                        continue;
                    if (item.Kind == LeftoverKind.ScheduledTask)
                        RestoreTask(folder, item, log);
                    else if (IsFileKind(item.Kind) && IsPendingOperationTarget(pending, item.Path))
                        log.Error(item.Path, PendingDeleteMessage); // P3: Windows would delete it again at the next start
                    else if (IsFileKind(item.Kind))
                        _files.Restore(zip, item, log, handledFiles);
                    else
                        RestoreRegistry(folder, item, log, handledRegistry);
                }
                catch (Exception ex)
                {
                    log.Error(item.Path, ex.Message);
                }
            }
        }
        return log.ToReport();
    }

    /// <summary>
    /// M1: the checked backup folder of <paramref name="set"/> (safe root, directly below it, no reparse point, trusted
    /// owner) and its trusted manifest file. Throws <see cref="UnsafeBackupFolderException"/> otherwise.
    /// </summary>
    private (string Folder, string ManifestPath) TrustedFolder(BackupSet set)
    {
        secureFolder.EnsureSecure(backupRoot);
        var root = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(backupRoot));
        var folder = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(set.Folder));
        if (!string.Equals(fs.Path.GetDirectoryName(folder), root, StringComparison.OrdinalIgnoreCase)
            || !fs.Directory.Exists(folder) || !IsTrustedEntry(folder))
            throw new UnsafeBackupFolderException(set.Folder, "not a trusted backup folder of this backup root");

        var manifestPath = fs.Path.Combine(folder, ManifestFileName);
        if (!fs.File.Exists(manifestPath) || !IsTrustedEntry(manifestPath))
            throw new UnsafeBackupFolderException(manifestPath, "manifest missing or not trusted");
        return (folder, manifestPath);
    }

    /// <summary>
    /// R44/M1: the manifest of <paramref name="set"/> as stored in its checked backup folder (like <see cref="Restore"/>;
    /// <see cref="BackupSet.Manifest"/> is ignored) — what the deletion step may rely on.
    /// </summary>
    /// <exception cref="UnsafeBackupFolderException">Root, folder or manifest not trusted.</exception>
    /// <exception cref="InvalidDataException">The manifest cannot be read or is not valid.</exception>
    internal BackupManifest ReadTrustedManifest(BackupSet set)
    {
        var (_, manifestPath) = TrustedFolder(set);
        return ReadManifest(manifestPath) ?? throw new InvalidDataException($"Invalid backup manifest: {manifestPath}");
    }

    /// <summary>
    /// P3 (review 2026-12-10): every path in the file operations Windows carries out at the next start
    /// (<c>PendingFileRenameOperations</c>, <c>…2</c>; sources and rename targets alike, <c>\??\</c> and the replace
    /// marker <c>!</c> removed). Null if the list cannot be read — then every file finding counts as affected.
    /// </summary>
    private IReadOnlyList<string>? PendingOperationPaths()
    {
        try
        {
            if (!reg.KeyExists(SessionManagerKey, RegArch.X64))
                return [];
            if (!reg.CanRead(SessionManagerKey, RegArch.X64))
                return null;

            var values = reg.GetValues(SessionManagerKey, RegArch.X64);
            var paths = new List<string>();
            foreach (var name in PendingOperationValues)
            {
                if (!values.TryGetValue(name, out var value) || value is null)
                    continue;
                if (value is not string[] entries)
                    return null;
                foreach (var entry in entries)
                {
                    var path = entry.TrimStart('!');
                    if (path.StartsWith(@"\??\", StringComparison.Ordinal))
                        path = path[4..];
                    if (path.Length > 0)
                        paths.Add(path.TrimEnd('\\'));
                }
            }
            return paths;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>True if a pending start-up operation concerns <paramref name="findingPath"/> or something inside it.</summary>
    private static bool IsPendingOperationTarget(IReadOnlyList<string>? pending, string findingPath)
    {
        if (pending is null)
            return true;
        var root = findingPath.TrimEnd('\\');
        return pending.Any(p => p.Equals(root, StringComparison.OrdinalIgnoreCase)
                                || p.StartsWith(root + @"\", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// P2 (review 2026-12-10): true if the registry finding <paramref name="item"/> of <paramref name="set"/> now holds
    /// exactly what its <c>.reg</c> backup holds (compared in the normalized <c>.reg</c> form), or no longer exists.
    /// False on any difference, an incomplete read or any error — the caller then keeps the finding, so a key, subkey
    /// or value written after the backup is never deleted unsaved.
    /// </summary>
    internal bool RegistryMatchesBackup(BackupSet set, BackupItem item)
    {
        try
        {
            var now = _registry.Snapshot(new Leftover(item.Kind, item.Path, item.ValueName, item.Confidence, item.ReasonKey));
            if (now.FailureReason == BackupFailureReasons.NotFound)
                return true; // gone meanwhile: nothing left that could be lost
            if (!now.Complete || item.RegFile is null)
                return false;

            var (folder, _) = TrustedFolder(set);
            if (BackupFilePath(folder, item.RegFile) is not { } path)
                return false;
            var saved = RegFileReader.Parse(fs.File.ReadAllText(path));
            return string.Equals(RegFileWriter.Format(saved), RegFileWriter.Format(now.Keys), StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void RestoreRegistry(string folder, BackupItem item, RestoreLog log, HashSet<string> handled)
    {
        if (item.RegFile is null)
        {
            if (item.FailureReason != BackupFailureReasons.NotFound) // did not exist: nothing was deleted
                log.Error(item.Path, $"not in the backup ({item.FailureReason})");
            return;
        }
        if (BackupFilePath(folder, item.RegFile) is not { } path)
        {
            log.Error(item.Path, $"invalid file name '{item.RegFile}'");
            return;
        }

        var keys = RegFileReader.Parse(fs.File.ReadAllText(path));
        _registry.Restore(keys, item, log, handled);
    }

    private void RestoreTask(string folder, BackupItem item, RestoreLog log)
    {
        if (item.TaskFile is null)
        {
            if (item.FailureReason != BackupFailureReasons.NotFound)
                log.Error(item.Path, $"not in the backup ({item.FailureReason})");
            return;
        }
        if (BackupFilePath(folder, item.TaskFile) is not { } path)
        {
            log.Error(item.Path, $"invalid file name '{item.TaskFile}'");
            return;
        }

        var xml = fs.File.ReadAllText(path);
        if (tasks.ExportXml(item.Path) is not null)
            log.Conflict(item.Path);
        else if (tasks.ImportXml(item.Path, xml))
            log.Restored(item.Path);
        else
            log.Error(item.Path, "task could not be registered");
    }

    /// <summary>Absolute path of a file referenced by the manifest; null unless it is a safe relative name inside the folder.</summary>
    private string? BackupFilePath(string folder, string relative)
    {
        if (!ZipEntryNames.IsSafe(relative.Replace('\\', '/')) || relative.EndsWith('/') || relative.EndsWith('\\'))
            return null;
        return fs.Path.Combine(folder, relative.Replace('/', '\\'));
    }

    // ---- List ----

    /// <summary>
    /// All backups with a valid manifest, newest first. Broken or incomplete folders, and folders or manifests that
    /// are reparse points or not owned by Administrators/SYSTEM, are skipped.
    /// </summary>
    /// <exception cref="UnsafeBackupFolderException">The backup root is unsafe.</exception>
    public IReadOnlyList<BackupSet> List()
    {
        secureFolder.EnsureSecure(backupRoot);
        var result = new List<BackupSet>();
        IEnumerable<string> folders;
        try
        {
            if (!fs.Directory.Exists(backupRoot))
                return result;
            folders = fs.Directory.EnumerateDirectories(backupRoot).ToList();
        }
        catch (Exception)
        {
            return result;
        }

        foreach (var folder in folders)
        {
            try
            {
                var path = fs.Path.Combine(folder, ManifestFileName);
                if (IsTrustedEntry(folder) && fs.File.Exists(path) && IsTrustedEntry(path) && ReadManifest(path) is { } manifest)
                    result.Add(new BackupSet(folder, manifest));
            }
            catch (Exception)
            {
                // unreadable folder or manifest: not a usable backup
            }
        }

        return result
            .OrderByDescending(s => s.Manifest.CreatedUtc)
            .ThenByDescending(s => s.Folder, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private BackupManifest? ReadManifest(string path)
    {
        try
        {
            return BackupManifest.Deserialize(fs.File.ReadAllText(path, Encoding.UTF8));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Backups whose manifest creation time is more than <paramref name="age"/> before now.</summary>
    public IReadOnlyList<BackupSet> OlderThan(TimeSpan age)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        return List().Where(s => now - DateTime.SpecifyKind(s.Manifest.CreatedUtc, DateTimeKind.Utc) > age).ToList();
    }

    // ---- Delete ----

    private const string RegFolderName = "reg";
    private const string TasksFolderName = "tasks";

    /// <summary>
    /// Permanently deletes one backup (the caller has the user's confirmation). Only <see cref="BackupSet.Folder"/> is
    /// used; it must be a direct child of the safe backup root, no reparse point and owned by Administrators/SYSTEM.
    /// Only the files this service writes are deleted — <c>files.zip</c>, <c>reg\*.reg</c>, <c>tasks\*.xml</c> and, last
    /// and only if all of those are gone, <c>manifest.json</c> (so a partly failed deletion stays listed and can be
    /// retried) — then the emptied <c>reg</c>/<c>tasks</c> folders and the backup folder, each non-recursively.
    /// Anything else stays where it is, together with the folders containing it, and is reported in
    /// <see cref="BackupDeleteReport.Kept"/>.
    /// </summary>
    /// <exception cref="UnsafeBackupFolderException">The root or the folder is not trusted, or an entry in the folder
    /// (file or subfolder) is a reparse point — then nothing is deleted.</exception>
    public BackupDeleteReport Delete(BackupSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        secureFolder.EnsureSecure(backupRoot);
        var root = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(backupRoot));
        var folder = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(set.Folder));
        if (!string.Equals(fs.Path.GetDirectoryName(folder), root, StringComparison.OrdinalIgnoreCase)
            || !fs.Directory.Exists(folder) || !IsTrustedEntry(folder))
            throw new UnsafeBackupFolderException(set.Folder, "not a trusted backup folder of this backup root");

        // Plan first: no deletion starts while anything in the folder is a link.
        var files = new List<string>();
        string? manifest = null;
        var subfolders = new List<string>();
        var kept = new List<string>();
        foreach (var entry in EntriesWithoutLinks(folder))
        {
            var name = fs.Path.GetFileName(entry);
            if (fs.Directory.Exists(entry))
            {
                var extension = name.Equals(RegFolderName, StringComparison.OrdinalIgnoreCase) ? ".reg"
                    : name.Equals(TasksFolderName, StringComparison.OrdinalIgnoreCase) ? ".xml"
                    : null;
                if (extension is null)
                {
                    kept.Add($"{entry}: unexpected folder");
                    continue;
                }
                subfolders.Add(entry);
                foreach (var child in EntriesWithoutLinks(entry))
                {
                    if (!fs.Directory.Exists(child) && fs.Path.GetExtension(child).Equals(extension, StringComparison.OrdinalIgnoreCase))
                        files.Add(child);
                    else
                        kept.Add($"{child}: unexpected entry");
                }
            }
            else if (name.Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase))
                manifest = entry;
            else if (name.Equals(FilesZipName, StringComparison.OrdinalIgnoreCase))
                files.Add(entry);
            else
                kept.Add($"{entry}: unexpected file");
        }

        var deleted = new List<string>();
        var failed = false;
        foreach (var file in files)
            failed |= !TryDeleteFile(file, deleted, kept);
        if (manifest is not null)
        {
            if (failed)
                kept.Add($"{manifest}: kept because other files of the backup could not be deleted");
            else
                TryDeleteFile(manifest, deleted, kept);
        }

        foreach (var subfolder in subfolders)
            TryRemoveEmptyFolder(subfolder, kept);
        var removed = TryRemoveEmptyFolder(folder, kept);
        return new BackupDeleteReport(removed, deleted, kept);
    }

    private bool TryDeleteFile(string file, List<string> deleted, List<string> kept)
    {
        try
        {
            fs.File.Delete(file); // no reparse point (checked above): deletes the file itself
            deleted.Add(file);
            return true;
        }
        catch (Exception ex)
        {
            kept.Add($"{file}: {ex.Message}");
            return false;
        }
    }

    /// <summary>The entries directly in <paramref name="folder"/>; throws if one of them is a reparse point.</summary>
    private List<string> EntriesWithoutLinks(string folder)
    {
        var entries = fs.Directory.EnumerateFileSystemEntries(folder).ToList();
        foreach (var entry in entries)
        {
            if (IsReparsePoint(entry))
                throw new UnsafeBackupFolderException(entry, "is a junction or symbolic link");
        }
        return entries;
    }

    private bool TryRemoveEmptyFolder(string folder, List<string> kept)
    {
        try
        {
            if (fs.Directory.EnumerateFileSystemEntries(folder).Any())
            {
                kept.Add($"{folder}: not empty");
                return false;
            }
            fs.Directory.Delete(folder); // non-recursive
            return true;
        }
        catch (Exception ex)
        {
            kept.Add($"{folder}: {ex.Message}");
            return false;
        }
    }
}
