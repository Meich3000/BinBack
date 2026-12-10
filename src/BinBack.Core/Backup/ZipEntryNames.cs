namespace BinBack.Core.Backup;

/// <summary>
/// Deterministic, reversible mapping between absolute Windows paths and ZIP entry names:
/// <c>C:\Program Files\Foo\x.dll</c> ↔ <c>C/Program Files/Foo/x.dll</c>, <c>\\server\share\x</c> ↔ <c>UNC/server/share/x</c>
/// (<c>\\?\</c> long-path prefixes are dropped). Restore never derives a target path from an entry name — the target
/// comes from the manifest — but entry names are still checked with <see cref="IsSafe"/> (zip-slip).
/// </summary>
public static class ZipEntryNames
{
    private const string Unc = "UNC";

    /// <summary>Entry name for a fully qualified path; throws <see cref="ArgumentException"/> for anything else.</summary>
    public static string FromPath(string fullPath)
    {
        var p = fullPath.Replace('/', '\\');
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            p = @"\\" + p[8..];
        else if (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal))
            p = p[4..];

        string head;
        string rest;
        if (p.StartsWith(@"\\", StringComparison.Ordinal))
        {
            head = Unc;
            rest = p[2..];
        }
        else if (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':' && (p.Length == 2 || p[2] == '\\'))
        {
            head = char.ToUpperInvariant(p[0]).ToString();
            rest = p[2..];
        }
        else
        {
            throw new ArgumentException($"Not a fully qualified path: '{fullPath}'.", nameof(fullPath));
        }

        var segments = rest.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s.TrimEnd('.', ' ').Length == 0 || s.Contains(':')))
            throw new ArgumentException($"Path cannot be mapped to an entry name: '{fullPath}'.", nameof(fullPath));
        if (head == Unc && segments.Length < 2)
            throw new ArgumentException($"UNC path without share: '{fullPath}'.", nameof(fullPath));
        return string.Join('/', segments.Prepend(head));
    }

    /// <summary>Inverse of <see cref="FromPath"/> (for display and tests; restore uses the manifest's paths).</summary>
    public static string ToPath(string entryName)
    {
        if (!IsSafe(entryName))
            throw new ArgumentException($"Unsafe entry name: '{entryName}'.", nameof(entryName));

        var segments = entryName.TrimEnd('/').Split('/');
        if (segments[0] == Unc)
            return @"\\" + string.Join('\\', segments[1..]);
        if (segments[0].Length == 1 && char.IsAsciiLetterUpper(segments[0][0]))
            return segments[0] + @":\" + string.Join('\\', segments[1..]);
        throw new ArgumentException($"Entry name has no drive or UNC root: '{entryName}'.", nameof(entryName));
    }

    /// <summary>
    /// False for empty or rooted names, backslashes, drive colons and segments that are empty or consist only of dots
    /// and spaces (<c>.</c>, <c>..</c>, <c>...</c>, <c>.. </c> — Win32 trims trailing dots/spaces, so these could all
    /// act as parent references). A single trailing <c>/</c> (directory prefix) is allowed.
    /// </summary>
    public static bool IsSafe(string entryName)
    {
        if (string.IsNullOrEmpty(entryName) || entryName.StartsWith('/') || entryName.Contains('\\') || entryName.Contains(':'))
            return false;

        var name = entryName.EndsWith('/') ? entryName[..^1] : entryName;
        return name.Length > 0 && name.Split('/').All(s => s.TrimEnd('.', ' ').Length > 0);
    }
}
