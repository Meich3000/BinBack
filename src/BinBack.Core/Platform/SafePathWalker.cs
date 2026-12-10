namespace BinBack.Core.Platform;

public enum PathComponentKind
{
    Missing,
    Directory,
    Link,
    Other,

    /// <summary>
    /// R42: the opened entry is not inside its pinned parent (its final path is not the parent's final path plus its
    /// name) — an ancestor was swapped for a junction/symbolic link after it had been inspected.
    /// </summary>
    Redirected,
}

/// <summary>One inspected path component; <see cref="LinkTarget"/> only for <see cref="PathComponentKind.Link"/>.</summary>
public readonly record struct PathComponent(PathComponentKind Kind, string? LinkTarget = null);

/// <summary>
/// Single-component file system access for <see cref="SafePathWalker"/>. The Windows implementation keeps every
/// inspected directory/link open (pinned) until it is disposed. The parent of a component is
/// <see cref="Path.GetDirectoryName(string)"/> of its path; it has always been inspected (pinned) before, except for a
/// volume root, which has no parent.
/// </summary>
public interface IPathComponents
{
    /// <summary>
    /// The entry at <paramref name="path"/> without following it: a name-surrogate reparse point (junction, symbolic
    /// link) is <see cref="PathComponentKind.Link"/> with its target (null if unreadable). R42: a directory or link whose
    /// final path is not its pinned parent's final path plus its name is <see cref="PathComponentKind.Redirected"/>.
    /// For a volume root, <see cref="PathComponentKind.Redirected"/> means it is not a local drive (a network drive
    /// letter, or a drive letter that maps onto a folder or share).
    /// </summary>
    PathComponent Inspect(string path);

    /// <summary>
    /// Creates exactly one directory level inside the pinned parent and pins it. <see cref="RestoreTargetStatus.Created"/>
    /// = created by this call and verified inside the parent (R42); <see cref="RestoreTargetStatus.AlreadyExists"/> =
    /// something exists there (the walker re-inspects it); <see cref="RestoreTargetStatus.Refused"/> = the new folder
    /// ended up elsewhere and was removed again (or could not be removed — the detail names it).
    /// </summary>
    RestoreTargetResult CreateDirectory(string path);
}

/// <summary>Result of <see cref="SafePathWalker.Walk"/>: the resolved directory, or why the walk failed.</summary>
/// <param name="Path">The resolved directory (links followed); null on failure or if missing.</param>
/// <param name="Created">The last component was created by this walk.</param>
/// <param name="Missing">
/// <see cref="SafePathWalker.WalkExisting"/> only: a component does not exist (Path and Failure are null).
/// </param>
public sealed record WalkResult(string? Path, bool Created, RestoreTargetResult? Failure, bool Missing = false);

/// <summary>
/// R40 path walk shared by the Windows restore target and the test fake: from the volume root down, every existing
/// component must be a directory; a link is followed only if it is recorded (same path, same target); missing
/// components are created and verified. Links are followed at most <see cref="MaxLinkFollows"/> times.
/// <para>
/// R42: every component is checked against its pinned parent (<see cref="PathComponentKind.Redirected"/> → refused),
/// so an ancestor swapped for a link after it was inspected is noticed before anything is written below it.
/// </para>
/// <para>
/// N6: only local drive-letter paths (<c>C:\…</c>) are walked; UNC paths (<c>\\server\share</c>, <c>\\?\UNC\…</c>)
/// and device paths (<c>\\?\…</c>, <c>\\.\…</c>) are refused, also as link targets, and so are drive letters whose
/// root the components report as <see cref="PathComponentKind.Redirected"/> (network or substituted drives). Volume mount points (junctions to
/// <c>\??\Volume{…}\</c>) are never followed, so a restore below a mounted volume folder is refused even if recorded.
/// </para>
/// </summary>
public static class SafePathWalker
{
    public const string LinkRefusal =
        "Zielpfad enthält eine Verknüpfung (Junction/Symlink) – aus Sicherheitsgründen nicht wiederhergestellt";

    public const string NotLocalDriveRefusal =
        "Zielpfad liegt nicht auf einem lokalen Laufwerk (UNC- oder Gerätepfad) – nicht wiederhergestellt";

    public const int MaxLinkFollows = 32;

    /// <summary>Walks to <paramref name="directory"/>, creating missing components.</summary>
    public static WalkResult Walk(string directory, IReadOnlyList<ReparseAncestor> allowed, IPathComponents components) =>
        Walk(directory, allowed, components, create: true);

    /// <summary>
    /// R44: walks to the existing <paramref name="directory"/> under the same rules as <see cref="Walk"/>, but never
    /// creates anything; a missing component yields <see cref="WalkResult.Missing"/>.
    /// </summary>
    public static WalkResult WalkExisting(string directory, IReadOnlyList<ReparseAncestor> allowed, IPathComponents components) =>
        Walk(directory, allowed, components, create: false);

    private static WalkResult Walk(string directory, IReadOnlyList<ReparseAncestor> allowed, IPathComponents components, bool create)
    {
        if (!Path.IsPathFullyQualified(directory))
            return Fail(RestoreTargetStatus.Refused, $"not an absolute path: {directory}");

        var full = Path.GetFullPath(directory);
        var current = Path.GetPathRoot(full)!;
        if (!IsDriveRoot(current))
            return Fail(RestoreTargetStatus.Refused, $"{NotLocalDriveRefusal}: {directory}");
        switch (components.Inspect(current).Kind)
        {
            case PathComponentKind.Directory:
                break;
            case PathComponentKind.Redirected: // network drive letter or a drive letter mapped onto a folder
                return Fail(RestoreTargetStatus.Refused, $"{NotLocalDriveRefusal}: {directory}");
            default:
                return Fail(RestoreTargetStatus.Refused, $"volume root not accessible: {current}");
        }

        var remaining = Segments(full);
        var created = false;
        var follows = 0;
        while (remaining.Count > 0)
        {
            var next = Path.Join(current, remaining[0]);
            remaining.RemoveAt(0);
            created = false;
            var state = components.Inspect(next);
            switch (state.Kind)
            {
                case PathComponentKind.Directory:
                    current = next;
                    break;

                case PathComponentKind.Missing:
                    if (!create)
                        return new WalkResult(null, false, null, Missing: true);
                    var made = components.CreateDirectory(next);
                    if (made.Status == RestoreTargetStatus.Refused)
                        return new WalkResult(null, false, made);
                    // created and verified by CreateDirectory; otherwise someone else was first: inspect what is there
                    if (made.Status != RestoreTargetStatus.Created && components.Inspect(next).Kind != PathComponentKind.Directory)
                        return Fail(RestoreTargetStatus.Refused, $"{LinkRefusal}: {next}"); // replaced while creating
                    created = made.Status == RestoreTargetStatus.Created;
                    current = next;
                    break;

                case PathComponentKind.Link:
                    var target = state.LinkTarget;
                    if (target is null || !allowed.Any(a => SamePath(a.Path, next) && SamePath(a.Target, target))
                        || ++follows > MaxLinkFollows || Resolve(current, target) is not { } resolved)
                        return Fail(RestoreTargetStatus.Refused, $"{LinkRefusal}: {next}");
                    current = Path.GetPathRoot(resolved)!;
                    var targetRoot = IsDriveRoot(current) ? components.Inspect(current).Kind : PathComponentKind.Redirected;
                    if (targetRoot == PathComponentKind.Redirected)
                        return Fail(RestoreTargetStatus.Refused, $"{NotLocalDriveRefusal}: {next}");
                    if (targetRoot != PathComponentKind.Directory)
                        return Fail(RestoreTargetStatus.Refused, $"{LinkRefusal}: {next}");
                    remaining.InsertRange(0, Segments(resolved));
                    break;

                case PathComponentKind.Redirected:
                    return Fail(RestoreTargetStatus.Refused, $"{LinkRefusal}: {next}");

                default:
                    return Fail(RestoreTargetStatus.Conflict, next);
            }
        }
        return new WalkResult(current, created, null);
    }

    /// <summary>The links met on the way to the existing part of <paramref name="directory"/> (read-only).</summary>
    public static IReadOnlyList<ReparseAncestor> Record(string directory, IPathComponents components)
    {
        var result = new List<ReparseAncestor>();
        try
        {
            if (!Path.IsPathFullyQualified(directory))
                return result;
            var full = Path.GetFullPath(directory);
            var current = Path.GetPathRoot(full)!;
            if (!IsDriveRoot(current) || components.Inspect(current).Kind != PathComponentKind.Directory)
                return result;
            var remaining = Segments(full);
            var follows = 0;
            while (remaining.Count > 0)
            {
                var next = Path.Join(current, remaining[0]);
                remaining.RemoveAt(0);
                var state = components.Inspect(next);
                if (state.Kind == PathComponentKind.Directory)
                {
                    current = next;
                    continue;
                }
                if (state.Kind != PathComponentKind.Link || state.LinkTarget is not { } target
                    || ++follows > MaxLinkFollows || Resolve(current, target) is not { } resolved
                    || !IsDriveRoot(Path.GetPathRoot(resolved)!))
                    break;

                var targetRoot = Path.GetPathRoot(resolved)!;
                if (components.Inspect(targetRoot).Kind != PathComponentKind.Directory)
                    break; // e.g. a network drive letter (N6): not recorded, so never followed
                result.Add(new ReparseAncestor(next, target));
                current = targetRoot;
                remaining.InsertRange(0, Segments(resolved));
            }
        }
        catch (Exception)
        {
            // unreadable component: nothing more to record (restore then refuses links there)
        }
        return result;
    }

    /// <summary>Case-insensitive path equality without <c>\??\</c>/<c>\\?\</c> prefixes and trailing separators.</summary>
    public static bool SamePath(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>The absolute path a link target points to (relative targets resolved against the link's folder).</summary>
    public static string? Resolve(string linkParent, string target)
    {
        try
        {
            var t = StripPrefix(target);
            if (t.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase) || t.StartsWith("GLOBALROOT", StringComparison.OrdinalIgnoreCase))
                return null; // volume or device paths are not followed
            if (Path.IsPathFullyQualified(t))
                return Path.GetFullPath(t);
            if (Path.IsPathRooted(t)) // "\dir" or "C:dir": relative to the drive of the link
                return t.StartsWith('\\') ? Path.GetFullPath(Path.Join(Path.GetPathRoot(linkParent), t)) : null;
            return Path.GetFullPath(Path.Join(linkParent, t));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// N4: a link target as written by <c>CreateSymbolicLink</c>: the NT prefix <c>\??\</c> (as read back from junctions
    /// and some symbolic links) becomes the Win32 form <c>\\?\</c> (same for <c>\??\UNC\</c>); everything else unchanged.
    /// </summary>
    public static string ToWin32LinkTarget(string target) =>
        target.StartsWith(@"\??\", StringComparison.Ordinal) ? @"\\?\" + target[4..] : target;

    /// <summary>N6: a local drive-letter root such as <c>C:\</c> (not UNC, not a device path).</summary>
    public static bool IsDriveRoot(string root) =>
        root.Length == 3 && char.IsAsciiLetter(root[0]) && root[1] == ':' && root[2] == '\\';

    private static List<string> Segments(string full) =>
        full[Path.GetPathRoot(full)!.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries).ToList();

    private static string StripPrefix(string path)
    {
        if (path.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[8..];
        if (path.StartsWith(@"\??\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path[4..];
        return path;
    }

    private static string Normalize(string path)
    {
        var p = StripPrefix(path);
        return p.Length > 3 ? p.TrimEnd('\\') : p;
    }

    private static WalkResult Fail(RestoreTargetStatus status, string detail) =>
        new(null, false, new RestoreTargetResult(status, detail));
}
