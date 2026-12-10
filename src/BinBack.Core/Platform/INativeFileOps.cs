namespace BinBack.Core.Platform;

/// <summary>What a backed-up file system entry was; it is only deleted if it still is exactly that.</summary>
public enum DeleteEntryKind
{
    /// <summary>A regular file (no junction/symbolic link).</summary>
    File,

    /// <summary>A real directory (no junction/symbolic link); deleted only if empty.</summary>
    Directory,

    /// <summary>A junction or symbolic link (file or directory): deleted as the link itself, never its target.</summary>
    Link,
}

public enum NativeDeleteStatus
{
    /// <summary>Deleted by this call.</summary>
    Deleted,

    /// <summary>Nothing at the path (or one of its folders is missing).</summary>
    NotFound,

    /// <summary>A directory that still has entries; nothing deleted. <c>FinalPath</c> is set.</summary>
    NotEmpty,

    /// <summary>
    /// In use (sharing violation, mapped image, deletion refused through an opened handle, …); nothing deleted.
    /// <c>FinalPath</c> is the entry's verified location (its pinned parent's final path plus its name) — the candidate
    /// for delete-on-reboot.
    /// </summary>
    Locked,

    /// <summary>
    /// R46: the entry cannot even be opened for deletion — its permissions deny it to the administrator. Not "in use":
    /// never registered for delete-on-reboot (the Session Manager would delete it as SYSTEM, overriding the ACL).
    /// </summary>
    AccessDenied,

    /// <summary>
    /// Not deleted for safety reasons: an unrecorded junction/symbolic link on the way, the entry is not where it belongs,
    /// or it is no longer of the recorded kind. <c>Detail</c> says why.
    /// </summary>
    Refused,

    /// <summary>Any other error; nothing known to be deleted. <c>Detail</c> says why.</summary>
    Failed,
}

/// <param name="FinalPath">For <see cref="NativeDeleteStatus.Locked"/>/<see cref="NativeDeleteStatus.NotEmpty"/>: the
/// entry's real location as a plain local path (<c>C:\…</c>, links resolved, no <c>\\?\</c> prefix).</param>
public sealed record NativeDeleteResult(NativeDeleteStatus Status, string? FinalPath = null, string? Detail = null);

/// <summary>
/// Deleting leftovers in the file system for the elevated app (R44) and delete-on-reboot (R44b, spec 7.4).
/// </summary>
public interface INativeFileOps
{
    /// <summary>
    /// R44: deletes exactly one entry without ever following a junction/symbolic link planted by someone else. The path
    /// is walked from the volume root like a restore (<see cref="SafePathWalker.WalkExisting"/>): every folder on the way
    /// is pinned, and a link on the way is only followed if <paramref name="allowed"/> recorded it identically at backup
    /// time. The entry is opened relative to its pinned parent without following it, must still be of
    /// <paramref name="kind"/> and inside that parent (R42), and is deleted through that handle (read-only attribute
    /// ignored). A directory is only deleted if it is empty; never recursively. Never throws for I/O problems.
    /// </summary>
    NativeDeleteResult Delete(string path, DeleteEntryKind kind, IReadOnlyList<ReparseAncestor> allowed);

    /// <summary>
    /// R44b: true if a principal other than Administrators, SYSTEM or TrustedInstaller could change what
    /// <paramref name="path"/> (a file or folder, not followed) leads to: its owner is someone else, or an allow ACE that
    /// applies to it grants such a principal write/append/create-child/delete-child/delete/write-attributes/WRITE_DAC/
    /// WRITE_OWNER (incl. GENERIC_WRITE/GENERIC_ALL); for a volume root (<c>C:\</c>) only delete-child, WRITE_DAC,
    /// WRITE_OWNER and GENERIC_ALL count (standard users may create folders there). Also true if it cannot be checked.
    /// </summary>
    bool IsWritableByNonAdmins(string path);

    /// <summary>True if <paramref name="path"/> itself is a reparse point (not followed); also true if it cannot be read.</summary>
    bool IsReparsePoint(string path);

    /// <summary>
    /// <c>MoveFileEx(path, null, MOVEFILE_DELAY_UNTIL_REBOOT)</c>: the Session Manager deletes the file — or the folder,
    /// if it is empty then — by path at the next start. False if it could not be registered.
    /// </summary>
    bool MoveFileExDelayed(string path);
}
