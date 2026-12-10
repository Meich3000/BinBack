using System.IO.Abstractions;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Safety;

namespace BinBack.Core.Scan;

/// <summary>
/// Leftover scan after an uninstall (spec §7.3 "Restsuche"). The finders deliver raw findings; this class filters,
/// deduplicates, decides the publisher containers and computes sizes. Safety-critical: everything returned with
/// <see cref="Confidence.Safe"/> or <see cref="Confidence.Likely"/> is preselected for deletion.
/// </summary>
/// <remarks>
/// Pipeline:
/// <list type="number">
/// <item>Raw findings from <see cref="FileLeftoverFinder"/>, <see cref="RegistryLeftoverFinder"/> and
///   <see cref="SystemObjectFinder"/>; every search location is isolated (I/O, access and argument errors skip it).</item>
/// <item>Filter: Microsoft publisher → only "Sicher"; protected paths/keys (<see cref="ProtectionRules"/>) are never
///   returned — except the exact <see cref="ScanContext.CachedMsiPath"/> as <see cref="LeftoverKind.CachedMsi"/>;
///   <see cref="LeftoverKind.InfoOnly"/> findings are never deletable and are returned with
///   <see cref="Leftover.Protected"/> set if their key is protected; findings related to another installed program
///   (<see cref="OtherProgramGuard"/>) are dropped. R36: a pointer finding is dropped if ANY of its targets (every
///   executable of every command/action/server) is protected, unresolvable or belongs to another program.</item>
/// <item>Deduplicate: same object → strongest confidence wins; an object below a folder/key finding with at least the
///   same confidence is dropped (deleting the parent removes it) — except below containers (M3: they are only deleted
///   when empty, so their children stay listed).</item>
/// <item>Containers (R9): publisher folders/keys and an unreliable install folder are reported ("Unsicher") only if
///   they are readable and would be empty after deleting the other findings; they pass the same filters.
///   NOTE for deletion: such a container must only be removed if it is actually empty at deletion time.</item>
/// <item>Sizes: folders summed without following reparse points (a link is reported itself, never its target);
///   enumeration errors keep the partial size.</item>
/// </list>
/// Registry protection applies to keys (<see cref="LeftoverKind.RegistryKey"/>, <see cref="LeftoverKind.MsiRegistration"/>,
/// <see cref="LeftoverKind.Service"/>); a <see cref="LeftoverKind.RegistryValue"/> finding only removes a value and never
/// the (possibly protected) key holding it, e.g. a value in <c>…\CurrentVersion\Run</c>.
/// Blocking (registry, file system, link resolution, Task Scheduler, COM): never call on the UI thread.
/// </remarks>
public sealed class LeftoverScanner
{
    private readonly IFileSystem _fs;
    private readonly IRegistryView _registry;
    private readonly IKnownFolders _folders;
    private readonly IPathResolver _links;
    private readonly ProtectionRules _rules;
    private readonly FileLeftoverFinder _files;
    private readonly RegistryLeftoverFinder _registryFinder;
    private readonly SystemObjectFinder _systemObjects;
    private readonly IRestoreTarget _ancestors;

    /// <param name="ancestors">Records the reparse ancestors of file system findings (I2), the same way the backup does.</param>
    /// <exception cref="ArgumentException">A known folder is empty, relative or not a local drive path.</exception>
    public LeftoverScanner(IFileSystem fs, IRegistryView registry, IKnownFolders folders, IPathResolver links,
        IServiceView services, ITaskView tasks, IShortcutReader shortcuts, IRestoreTarget ancestors)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(shortcuts);
        ArgumentNullException.ThrowIfNull(ancestors);

        _fs = fs;
        _ancestors = ancestors;
        _registry = registry;
        _folders = folders;
        _links = links;
        _rules = new ProtectionRules(folders, links);
        _files = new FileLeftoverFinder(fs);
        _registryFinder = new RegistryLeftoverFinder(registry);
        _systemObjects = new SystemObjectFinder(fs, services, tasks, shortcuts);
    }

    public IReadOnlyList<Leftover> Scan(ScanContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(ctx.Program);
        ArgumentNullException.ThrowIfNull(ctx.User);
        ArgumentNullException.ThrowIfNull(ctx.OtherPrograms);
        ArgumentNullException.ThrowIfNull(ctx.ServiceNames);

        var scope = new ScanScope(ctx, _folders, _rules);
        var collector = new FindingCollector();
        _files.Find(scope, collector);
        _registryFinder.Find(scope, collector);
        _systemObjects.Find(scope, collector);

        var guard = new OtherProgramGuard(scope, _links);
        var found = Deduplicate(collector.Findings.Select(f => Filter(f, scope, guard)).OfType<Leftover>());

        var containers = collector.Containers
            .DistinctBy(c => (c.IsRegistry, c.Path.ToUpperInvariant()))
            .Select(c => ContainerFinding(c, found))
            .OfType<RawFinding>()
            .Select(f => Filter(f, scope, guard))
            .OfType<Leftover>()
            .ToList();
        found = Deduplicate([.. found, .. containers]);

        return found.Select(WithSize).Select(WithAncestors).OfType<Leftover>().ToList();
    }

    // ---- Reparse ancestors (I2) ----

    /// <summary>
    /// File system findings get <see cref="Leftover.ScanAncestors"/> (recorded like the backup records them); a finding
    /// whose ancestors cannot be recorded is not offered (fail closed).
    /// </summary>
    private Leftover? WithAncestors(Leftover l)
    {
        if (!IsFileSystem(l.Kind))
            return l;
        try
        {
            var parent = _fs.Path.GetDirectoryName(_fs.Path.GetFullPath(l.Path));
            return l with { ScanAncestors = parent is null ? [] : _ancestors.RecordAncestors(parent) };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    // ---- Filter ----

    private Leftover? Filter(RawFinding raw, ScanScope scope, OtherProgramGuard guard)
    {
        var l = raw.Leftover;
        if (scope.IsMicrosoft && l.Confidence != Confidence.Safe)
            return null;

        if (IsFileSystem(l.Kind))
        {
            var allowedMsi = l.Kind == LeftoverKind.CachedMsi ? l.Path : null;
            if (_rules.IsProtectedPath(l.Path, allowedMsi) || guard.ConflictsWithPath(l.Path))
                return null;
        }
        else if (l.Kind == LeftoverKind.InfoOnly)
        {
            l = l with { Protected = _rules.IsProtectedRegistryKey(l.Path) };
        }
        else if (l.Kind is LeftoverKind.RegistryKey or LeftoverKind.MsiRegistration or LeftoverKind.Service
                 && _rules.IsProtectedRegistryKey(l.Path))
        {
            return null;
        }

        foreach (var target in raw.Targets)
        {
            if (_rules.IsProtectedPath(target) || guard.ConflictsWithTarget(target))
                return null;
        }
        return l;
    }

    // ---- Deduplication ----

    private static List<Leftover> Deduplicate(IEnumerable<Leftover> findings)
    {
        var byIdentity = new Dictionary<(string Group, string Path, string Value), Leftover>();
        var order = new List<(string, string, string)>();
        foreach (var l in findings)
        {
            var id = (Group(l.Kind), l.Path.TrimEnd('\\').ToUpperInvariant(), l.ValueName?.ToUpperInvariant() ?? "");
            if (!byIdentity.TryGetValue(id, out var existing))
            {
                byIdentity[id] = l;
                order.Add(id);
            }
            else if (Strength(l.Confidence) > Strength(existing.Confidence))
            {
                byIdentity[id] = l;
            }
        }

        var unique = order.Select(id => byIdentity[id]).ToList();
        return unique.Where(l => !unique.Any(parent => !ReferenceEquals(parent, l) && Covers(parent, l))).ToList();
    }

    /// <summary>True if deleting <paramref name="parent"/> removes <paramref name="child"/> and is at least as certain.</summary>
    private static bool Covers(Leftover parent, Leftover child)
    {
        if (Strength(parent.Confidence) < Strength(child.Confidence) || child.Kind == LeftoverKind.InfoOnly
            || IsContainer(parent))
            return false;

        if (parent.Kind == LeftoverKind.Directory && IsFileSystem(child.Kind))
            return PathNormalizer.IsUnderNormalized(child.Path, parent.Path);

        if (parent.Kind is LeftoverKind.RegistryKey or LeftoverKind.MsiRegistration
            && child.Kind is LeftoverKind.RegistryKey or LeftoverKind.MsiRegistration or LeftoverKind.RegistryValue)
        {
            return child.Path.StartsWith(parent.Path.TrimEnd('\\') + @"\", StringComparison.OrdinalIgnoreCase)
                   || (child.Kind == LeftoverKind.RegistryValue
                       && string.Equals(child.Path, parent.Path, StringComparison.OrdinalIgnoreCase));
        }
        return false;
    }

    /// <summary>M3: R9 containers are deleted only if empty; they never stand in for their children.</summary>
    private static bool IsContainer(Leftover l) =>
        l.ReasonKey is ScanReasonKeys.PublisherOnly or ScanReasonKeys.InstallFolderUnreliable;

    private static string Group(LeftoverKind kind) => kind switch
    {
        _ when IsFileSystem(kind) => "fs",
        LeftoverKind.RegistryKey or LeftoverKind.MsiRegistration or LeftoverKind.Service => "key",
        _ => kind.ToString(),
    };

    private static int Strength(Confidence c) => c switch
    {
        Confidence.Safe => 2,
        Confidence.Likely => 1,
        _ => 0,
    };

    private static bool IsFileSystem(LeftoverKind kind) =>
        kind is LeftoverKind.Directory or LeftoverKind.File or LeftoverKind.CachedMsi or LeftoverKind.Shortcut;

    // ---- Containers (R9) ----

    private RawFinding? ContainerFinding(ContainerCandidate c, List<Leftover> found)
    {
        RawFinding? result = null;
        FindingCollector.Try(() => result = c.IsRegistry ? RegistryContainer(c, found) : FolderContainer(c, found));
        return result;
    }

    private RawFinding? FolderContainer(ContainerCandidate c, List<Leftover> found)
    {
        if (!_fs.Directory.Exists(c.Path)
            || (_fs.DirectoryInfo.New(c.Path).Attributes & FileAttributes.ReparsePoint) != 0)
            return null;

        var deleted = found.Where(l => IsFileSystem(l.Kind)).Select(l => l.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _fs.Directory.EnumerateFileSystemEntries(c.Path))
        {
            if (!ScanScope.TryNormalizeLocal(entry, out var normalized) || !deleted.Contains(normalized))
                return null;
        }
        return new RawFinding(new Leftover(LeftoverKind.Directory, c.Path, null, Confidence.Unsafe, c.ReasonKey), []);
    }

    private RawFinding? RegistryContainer(ContainerCandidate c, List<Leftover> found)
    {
        const RegArch view = RegArch.X64;
        if (!_registry.CanRead(c.Path, view))
            return null; // missing, or unreadable: never treated as empty

        var hasData = _registry.GetValues(c.Path, view)
            .Any(v => v.Key.Length > 0 || v.Value is not (null or ""));
        if (hasData)
            return null;

        var deleted = found.Where(l => l.Kind is LeftoverKind.RegistryKey or LeftoverKind.MsiRegistration)
            .Select(l => l.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_registry.GetSubKeyNames(c.Path, view).Any(sub => !deleted.Contains($@"{c.Path}\{sub}")))
            return null;

        return new RawFinding(new Leftover(LeftoverKind.RegistryKey, c.Path, null, Confidence.Unsafe, c.ReasonKey), []);
    }

    // ---- Sizes ----

    private Leftover WithSize(Leftover l)
    {
        long? size = l.Kind switch
        {
            LeftoverKind.Directory => DirectorySize(l.Path),
            LeftoverKind.File or LeftoverKind.CachedMsi or LeftoverKind.Shortcut => FileSize(l.Path),
            _ => null,
        };
        return size is null ? l : l with { SizeBytes = size };
    }

    private long? FileSize(string path)
    {
        long? size = null;
        FindingCollector.Try(() =>
        {
            var file = _fs.FileInfo.New(path);
            size = (file.Attributes & FileAttributes.ReparsePoint) != 0 ? 0 : file.Length;
        });
        return size;
    }

    /// <summary>Sum of all file sizes below the folder; reparse points are neither descended nor counted.</summary>
    private long DirectorySize(string path)
    {
        long total = 0;
        var pending = new Stack<IDirectoryInfo>();
        FindingCollector.Try(() =>
        {
            var root = _fs.DirectoryInfo.New(path);
            if ((root.Attributes & FileAttributes.ReparsePoint) == 0)
                pending.Push(root);
        });

        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            FindingCollector.Try(() =>
            {
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if (entry is IDirectoryInfo sub)
                        pending.Push(sub);
                    else if (entry is IFileInfo file)
                        total += file.Length;
                }
            });
        }
        return total;
    }
}
