namespace BinBack.Core.Platform;

/// <summary>
/// A name-surrogate reparse point (junction or symbolic link) on the way to a backed-up finding, recorded at backup
/// time (R40). On restore such a reparse point is only followed if it still exists at exactly this path with exactly
/// this target (both as reported by the restore target, compared case-insensitively without <c>\??\</c>/<c>\\?\</c>).
/// </summary>
public sealed record ReparseAncestor(string Path, string Target)
{
    /// <summary>
    /// I2: true if both recordings name the same links in the same order with the same targets (compared like a
    /// restore does, <see cref="SafePathWalker.SamePath"/>); null counts as empty.
    /// </summary>
    public static bool SameChain(IReadOnlyList<ReparseAncestor>? a, IReadOnlyList<ReparseAncestor>? b)
    {
        a ??= [];
        b ??= [];
        if (a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!SafePathWalker.SamePath(a[i].Path, b[i].Path) || !SafePathWalker.SamePath(a[i].Target, b[i].Target))
                return false;
        }
        return true;
    }
}

public enum RestoreTargetStatus
{
    /// <summary>Written (file, link) or created (folder).</summary>
    Created,

    /// <summary>The target already exists: for a folder this means "merge", for files and links a conflict.</summary>
    AlreadyExists,

    /// <summary>Something else is in the way (e.g. a file where a folder is needed); <c>Detail</c> = its path.</summary>
    Conflict,

    /// <summary>Not written for safety reasons (unrecorded junction/symlink in the path, …); <c>Detail</c> = why.</summary>
    Refused,
}

public sealed record RestoreTargetResult(RestoreTargetStatus Status, string? Detail = null);

/// <summary>
/// Writes restored files, folders and links for the elevated restore without following junctions or symbolic links
/// planted by other users (R40). Every path is walked from the volume root: each existing component must be a real
/// directory (pinned against rename/delete/replacement while the operation runs) or a reparse point recorded in
/// <c>allowed</c> with the same target (then the walk continues, pinned, along that target). Missing folders are created
/// and verified the same way. Files are created with CREATE_NEW and their attributes and timestamps are set through the
/// open handle, never by path. Nothing is ever overwritten. R42: every component and everything created must lie in its
/// pinned parent (final path = parent's final path plus its name), otherwise it is refused and what this call created
/// there is deleted through its handle.
/// </summary>
/// <remarks>
/// N3: while one call runs, the folders on its path (and the links followed) are held open with share mode READ only.
/// Other programs can still read them, but cannot rename, move or delete those folders, or open them for writing, until
/// the call returns (one file, folder or link at a time — typically milliseconds). A program that tries in that moment
/// gets a sharing violation.
/// </remarks>
public interface IRestoreTarget
{
    /// <summary>
    /// Backup time: the name-surrogate reparse points met while walking the existing part of
    /// <paramref name="directory"/> from its root (following each one). Read-only; stops at the first missing component.
    /// </summary>
    IReadOnlyList<ReparseAncestor> RecordAncestors(string directory);

    /// <summary>Creates the folder (and missing parents); <paramref name="attributes"/> only for a newly created folder.</summary>
    RestoreTargetResult CreateDirectory(string path, FileAttributes attributes, IReadOnlyList<ReparseAncestor> allowed);

    /// <summary>Creates a new file with <paramref name="content"/>, then sets attributes and last write time via its handle.</summary>
    RestoreTargetResult CreateFile(string path, Stream content, FileAttributes attributes, DateTime? lastWriteTimeUtc,
        IReadOnlyList<ReparseAncestor> allowed);

    /// <summary>Creates a symbolic link inside a pinned, verified parent folder.</summary>
    RestoreTargetResult CreateSymbolicLink(string path, string linkTarget, bool isDirectory, IReadOnlyList<ReparseAncestor> allowed);
}
