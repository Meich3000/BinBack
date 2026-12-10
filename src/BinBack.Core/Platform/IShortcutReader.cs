namespace BinBack.Core.Platform;

/// <summary>Reads the target of a shell link (<c>.lnk</c>).</summary>
public interface IShortcutReader
{
    /// <summary>
    /// The raw target path of the link (environment variables NOT expanded, because this process may run under
    /// another account than the session user), or null if the link has no file-system target (e.g. advertised MSI
    /// shortcuts, shell namespace targets) or cannot be read. Never throws and never modifies the link.
    /// </summary>
    string? GetTarget(string lnkPath);
}
