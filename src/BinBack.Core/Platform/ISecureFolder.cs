namespace BinBack.Core.Platform;

/// <summary>
/// R38/R41: the tool's own data folders (<c>%ProgramData%\BinBack</c>, <c>\Backups</c>, <c>\Logs</c>) and everything
/// the app writes into them must not be writable or owned by standard users — the elevated app reads backups from there
/// and replays them on restore. Default <c>%ProgramData%</c> permissions would let any user plant manifests or junctions.
/// Trusted owners are Administrators and SYSTEM only (<see cref="TrustedOwners"/>).
/// </summary>
public interface ISecureFolder
{
    /// <summary>
    /// Makes sure <paramref name="path"/> exists and is safe. A missing folder is created with a protected DACL
    /// (inheritance disabled; only BUILTIN\Administrators and SYSTEM, full control; owner Administrators). An existing
    /// folder is only checked, never changed: it must not be a reparse point, must be owned by Administrators or
    /// SYSTEM, and no other principal may have write/modify/create rights.
    /// </summary>
    /// <exception cref="UnsafeBackupFolderException">The folder is unsafe or cannot be created.</exception>
    void EnsureSecure(string path);

    /// <summary>
    /// Creates a folder (one level, no-op if it exists) inside an already secured folder, with owner Administrators and
    /// the protected Administrators/SYSTEM-only DACL. True = created by this call; false = it already existed.
    /// </summary>
    bool CreateDirectory(string path);

    /// <summary>
    /// Creates a new file (fails if it exists) inside an already secured folder, with owner Administrators and the
    /// protected Administrators/SYSTEM-only DACL, and returns it opened for writing.
    /// </summary>
    Stream CreateFile(string path);

    /// <summary>
    /// True if the existing file or folder is no reparse point and is owned by Administrators or SYSTEM.
    /// False for anything else, including read errors. Never throws.
    /// </summary>
    bool HasTrustedOwner(string path);
}

/// <summary>A data folder of the tool failed the R38 check; the UI shows <see cref="Exception.Message"/>.</summary>
public sealed class UnsafeBackupFolderException : Exception
{
    public UnsafeBackupFolderException(string path, string reason, Exception? inner = null)
        : base($"Unsafe data folder '{path}': {reason}", inner)
    {
        FolderPath = path;
        Reason = reason;
    }

    public string FolderPath { get; }

    public string Reason { get; }
}
