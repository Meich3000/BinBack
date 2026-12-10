using System.Globalization;

namespace BinBack.Core.Inventory;

/// <summary>
/// Tolerant parsers for raw Uninstall registry values. Registry data is written by arbitrary installers and is often
/// malformed; every method returns null instead of throwing.
/// </summary>
public static class RegistryValueParser
{
    private static readonly string[] InstallDateFormats = ["yyyyMMdd", "yyyy-MM-dd"];

    /// <summary>
    /// File path from a <c>DisplayIcon</c> value: a quoted path is unquoted, an unquoted path loses a trailing
    /// icon index (<c>,0</c> / <c>,-101</c>). Environment variables are not expanded.
    /// </summary>
    public static string? ParseIconPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var text = value.Trim();
        if (text.StartsWith('"'))
            return Unquote(text);

        var comma = text.LastIndexOf(',');
        if (comma >= 0 && int.TryParse(text[(comma + 1)..].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            text = text[..comma];

        return NullIfBlank(text);
    }

    /// <summary>
    /// Executable path of a command line such as <c>UninstallString</c>: a quoted path is taken as is; otherwise the
    /// longest prefix ending in <c>.exe</c> (case-insensitive, followed by whitespace or the end). Null if neither applies.
    /// </summary>
    public static string? ParseCommandExecutable(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        var text = command.Trim();
        if (text.StartsWith('"'))
            return Unquote(text);

        for (var end = text.LastIndexOf(".exe", StringComparison.OrdinalIgnoreCase);
             end >= 0;
             end = end == 0 ? -1 : text.LastIndexOf(".exe", end - 1, StringComparison.OrdinalIgnoreCase))
        {
            var after = end + ".exe".Length;
            if (after == text.Length || char.IsWhiteSpace(text[after]))
                return text[..after];
        }

        return null;
    }

    /// <summary>
    /// Every possible executable path of a command line (R13): a quoted path alone (as in
    /// <see cref="ParseCommandExecutable"/>); otherwise every prefix ending in <c>.exe</c> (case-insensitive, followed by
    /// whitespace or the end), shortest first. Empty if none applies. Environment variables are not expanded.
    /// </summary>
    /// <remarks>
    /// The longest prefix alone can end inside an argument (<c>C:\A\u.exe /log C:\L\x.exe</c>), so callers checking
    /// for a missing uninstaller must test all candidates.
    /// </remarks>
    public static IReadOnlyList<string> ParseCommandExecutableCandidates(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return [];

        var text = command.Trim();
        if (text.StartsWith('"'))
            return Unquote(text) is { } quoted ? [quoted] : [];

        var candidates = new List<string>();
        for (var end = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
             end >= 0;
             end = text.IndexOf(".exe", end + 1, StringComparison.OrdinalIgnoreCase))
        {
            var after = end + ".exe".Length;
            if (after == text.Length || char.IsWhiteSpace(text[after]))
                candidates.Add(text[..after]);
        }
        return candidates;
    }

    /// <summary><c>InstallDate</c> as <c>yyyyMMdd</c> (registry standard) or <c>yyyy-MM-dd</c>, string or integer.</summary>
    public static DateOnly? ParseInstallDate(object? value)
    {
        var text = value switch
        {
            string s => s.Trim(),
            int i => i.ToString(CultureInfo.InvariantCulture),
            long l => l.ToString(CultureInfo.InvariantCulture),
            _ => null,
        };

        return text is not null
               && DateOnly.TryParseExact(text, InstallDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
    }

    /// <summary>
    /// <c>EstimatedSize</c> in KB: REG_DWORD (read as unsigned), REG_QWORD, or a non-negative numeric string.
    /// </summary>
    public static long? ParseSizeKb(object? value) => value switch
    {
        int i => (uint)i,
        long l when l >= 0 => l,
        string s when long.TryParse(s.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) => n,
        _ => null,
    };

    /// <summary>Integer flag such as <c>SystemComponent</c> or <c>WindowsInstaller</c>; null if not numeric.</summary>
    internal static long? ParseInteger(object? value) => value switch
    {
        int i => i,
        long l => l,
        string s when long.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) => n,
        _ => null,
    };

    /// <summary>Non-blank string value, trimmed; null for other types (REG_MULTI_SZ, binary, numbers).</summary>
    internal static string? ParseString(object? value) => value is string s ? NullIfBlank(s.Trim()) : null;

    private static string? Unquote(string text)
    {
        var close = text.IndexOf('"', 1);
        return NullIfBlank(close < 0 ? text[1..] : text[1..close]);
    }

    private static string? NullIfBlank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
