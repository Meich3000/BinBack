using System.IO.Abstractions;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.Core.Scan;

/// <summary>
/// Raw findings for services, scheduled tasks and shortcuts (spec §7.3 "Weitere Systemobjekte", "Startmenü …,
/// Desktop"). All of them need the install folder.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Services: image in the install folder, or listed in <see cref="ScanContext.ServiceNames"/> (then at least
///   "Unsicher"; R36: its image must still be a checkable path, and the scanner drops it if that path is protected or
///   belongs to another program). <see cref="Leftover.Path"/> is the service key <c>HKLM\SYSTEM\CurrentControlSet\Services\&lt;Name&gt;</c>.
///   Drivers are <see cref="LeftoverKind.InfoOnly"/> (never deleted: filter drivers can make devices or the boot fail).</item>
/// <item>Tasks: exec actions pointing into the install folder ("Unsicher" if only some actions do); tasks below
///   <c>\Microsoft\Windows\</c> are never reported. <see cref="Leftover.Path"/> is the task path. User variables in
///   the actions are only resolved if the task runs as the session user (R37).</item>
/// <item>Shortcuts (<c>.lnk</c>): Start menu of all users and of the session user (recursive, without following
///   links), public and session desktop (top level only); reported if the target lies in the install folder,
///   whether or not it still exists. User variables in the target are only resolved for the session user's own
///   Start menu and Desktop (R37).</item>
/// </list>
/// </remarks>
internal sealed class SystemObjectFinder(IFileSystem fs, IServiceView services, ITaskView tasks, IShortcutReader shortcuts)
{
    private const string ServicesKey = @"HKLM\SYSTEM\CurrentControlSet\Services";

    public void Find(ScanScope scope, FindingCollector collector)
    {
        FindingCollector.Try(() => FindServices(scope, collector));

        if (scope.FolderPath is null)
            return;

        FindingCollector.Try(() => FindTasks(scope, collector));

        var kf = scope.Folders;
        var roots = new List<(string Root, bool Recursive, bool Session)>
        {
            (kf.CommonStartMenu, true, false),
            (kf.PublicDesktop, false, false),
        };
        if (scope.ProfileKnown)
        {
            roots.Add((kf.SessionStartMenu, true, true));
            roots.Add((kf.SessionDesktop, false, true));
        }
        foreach (var (root, recursive, session) in roots)
            FindingCollector.Try(() => FindShortcuts(scope, collector, root, recursive, session));
    }

    private void FindServices(ScanScope scope, FindingCollector collector)
    {
        var known = new HashSet<string>(
            scope.Context.ServiceNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()),
            StringComparer.OrdinalIgnoreCase);

        foreach (var service in services.List())
        {
            if (!ScanScope.IsValidKeyName(service.Name))
                continue;

            var confidence = scope.ClassifyCommands([service.ImagePath], false, out var targets);
            if (confidence is null)
            {
                if (!known.Contains(service.Name.Trim()))
                    continue;
                // R36: a service matched only by name is checked through its image like every other pointer.
                targets = string.IsNullOrWhiteSpace(service.ImagePath)
                    ? []
                    : scope.CommandExecutables(service.ImagePath, false);
                if (targets.Count == 0)
                    continue; // image not checkable: never offered
            }

            var key = $@"{ServicesKey}\{service.Name.Trim()}";
            collector.Add(service.IsDriver
                ? new Leftover(LeftoverKind.InfoOnly, key, null, Confidence.Unsafe, ScanReasonKeys.ServiceDriverInfo)
                : new Leftover(LeftoverKind.Service, key, null, confidence ?? Confidence.Unsafe, ScanReasonKeys.Service),
                targets);
        }
    }

    private void FindTasks(ScanScope scope, FindingCollector collector)
    {
        foreach (var task in tasks.List())
        {
            if (string.IsNullOrWhiteSpace(task.Path)
                || task.Path.TrimStart().StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase))
                continue;

            var session = scope.UserSid is not null
                          && string.Equals(task.UserId?.Trim(), scope.UserSid, StringComparison.OrdinalIgnoreCase);
            if (scope.ClassifyCommands(task.ActionExecutables.Select(QuoteIfNeeded), session, out var targets)
                is { } confidence)
            {
                collector.Add(new Leftover(LeftoverKind.ScheduledTask, task.Path, null, confidence, ScanReasonKeys.Task),
                    targets);
            }
        }
    }

    /// <summary>An exec action's Path is a single path (no arguments), even if it contains spaces.</summary>
    private static string? QuoteIfNeeded(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : $"\"{path.Trim().Trim('"')}\"";

    private void FindShortcuts(ScanScope scope, FindingCollector collector, string root, bool recursive, bool session)
    {
        if (!ScanScope.TryNormalizeLocal(root, out var start) || !fs.Directory.Exists(start))
            return;

        var pending = new Stack<string>();
        pending.Push(start);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            FindingCollector.Try(() =>
            {
                foreach (var entry in fs.DirectoryInfo.New(directory).EnumerateFileSystemInfos())
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue; // never scan through links
                    if (entry is IDirectoryInfo)
                    {
                        if (recursive)
                            pending.Push(entry.FullName);
                    }
                    else if (entry.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                    {
                        AddShortcut(scope, collector, entry.FullName, session);
                    }
                }
            });
        }
    }

    private void AddShortcut(ScanScope scope, FindingCollector collector, string lnk, bool session)
    {
        if (!ScanScope.TryNormalizeLocal(lnk, out var link)
            || !scope.TryNormalizePath(shortcuts.GetTarget(link), session, out var target)
            || !scope.IsInFolder(target)
            || scope.InFolderConfidence is not { } confidence)
            return;

        var exists = fs.File.Exists(target) || fs.Directory.Exists(target);
        collector.Add(new Leftover(LeftoverKind.Shortcut, link, null, confidence,
            exists ? ScanReasonKeys.Shortcut : ScanReasonKeys.ShortcutMissingTarget), [target]);
    }
}
