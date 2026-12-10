using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BinBack.Core.Platform;

namespace BinBack.Core.Safety;

/// <summary>
/// Brings file-system paths into one canonical form so they can be compared with
/// <see cref="StringComparison.OrdinalIgnoreCase"/>.
/// </summary>
/// <remarks>
/// R49: machine variables (<see cref="MachineVariables"/>) are expanded from the system environment block only
/// (<see cref="IMachineEnvironment"/>), never from this process's environment. R51: every other variable
/// (<c>%APPDATA%</c>, <c>%TEMP%</c>, any name) is NOT expanded and stays literal — this process's environment carries
/// the user's <c>HKCU\Environment</c> (an elevated process could otherwise be redirected, e.g. a display name
/// <c>%EVIL%</c> with <c>EVIL=..\..\ProgramData\Victim</c>). Callers substitute session-user values beforehand
/// (<see cref="IKnownFolders"/>).
/// </remarks>
public static partial class PathNormalizer
{
    /// <summary>Comparison used for all normalized paths.</summary>
    public const StringComparison Comparison = StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// Machine-wide environment variables (names without <c>%</c>, case-insensitive): same value for every account,
    /// so this process may expand them even in another user's or an elevated admin's context (R23, R31). Every other
    /// variable (e.g. <c>%APPDATA%</c>, <c>%TEMP%</c>) is user-dependent.
    /// </summary>
    public static readonly IReadOnlySet<string> MachineVariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "SystemRoot", "windir", "SystemDrive", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "ProgramData",
        "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432", "ALLUSERSPROFILE", "PUBLIC",
    };

    /// <summary>True if <paramref name="path"/> references a variable (<c>%name%</c>) not in <see cref="MachineVariables"/>.</summary>
    public static bool ContainsNonMachineVariable(string path) =>
        VariableReference().Matches(path).Any(m => !MachineVariables.Contains(m.Groups[1].Value));

    [GeneratedRegex(@"%([^%\\]+)%")]
    private static partial Regex VariableReference();

    /// <summary>
    /// R49: expands <c>%name%</c> references. Variables in <see cref="MachineVariables"/> come ONLY from
    /// <paramref name="machine"/> (the system environment block) — never from this process's environment, which under
    /// UAC carries the user's <c>HKCU\Environment</c> overrides (e.g. a planted <c>%SystemRoot%</c>). Other variables come
    /// from <paramref name="otherVariables"/> (null = left as is). Undefined references stay literal, like
    /// <see cref="Environment.ExpandEnvironmentVariables(string)"/>.
    /// </summary>
    public static string ExpandVariables(string text, IMachineEnvironment machine, Func<string, string?>? otherVariables)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(machine);
        return VariableReference().Replace(text, m =>
        {
            var name = m.Groups[1].Value;
            var value = MachineVariables.Contains(name) ? machine.GetMachineVariable(name) : otherVariables?.Invoke(name);
            return string.IsNullOrEmpty(value) ? m.Value : value;
        });
    }

    /// <summary>
    /// Returns the canonical form of <paramref name="path"/>: surrounding whitespace trimmed, machine variables
    /// (<see cref="MachineVariables"/>) expanded from the system environment block — every other <c>%name%</c> stays
    /// literal (R51), <c>\\?\</c>, <c>\??\</c> and <c>\\.\</c> prefixes removed (<c>\\?\UNC\s\x</c> becomes <c>\\s\x</c>),
    /// <c>.</c>/<c>..</c>/<c>/</c>/duplicate separators resolved by <see cref="Path.GetFullPath(string)"/>,
    /// 8.3 short names expanded via <c>GetLongPathName</c> for the longest existing part of the path, and no
    /// trailing separator except for a drive root (<c>C:\</c> stays <c>C:\</c>). Casing is otherwise preserved.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The path is empty, relative, drive-relative (<c>C:foo</c>), rooted without a drive (<c>\foo</c>), a device or
    /// volume path (<c>\\?\Volume{…}\</c>, <c>\\?\GLOBALROOT\…</c>) or otherwise not parseable.
    /// </exception>
    public static string Normalize(string path) => Normalize(path, WindowsMachineEnvironment.Instance);

    /// <summary><see cref="Normalize(string)"/> with an injected machine-variable source (tests).</summary>
    internal static string Normalize(string path, IMachineEnvironment machine)
    {
        ArgumentNullException.ThrowIfNull(path);
        var expanded = ExpandVariables(path.Trim(), machine, otherVariables: null); // R51: no process-env lookup
        if (expanded.Length == 0)
            throw new ArgumentException("Path is empty.", nameof(path));

        expanded = StripDevicePrefix(expanded);
        if (!Path.IsPathFullyQualified(expanded))
            throw new ArgumentException($"Path is not fully qualified: '{path}'.", nameof(path));

        string full;
        try
        {
            full = Path.GetFullPath(expanded);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            throw new ArgumentException($"Path cannot be parsed: '{path}'.", nameof(path), ex);
        }

        return ExpandShortNames(TrimTrailingSeparator(full));
    }

    /// <summary>
    /// True if <paramref name="child"/> lies strictly below <paramref name="parent"/> (separator boundary required:
    /// <c>C:\Foo2</c> is not under <c>C:\Foo</c>). A path is NOT under itself; use <see cref="IsSameOrUnder"/> for that.
    /// Both arguments are normalized first; invalid input throws like <see cref="Normalize"/>.
    /// </summary>
    public static bool IsUnder(string child, string parent) => IsUnderNormalized(Normalize(child), Normalize(parent));

    /// <summary>True if <paramref name="child"/> equals <paramref name="parent"/> or lies below it (both normalized first).</summary>
    public static bool IsSameOrUnder(string child, string parent)
    {
        var c = Normalize(child);
        var p = Normalize(parent);
        return string.Equals(c, p, Comparison) || IsUnderNormalized(c, p);
    }

    /// <summary><see cref="IsUnder"/> for two already normalized paths.</summary>
    internal static bool IsUnderNormalized(string child, string parent) =>
        child.Length > parent.Length
        && child.StartsWith(parent, Comparison)
        && (parent.EndsWith('\\') || child[parent.Length] == '\\');

    private static string StripDevicePrefix(string path)
    {
        foreach (var prefix in new[] { @"\\?\", @"\??\", @"\\.\" })
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            var rest = path[prefix.Length..];
            if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + rest[4..];
            if (rest.Length >= 3 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && rest[2] is '\\' or '/')
                return rest;
            throw new ArgumentException($"Device and volume paths are not supported: '{path}'.", nameof(path));
        }
        return path;
    }

    /// <summary>
    /// Expands 8.3 short names (they always contain '~'). If the full path does not exist, the longest existing
    /// ancestor is expanded and the missing tail is appended unchanged.
    /// </summary>
    private static string ExpandShortNames(string fullPath)
    {
        if (!fullPath.Contains('~'))
            return fullPath;

        var tail = new Stack<string>();
        for (var current = fullPath; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            var longPath = GetLongPath(current);
            if (longPath is not null)
                return tail.Count == 0 ? longPath : Path.Join([longPath, .. tail]);
            tail.Push(Path.GetFileName(current));
        }
        return fullPath;
    }

    private static string? GetLongPath(string path)
    {
        var required = GetLongPathNameW(path, null, 0);
        if (required == 0)
            return null;

        var buffer = new char[required];
        var length = GetLongPathNameW(path, buffer, required);
        return length == 0 || length >= required ? null : new string(buffer, 0, (int)length);
    }

    private static string TrimTrailingSeparator(string path)
    {
        var rootLength = Path.GetPathRoot(path)?.Length ?? 0;
        var end = path.Length;
        while (end > rootLength && path[end - 1] == '\\')
            end--;
        return path[..end];
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string shortPath, char[]? buffer, uint bufferLength);
}
