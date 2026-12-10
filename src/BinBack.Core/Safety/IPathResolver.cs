namespace BinBack.Core.Safety;

/// <summary>
/// Resolves junctions, symbolic links and other reparse points to the path the OS actually opens
/// (R17: protected roots must not be reachable through links such as <c>C:\Users\All Users</c> → <c>C:\ProgramData</c>).
/// </summary>
public interface IPathResolver
{
    /// <summary>
    /// Returns the final path of <paramref name="normalizedPath"/>: the longest existing prefix resolved through all
    /// links, with the non-existing tail appended unchanged. If no part of the path exists, the input is returned
    /// unchanged. Returns <c>null</c> when an existing prefix cannot be resolved (callers treat this as protected).
    /// The result is not necessarily normalized and may be a non-drive path (e.g. UNC).
    /// </summary>
    string? Resolve(string normalizedPath);
}
