using System.IO.Abstractions;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Safety;
using BinBack.Core.Scan;

namespace BinBack.Core.Backup;

/// <summary>
/// Outcome of deleting one finding. <see cref="Removed"/> = gone now, or — with <see cref="PendingReboot"/> — registered
/// to be removed at the next start (files locked by a running program, a service still running). <see cref="Error"/>
/// is German text for the user (several notes separated by <c>"; "</c>); it can accompany <see cref="Removed"/> = true
/// (e.g. the service could not be stopped but was deleted). Skipped <see cref="LeftoverKind.InfoOnly"/> findings:
/// not removed, no error.
/// </summary>
public sealed record RemovalResult(Leftover Item, bool Removed, bool PendingReboot, string? Error);

/// <summary>
/// Deletes confirmed findings after their backup (spec 7.4/7.5; anti-goal 4.1). Runs elevated, so everything a standard
/// user might have prepared is distrusted.
/// <list type="number">
/// <item><b>Precondition</b> (nothing is touched otherwise): every finding except <see cref="LeftoverKind.InfoOnly"/>
/// must be in the backup's manifest (kind, path and value name, case-insensitive), and that manifest is re-read from
/// the checked backup folder (<see cref="BackupService.ReadTrustedManifest"/>, M1) — never taken from the caller's
/// object. Violations throw <see cref="InvalidOperationException"/>, <see cref="UnsafeBackupFolderException"/> or
/// <see cref="InvalidDataException"/>.</item>
/// <item><b>Per finding</b> (refusal = result with error, never an exception): <see cref="LeftoverKind.InfoOnly"/> is
/// skipped; <see cref="Leftover.Protected"/> and everything <see cref="ProtectionRules"/> protects at deletion time is
/// refused (paths with the cached MSI exception only for <see cref="LeftoverKind.CachedMsi"/>; values by
/// <see cref="ProtectionRules.IsProtectedValueKey"/>); a finding that is not completely in the backup is deleted only
/// if passed in <c>confirmedWithoutBackup</c> — and never if it did not exist at backup time. I2: a file system
/// finding whose reparse ancestors at backup time differ from the scan's record (<see cref="Leftover.ScanAncestors"/>)
/// is always refused (<see cref="ChangedSinceScanMessage"/>).</item>
/// <item><b>Order</b>: stop services → scheduled tasks → files/folders → registry values → registry keys → delete
/// services. R9 containers (<see cref="ScanReasonKeys.PublisherOnly"/>, <see cref="ScanReasonKeys.InstallFolderUnreliable"/>)
/// run after the other findings of their kind, deepest first, and are deleted only if empty then (non-recursive; a
/// registry container also only if readable and without values except an empty default value).</item>
/// <item><b>Files and folders</b> (R44): only the entries listed in the manifest, one by one through
/// <see cref="INativeFileOps.Delete"/> (pinned ancestors, links on the way only as recorded at backup time, the entry
/// opened without following it): files and links first (a junction/symbolic link is deleted as the link, never its
/// content; nothing below it is touched), then the folders bottom-up, each only if empty. Files that appeared after the
/// backup stay (<see cref="FolderNotEmptyMessage"/>).</item>
/// <item><b>Locked files</b> (R44b): registered for deletion at the next start (<see cref="INativeFileOps.MoveFileExDelayed"/>,
/// files before their folders) only if no component of the real path — the volume root, every folder below it and the
/// entry itself — is a reparse point or changeable by anyone but Administrators/SYSTEM/TrustedInstaller
/// (<see cref="INativeFileOps.IsWritableByNonAdmins"/>): the Session Manager deletes by path at boot. Otherwise
/// <see cref="LockedMessage"/>. Links are never registered. R46: an entry whose permissions deny opening it for
/// deletion is not "in use" and never registered (<see cref="NotDeletableMessage"/>).</item>
/// <item>R47: a container that is — or was at backup time — a junction/symbolic link is refused
/// (<see cref="ContainerLinkMessage"/>). M5: a cached MSI package is refused while another registered product (not
/// removed by this request) names it as its <c>LocalPackage</c>, or if that cannot be checked. M6: scheduled tasks
/// below <c>\Microsoft\</c> are protected. M7: key/MSI findings below a service key get the service's driver check.</item>
/// <item><b>Registry</b> (64-bit view; findings carry explicit <c>WOW6432Node</c> paths): a value finding deletes only
/// that value; key and MSI findings the key tree. Before deleting, no key on the path may be a registry symbolic link
/// (except the system's <c>HKLM\SYSTEM\CurrentControlSet</c>); a link or a failed check refuses the finding.</item>
/// <item><b>Services</b>: name = last segment of <c>HKLM\SYSTEM\CurrentControlSet\Services\&lt;Name&gt;</c>; refused
/// unless its <c>Type</c> is readable and not a driver (<c>Type &amp; 0xF</c> = 0). Stop failures are noted and the
/// deletion continues; <c>DeleteService</c> removes the key (marked for deletion → pending reboot); only if the service
/// does not exist but its key does, the key is deleted directly.</item>
/// </list>
/// Results are returned in the order of the request. Blocking (file system, registry, SCM, Task Scheduler): never call
/// on the UI thread.
/// </summary>
public sealed class LeftoverRemover
{
    public const string ProtectedMessage = "geschützt – nicht gelöscht";
    public const string NotBackedUpMessage = "nicht gesichert – nicht gelöscht";
    public const string NotPresentAtBackupMessage = "bei der Sicherung nicht vorhanden – nicht gelöscht";
    public const string LockedMessage = "gesperrt – bitte nach Neustart erneut entfernen";
    public const string FolderNotEmptyMessage = "Ordner nicht leer – neue Dateien seit Sicherung";
    public const string ContainerNotEmptyMessage = "nicht leer – bleibt erhalten";
    public const string RegistryLinkMessage = "Registry-Verknüpfung im Pfad – nicht gelöscht";
    public const string DriverServiceMessage = "Treiber oder unbekannter Diensttyp – nur Anzeige, nicht gelöscht";
    public const string ServiceStopFailedMessage = "Dienst konnte nicht gestoppt werden";
    public const string TaskDeleteFailedMessage = "Aufgabe konnte nicht gelöscht werden";
    public const string InvalidPathMessage = "ungültiger Pfad – nicht gelöscht";
    public const string NotDeletableMessage = "gesperrt – nicht löschbar";
    public const string ContainerLinkMessage = "Sammelordner ist eine Verknüpfung (Junction/Symlink) – nicht gelöscht";
    public const string MsiPackageInUseMessage = "Installationspaket gehört zu einem anderen Produkt – nicht gelöscht";
    public const string MsiPackageCheckFailedMessage = "Installationspaket konnte nicht geprüft werden – nicht gelöscht";
    public const string ChangedSinceScanMessage = "geändert seit der Suche – nicht gelöscht";
    public const string ChangedSinceBackupMessage = "seit der Sicherung verändert – nicht gelöscht";

    private const RegArch View = RegArch.X64;
    private const string ServicesKey = @"HKLM\SYSTEM\CurrentControlSet\Services";
    private const string SystemControlSetLink = @"HKLM\SYSTEM\CurrentControlSet";
    private const int DriverTypeMask = 0xF; // kernel, file system, adapter, recognizer drivers

    private readonly BackupService _backups;
    private readonly ProtectionRules _rules;
    private readonly IRegistryView _registry;
    private readonly ITaskView _tasks;
    private readonly IServiceControl _services;
    private readonly INativeFileOps _files;
    private readonly IFileSystem _fs;

    public LeftoverRemover(BackupService backups, ProtectionRules rules, IRegistryView registry, ITaskView tasks,
        IServiceControl services, INativeFileOps files, IFileSystem fs)
    {
        ArgumentNullException.ThrowIfNull(backups);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(fs);
        _backups = backups;
        _rules = rules;
        _registry = registry;
        _tasks = tasks;
        _services = services;
        _files = files;
        _fs = fs;
    }

    /// <param name="items">The findings the user confirmed.</param>
    /// <param name="backup">The backup created for exactly these findings; only its folder is used.</param>
    /// <param name="confirmedWithoutBackup">
    /// Findings the user separately confirmed to delete although they are not (completely) in the backup (spec 7.4/7.5
    /// "ohne Sicherung"); compared by value.
    /// </param>
    public IReadOnlyList<RemovalResult> Remove(IReadOnlyList<Leftover> items, BackupSet backup,
        IReadOnlyCollection<Leftover>? confirmedWithoutBackup = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(backup);
        var manifest = _backups.ReadTrustedManifest(backup);

        var entries = new BackupItem?[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Kind == LeftoverKind.InfoOnly)
                continue;
            entries[i] = FindInManifest(manifest, items[i]) ?? throw new InvalidOperationException(
                $"Fund nicht in der Sicherung, es wurde nichts gelöscht: {Describe(items[i])}");
        }

        // M5: registrations removed by this request do not keep a cached package alive
        var removedRegistrations = new HashSet<string>(
            items.Where(i => i.Kind == LeftoverKind.MsiRegistration).Select(i => i.Path.TrimEnd('\\')),
            StringComparer.OrdinalIgnoreCase);
        var work = new Work[items.Count];
        for (var i = 0; i < items.Count; i++)
            work[i] = Prepare(items[i], entries[i], confirmedWithoutBackup?.Contains(items[i]) == true, removedRegistrations);

        var scheduled = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // real paths registered for the reboot
        Run(work, w => w.Item.Kind == LeftoverKind.Service, StopService);
        Run(work, w => w.Item.Kind == LeftoverKind.ScheduledTask, DeleteTask);
        Run(work, w => IsFileKind(w.Item.Kind) && !w.IsContainer, w => DeleteFileFinding(w, scheduled));
        Run(Deepest(work.Where(w => IsFileKind(w.Item.Kind) && w.IsContainer)), _ => true, DeleteFolderContainer);
        Run(work, w => w.Item.Kind == LeftoverKind.RegistryValue, w => DeleteRegistryValue(w, backup));
        Run(work, w => IsKeyKind(w.Item.Kind) && !w.IsContainer, w => DeleteRegistryKey(w, backup));
        Run(Deepest(work.Where(w => IsKeyKind(w.Item.Kind) && w.IsContainer)), _ => true, DeleteKeyContainer);
        Run(work, w => w.Item.Kind == LeftoverKind.Service, w => DeleteService(w, backup));
        return work.Select(w => w.ToResult()).ToList();
    }

    // ---- preparation (no side effects) ----

    private Work Prepare(Leftover item, BackupItem? entry, bool confirmed, IReadOnlySet<string> removedRegistrations)
    {
        var work = new Work(item, entry);
        if (item.Kind == LeftoverKind.InfoOnly || entry is null)
            return work; // skipped: not removed, no error

        if (item.Protected || IsProtected(item))
            return work.Refuse(ProtectedMessage);
        if (ChangedSinceScan(item, entry))
            return work.Refuse(ChangedSinceScanMessage); // I2: never, not even "without backup"

        var state = BackupStateOf(entry);
        if (state == BackupState.NotPresent)
            return work.Refuse(NotPresentAtBackupMessage);
        if (state == BackupState.Incomplete && !confirmed)
            return work.Refuse(NotBackedUpMessage);
        work.DeleteUnsaved = state == BackupState.Incomplete;
        work.IsContainer = IsContainerReason(item.ReasonKey) || IsContainerReason(entry.ReasonKey);

        switch (item.Kind)
        {
            case LeftoverKind.Service:
                if (ServiceName(entry.Path) is null)
                    return work.Refuse(InvalidPathMessage);
                if (RegistryLinkProblem(entry.Path) is { } link)
                    return work.Refuse(link);
                if (!_registry.KeyExists(entry.Path, View))
                    return work.Done(); // gone since the backup: nothing to stop or delete
                if (ServiceTypeProblem(entry.Path) is { } type)
                    return work.Refuse(type);
                break;
            case LeftoverKind.ScheduledTask:
                if (!entry.Path.StartsWith('\\') || entry.Path.EndsWith('\\'))
                    return work.Refuse(InvalidPathMessage);
                break;
            case LeftoverKind.RegistryKey or LeftoverKind.MsiRegistration:
                // M7: anything below a service key only if that service is no driver (like a Service finding)
                if (ServiceKeyOf(entry.Path) is { } serviceKey && _registry.KeyExists(serviceKey, View)
                    && ServiceTypeProblem(serviceKey) is { } serviceType)
                    return work.Refuse(serviceType);
                break;
            case LeftoverKind.RegistryValue:
                break;
            case var kind when IsFileKind(kind):
                if (!IsLocalPath(entry.Path))
                    return work.Refuse(InvalidPathMessage);
                if (work.IsContainer && entry.ReparsePoint)
                    return work.Refuse(ContainerLinkMessage); // R47: a link's emptiness says nothing about its target
                if (kind == LeftoverKind.CachedMsi && CachedMsiProblem(entry.Path, removedRegistrations) is { } msi)
                    return work.Refuse(msi);
                break;
            default:
                return work.Refuse(InvalidPathMessage);
        }
        work.Pending = true;
        return work;
    }

    private bool IsProtected(Leftover item) => item.Kind switch
    {
        _ when IsFileKind(item.Kind) => _rules.IsProtectedPath(item.Path, item.Kind == LeftoverKind.CachedMsi ? item.Path : null),
        LeftoverKind.RegistryValue => _rules.IsProtectedValueKey(item.Path),
        LeftoverKind.RegistryKey or LeftoverKind.MsiRegistration or LeftoverKind.Service => _rules.IsProtectedRegistryKey(item.Path),
        // M6: Windows' own tasks are never deleted, whatever a finding says
        LeftoverKind.ScheduledTask => item.Path.Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            is not [var first, ..] || first.Equals("Microsoft", StringComparison.OrdinalIgnoreCase),
        _ => true,
    };

    /// <summary>
    /// I2: a file system finding whose reparse ancestors at backup time (the ones the deletion may follow) differ from
    /// the scan's record, or that the backup itself marked as changed.
    /// </summary>
    private static bool ChangedSinceScan(Leftover item, BackupItem entry) =>
        IsFileKind(item.Kind)
        && (entry.FailureReason == BackupFailureReasons.ChangedSinceScan
            || (item.ScanAncestors is { } scan && !ReparseAncestor.SameChain(scan, entry.ReparseAncestors)));

    private enum BackupState { Complete, Incomplete, NotPresent }

    /// <summary>
    /// True if <paramref name="item"/> is in <paramref name="manifest"/> but not completely restorable, so
    /// <see cref="Remove"/> deletes it only when it is passed in <c>confirmedWithoutBackup</c> (spec 7.4/7.5 "ohne
    /// Sicherung"). Same lookup and rules as <see cref="Remove"/>: a finding that did not exist at backup time, or whose
    /// only gaps are files that vanished during the backup, does not need it; neither do info-only findings and findings
    /// missing from the manifest. <paramref name="failureReason"/> = the first <see cref="BackupFailureReasons"/> value
    /// that makes it incomplete (files that vanished are skipped), or null.
    /// </summary>
    public static bool NeedsConfirmationWithoutBackup(BackupManifest manifest, Leftover item, out string? failureReason)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(item);
        failureReason = null;
        if (item.Kind == LeftoverKind.InfoOnly || FindInManifest(manifest, item) is not { } entry
            || BackupStateOf(entry) != BackupState.Incomplete || ChangedSinceScan(item, entry)) // I2: refused anyway
            return false;

        failureReason = entry.Files?.FirstOrDefault(f => !f.BackedUp && f.FailureReason != BackupFailureReasons.NotFound)
                            ?.FailureReason
                        ?? (entry.FailureReason == BackupFailureReasons.NotFound ? null : entry.FailureReason);
        return true;
    }

    /// <summary>
    /// Complete = everything restorable; a folder whose only gaps are files that vanished during the backup counts as
    /// complete (those files are not deleted). NotPresent = the finding itself did not exist at backup time.
    /// </summary>
    private static BackupState BackupStateOf(BackupItem entry)
    {
        if (entry.BackedUp)
            return BackupState.Complete;
        if (!IsFileKind(entry.Kind))
            return entry.FailureReason == BackupFailureReasons.NotFound ? BackupState.NotPresent : BackupState.Incomplete;

        var files = entry.Files ?? [];
        if (files.Count == 0)
            return entry.FailureReason == BackupFailureReasons.NotFound ? BackupState.NotPresent : BackupState.Incomplete;
        return files[0].BackedUp && files.All(f => f.BackedUp || f.FailureReason == BackupFailureReasons.NotFound)
            ? BackupState.Complete
            : BackupState.Incomplete;
    }

    private static BackupItem? FindInManifest(BackupManifest manifest, Leftover item) =>
        manifest.Items.FirstOrDefault(m => m.Kind == item.Kind
                                           && string.Equals(m.Path.TrimEnd('\\'), item.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                                           && string.Equals(m.ValueName ?? "", item.ValueName ?? "", StringComparison.OrdinalIgnoreCase));

    private static string Describe(Leftover item) =>
        item.ValueName is { } value ? $"{item.Kind} {item.Path} [{value}]" : $"{item.Kind} {item.Path}";

    // ---- execution ----

    private static void Run(IEnumerable<Work> work, Func<Work, bool> phase, Action<Work> action)
    {
        foreach (var w in work.Where(w => w.Pending && phase(w)).ToList())
        {
            try
            {
                action(w);
            }
            catch (Exception ex)
            {
                w.Removed = false;
                w.Pending = false;
                w.Notes.Add($"{w.Item.Path}: {ex.Message}");
            }
        }
    }

    /// <summary>Containers deepest first (a container inside another one must be gone before the outer one is checked).</summary>
    private static IEnumerable<Work> Deepest(IEnumerable<Work> containers) =>
        containers.OrderByDescending(w => w.Item.Path.TrimEnd('\\').Count(c => c == '\\'));

    private void StopService(Work w)
    {
        try
        {
            _services.Stop(ServiceName(w.Entry!.Path)!);
        }
        catch (Exception ex)
        {
            w.Notes.Add($"{ServiceStopFailedMessage}: {ex.Message}"); // deletion continues (marked for deletion if running)
        }
    }

    private void DeleteTask(Work w)
    {
        w.Pending = false;
        if (_tasks.Delete(w.Entry!.Path))
            w.Removed = true;
        else
            w.Notes.Add(TaskDeleteFailedMessage);
    }

    // ---- files and folders ----

    private enum Outcome { Gone, Scheduled, Kept }

    private void DeleteFileFinding(Work w, HashSet<string> scheduled)
    {
        w.Pending = false;
        var entry = w.Entry!;
        var root = FullPath(entry.Path);
        var allowed = entry.ReparseAncestors ?? [];
        var listed = new List<BackupFileEntry>();
        foreach (var file in entry.Files ?? [])
        {
            if (IsLocalPath(file.Path) && IsWithin(FullPath(file.Path), root))
                listed.Add(file);
            else
                w.Notes.Add($"{InvalidPathMessage}: {file.Path}");
        }

        var outcomes = new Dictionary<string, Outcome>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in listed.Where(f => !f.IsDirectory || f.ReparsePoint))
        {
            // not in the backup: only with the user's confirmation, and never what did not exist at backup time
            if (!file.BackedUp && (!w.DeleteUnsaved || file.FailureReason == BackupFailureReasons.NotFound))
                continue;
            var kind = file.ReparsePoint ? DeleteEntryKind.Link : DeleteEntryKind.File;
            outcomes[FullPath(file.Path)] = DeleteEntry(w, file.Path, kind, allowed, scheduled);
        }

        foreach (var folder in listed.Where(f => f.IsDirectory && !f.ReparsePoint)
                     .OrderByDescending(f => FullPath(f.Path).Count(c => c == '\\')))
            outcomes[FullPath(folder.Path)] = DeleteFolder(w, folder.Path, allowed, scheduled);

        var rootOutcome = outcomes.GetValueOrDefault(root, Outcome.Kept);
        w.PendingReboot = outcomes.ContainsValue(Outcome.Scheduled);
        w.Removed = w.Notes.Count == 0 && rootOutcome != Outcome.Kept;
        if (rootOutcome == Outcome.Kept && w.Notes.Count == 0)
            w.Notes.Add($"{InvalidPathMessage}: {entry.Path}"); // the manifest does not describe the finding itself
    }

    private Outcome DeleteEntry(Work w, string path, DeleteEntryKind kind, IReadOnlyList<ReparseAncestor> allowed,
        HashSet<string> scheduled)
    {
        var result = _files.Delete(path, kind, allowed);
        switch (result.Status)
        {
            case NativeDeleteStatus.Deleted or NativeDeleteStatus.NotFound:
                return Outcome.Gone;
            case NativeDeleteStatus.Locked:
                if (kind != DeleteEntryKind.Link && result.FinalPath is { } final && Schedule(final, scheduled))
                    return Outcome.Scheduled;
                w.Notes.Add($"{LockedMessage}: {path}");
                return Outcome.Kept;
            case NativeDeleteStatus.AccessDenied: // R46: denied by its permissions – never scheduled
                w.Notes.Add($"{NotDeletableMessage}: {path}");
                return Outcome.Kept;
            default:
                w.Notes.Add($"{path}: {result.Detail ?? result.Status.ToString()}");
                return Outcome.Kept;
        }
    }

    private Outcome DeleteFolder(Work w, string path, IReadOnlyList<ReparseAncestor> allowed, HashSet<string> scheduled)
    {
        var result = _files.Delete(path, DeleteEntryKind.Directory, allowed);
        switch (result.Status)
        {
            case NativeDeleteStatus.Deleted or NativeDeleteStatus.NotFound:
                return Outcome.Gone;
            case NativeDeleteStatus.NotEmpty or NativeDeleteStatus.Locked when result.FinalPath is { } final:
                // files before folder: a folder that only holds what is registered for the reboot goes after it
                if (OnlyScheduledInside(final, scheduled) && Schedule(final, scheduled))
                    return Outcome.Scheduled;
                if (result.Status == NativeDeleteStatus.Locked)
                    w.Notes.Add($"{LockedMessage}: {path}");
                else if (w.Notes.Count == 0) // otherwise the notes already say what is left
                    w.Notes.Add($"{FolderNotEmptyMessage}: {path}");
                return Outcome.Kept;
            case NativeDeleteStatus.AccessDenied:
                w.Notes.Add($"{NotDeletableMessage}: {path}");
                return Outcome.Kept;
            default:
                w.Notes.Add($"{path}: {result.Detail ?? result.Status.ToString()}");
                return Outcome.Kept;
        }
    }

    /// <summary>Read-only: everything currently in the folder is registered for deletion at the next start.</summary>
    private bool OnlyScheduledInside(string folder, HashSet<string> scheduled)
    {
        try
        {
            return _fs.Directory.EnumerateFileSystemEntries(folder).All(scheduled.Contains);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// R44b: registers <paramref name="final"/> (a real local path, links resolved) for deletion at the next start, but
    /// only if nobody except Administrators/SYSTEM/TrustedInstaller can change what this path leads to until then.
    /// </summary>
    private bool Schedule(string final, HashSet<string> scheduled)
    {
        if (!IsLocalPath(final))
            return false;
        var path = FullPath(final);
        var current = Path.GetPathRoot(path)!;
        if (_files.IsWritableByNonAdmins(current))
            return false;
        foreach (var segment in path[current.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Join(current, segment);
            if (_files.IsReparsePoint(current) || _files.IsWritableByNonAdmins(current))
                return false;
        }
        if (!_files.MoveFileExDelayed(path))
            return false;
        scheduled.Add(path);
        return true;
    }

    private void DeleteFolderContainer(Work w)
    {
        w.Pending = false;
        var entry = w.Entry!;
        // R47: a container is only ever deleted as a real, empty folder (a recorded link was refused in Prepare); the
        // native call opens it without following and refuses it if it has become a link meanwhile
        var result = _files.Delete(entry.Path, DeleteEntryKind.Directory, entry.ReparseAncestors ?? []);
        switch (result.Status)
        {
            case NativeDeleteStatus.Deleted or NativeDeleteStatus.NotFound:
                w.Removed = true;
                break;
            case NativeDeleteStatus.NotEmpty:
                w.Notes.Add(ContainerNotEmptyMessage);
                break;
            case NativeDeleteStatus.Locked:
                w.Notes.Add($"{LockedMessage}: {entry.Path}");
                break;
            case NativeDeleteStatus.AccessDenied:
                w.Notes.Add($"{NotDeletableMessage}: {entry.Path}");
                break;
            case NativeDeleteStatus.Refused when _files.IsReparsePoint(entry.Path):
                w.Notes.Add(ContainerLinkMessage);
                break;
            default:
                w.Notes.Add($"{entry.Path}: {result.Detail ?? result.Status.ToString()}");
                break;
        }
    }

    // ---- registry ----

    /// <summary>
    /// P2: a completely saved registry finding is deleted only while it still holds exactly what was saved (checked
    /// right before the deletion); one confirmed "without backup" was accepted as unsaved and is not compared.
    /// </summary>
    private bool ChangedSinceBackup(Work w, BackupSet backup)
    {
        if (w.DeleteUnsaved || _backups.RegistryMatchesBackup(backup, w.Entry!))
            return false;
        w.Notes.Add(ChangedSinceBackupMessage);
        return true;
    }

    private void DeleteRegistryValue(Work w, BackupSet backup)
    {
        w.Pending = false;
        var entry = w.Entry!;
        if (RegistryLinkProblem(entry.Path) is { } link)
        {
            w.Notes.Add(link);
            return;
        }
        if (ChangedSinceBackup(w, backup))
            return;
        _registry.DeleteValue(entry.Path, entry.ValueName ?? "", View);
        w.Removed = true;
    }

    private void DeleteRegistryKey(Work w, BackupSet backup)
    {
        w.Pending = false;
        var path = w.Entry!.Path;
        if (RegistryLinkProblem(path) is { } link)
        {
            w.Notes.Add(link);
            return;
        }
        if (ChangedSinceBackup(w, backup))
            return;
        _registry.DeleteKeyTree(path, View);
        if (_registry.KeyExists(path, View))
            w.Notes.Add($"{path}: nicht vollständig gelöscht");
        else
            w.Removed = true;
    }

    private void DeleteKeyContainer(Work w)
    {
        w.Pending = false;
        var path = w.Entry!.Path;
        if (RegistryLinkProblem(path) is { } link)
        {
            w.Notes.Add(link);
            return;
        }
        if (!_registry.KeyExists(path, View))
        {
            w.Removed = true;
            return;
        }
        if (!_registry.CanRead(path, View))
        {
            w.Notes.Add($"{ContainerNotEmptyMessage} (nicht lesbar)"); // unreadable is never empty
            return;
        }
        var hasValues = _registry.GetValues(path, View).Any(v => !(v.Key.Length == 0 && v.Value is ""));
        if (hasValues || _registry.GetSubKeyNamesOrThrow(path, View).Count > 0)
        {
            w.Notes.Add(ContainerNotEmptyMessage);
            return;
        }
        _registry.DeleteKey(path, View); // non-recursive: refuses a subkey that appeared meanwhile
        w.Removed = true;
    }

    /// <summary>
    /// Null if no key from below the hive root down to <paramref name="keyPath"/> is a registry symbolic link (the
    /// system's <c>CurrentControlSet</c> excepted); otherwise the refusal text — also if a check fails.
    /// </summary>
    private string? RegistryLinkProblem(string keyPath)
    {
        var segments = keyPath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var prefix = segments.Length > 0 ? segments[0] : "";
        for (var i = 1; i < segments.Length; i++)
        {
            prefix += @"\" + segments[i];
            if (prefix.Equals(SystemControlSetLink, StringComparison.OrdinalIgnoreCase))
                continue; // the system's own (volatile, admin-only) link to the active control set
            try
            {
                if (_registry.IsLink(prefix, View))
                    return $"{RegistryLinkMessage}: {prefix}";
            }
            catch (Exception ex)
            {
                return $"{RegistryLinkMessage}: {prefix} ({ex.Message})";
            }
        }
        return null;
    }

    // ---- cached MSI packages (M5) ----

    private const string InstallerUserData = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData";

    /// <summary>
    /// Null if no registered product except those whose registration this request removes uses
    /// <paramref name="package"/> as its <c>LocalPackage</c> (<c>UserData\&lt;sid&gt;\Products\&lt;packed&gt;\InstallProperties</c>);
    /// otherwise the refusal — also if the registrations cannot be read completely.
    /// </summary>
    private string? CachedMsiProblem(string package, IReadOnlySet<string> removedRegistrations)
    {
        try
        {
            var target = FullPath(package);
            if (!_registry.KeyExists(InstallerUserData, View))
                return null;
            foreach (var sid in _registry.GetSubKeyNamesOrThrow(InstallerUserData, View))
            {
                var products = $@"{InstallerUserData}\{sid}\Products";
                if (!_registry.KeyExists(products, View))
                    continue;
                foreach (var packed in _registry.GetSubKeyNamesOrThrow(products, View))
                {
                    var product = $@"{products}\{packed}";
                    var properties = $@"{product}\InstallProperties";
                    if (!_registry.KeyExists(properties, View))
                        continue;
                    if (!_registry.CanRead(properties, View))
                        return MsiPackageCheckFailedMessage;
                    if (_registry.GetValues(properties, View).GetValueOrDefault("LocalPackage") is string local
                        && IsLocalPath(local.Trim()) && FullPath(local.Trim()).Equals(target, StringComparison.OrdinalIgnoreCase)
                        && !removedRegistrations.Contains(product))
                        return MsiPackageInUseMessage;
                }
            }
            return null;
        }
        catch (Exception)
        {
            return MsiPackageCheckFailedMessage;
        }
    }

    // ---- services ----

    /// <summary>
    /// The service key (<c>HKLM\SYSTEM\{CurrentControlSet|ControlSetNNN}\Services\&lt;Name&gt;</c>) that
    /// <paramref name="keyPath"/> is or lies below; null if none.
    /// </summary>
    private static string? ServiceKeyOf(string keyPath)
    {
        var s = keyPath.Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (s.Length < 5 || !(s[0].Equals("HKLM", StringComparison.OrdinalIgnoreCase)
                              || s[0].Equals("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase))
            || !s[1].Equals("SYSTEM", StringComparison.OrdinalIgnoreCase)
            || !s[3].Equals("Services", StringComparison.OrdinalIgnoreCase))
            return null;
        var controlSet = s[2].Equals("CurrentControlSet", StringComparison.OrdinalIgnoreCase)
                         || (s[2].Length == 13 && s[2].StartsWith("ControlSet", StringComparison.OrdinalIgnoreCase)
                             && s[2][10..].All(char.IsAsciiDigit));
        return controlSet ? $@"HKLM\SYSTEM\{s[2]}\Services\{s[4]}" : null;
    }

    private static string? ServiceName(string path)
    {
        var trimmed = path.Trim().TrimEnd('\\');
        if (!trimmed.StartsWith(ServicesKey + @"\", StringComparison.OrdinalIgnoreCase))
            return null;
        var name = trimmed[(ServicesKey.Length + 1)..];
        return name.Length == 0 || name.Contains('\\') ? null : name;
    }

    /// <summary>Null if the key's <c>Type</c> is readable and no driver type (spec 7.3: drivers are only shown).</summary>
    private string? ServiceTypeProblem(string path)
    {
        if (!_registry.CanRead(path, View))
            return DriverServiceMessage;
        return _registry.GetValues(path, View).GetValueOrDefault("Type") switch
        {
            int type when (type & DriverTypeMask) == 0 => null,
            long type when (type & DriverTypeMask) == 0 => null,
            _ => DriverServiceMessage,
        };
    }

    private void DeleteService(Work w, BackupSet backup)
    {
        w.Pending = false;
        var path = w.Entry!.Path;
        if (ChangedSinceBackup(w, backup)) // after the stop: a running service may still have written its key
            return;
        switch (_services.Delete(ServiceName(path)!))
        {
            case ServiceDeleteStatus.Deleted:
                w.Removed = true;
                break;
            case ServiceDeleteStatus.MarkedForDelete:
                w.Removed = true;
                w.PendingReboot = true;
                break;
            default: // no such service: a leftover key is removed directly, under the same checks
                if (_registry.KeyExists(path, View))
                {
                    if ((RegistryLinkProblem(path) ?? ServiceTypeProblem(path)) is { } problem)
                    {
                        w.Notes.Add(problem);
                        return;
                    }
                    _registry.DeleteKeyTree(path, View);
                }
                w.Removed = !_registry.KeyExists(path, View);
                if (!w.Removed)
                    w.Notes.Add($"{path}: nicht vollständig gelöscht");
                break;
        }
    }

    // ---- helpers ----

    private static bool IsFileKind(LeftoverKind kind) =>
        kind is LeftoverKind.Directory or LeftoverKind.File or LeftoverKind.Shortcut or LeftoverKind.CachedMsi;

    private static bool IsKeyKind(LeftoverKind kind) => kind is LeftoverKind.RegistryKey or LeftoverKind.MsiRegistration;

    private static bool IsContainerReason(string? reason) =>
        reason is ScanReasonKeys.PublisherOnly or ScanReasonKeys.InstallFolderUnreliable;

    /// <summary>A plain local drive path (<c>C:\…</c>) without stream or wildcard syntax.</summary>
    private static bool IsLocalPath(string path) =>
        path.Length >= 3 && SafePathWalker.IsDriveRoot(path[..3])
                         && path.IndexOfAny([':', '*', '?', '"', '<', '>', '|'], 2) < 0;

    /// <summary>Normalized absolute path (".." resolved) without trailing separator, except for a drive root.</summary>
    private static string FullPath(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length > 3 ? full.TrimEnd('\\') : full;
    }

    private static bool IsWithin(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root.EndsWith('\\') ? root : root + @"\", StringComparison.OrdinalIgnoreCase);

    /// <summary>The state of one finding during <see cref="Remove"/>.</summary>
    private sealed class Work(Leftover item, BackupItem? entry)
    {
        public Leftover Item { get; } = item;

        /// <summary>The finding as recorded in the trusted manifest (null for InfoOnly).</summary>
        public BackupItem? Entry { get; } = entry;

        /// <summary>Still to be executed by a later phase.</summary>
        public bool Pending { get; set; }

        public bool IsContainer { get; set; }

        /// <summary>Confirmed without (complete) backup: its unsaved entries may be deleted too.</summary>
        public bool DeleteUnsaved { get; set; }

        public bool Removed { get; set; }

        public bool PendingReboot { get; set; }

        public List<string> Notes { get; } = [];

        public Work Refuse(string message)
        {
            Notes.Add(message);
            return this;
        }

        public Work Done()
        {
            Removed = true;
            return this;
        }

        public RemovalResult ToResult() => new(Item, Removed, PendingReboot, Notes.Count == 0 ? null : string.Join("; ", Notes));
    }
}
