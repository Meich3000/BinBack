using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace BinBack.Core.Platform;

/// <summary>
/// R49: machine-wide values that must not come from this process's environment. Under UAC an elevated process inherits
/// the user's <c>HKCU\Environment</c>, where a standard user can override even <c>%SystemRoot%</c>/<c>%windir%</c>/
/// <c>%ProgramFiles%</c> (SilentCleanup precedent) — expanding those from the process environment would let the user
/// redirect what the elevated tool starts or judges.
/// </summary>
public interface IMachineEnvironment
{
    /// <summary>The system folder (<c>GetSystemDirectory</c>), e.g. <c>C:\Windows\System32</c>.</summary>
    string System32 { get; }

    /// <summary>Value of a variable in the SYSTEM environment block only (no user/process values); null if undefined.</summary>
    string? GetMachineVariable(string name);
}

/// <summary>
/// <see cref="IMachineEnvironment"/> over <see cref="Environment.SpecialFolder.System"/> (<c>GetSystemDirectory</c>) and
/// <c>ExpandEnvironmentStringsForUserW(hToken = NULL)</c>, which expands from the system variables only. Values are
/// cached per name (the system environment does not change while the tool runs).
/// </summary>
public sealed class WindowsMachineEnvironment : IMachineEnvironment
{
    private const int MaxLength = 32767;

    private readonly ConcurrentDictionary<string, string?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public static WindowsMachineEnvironment Instance { get; } = new();

    public string System32 { get; } = Environment.GetFolderPath(Environment.SpecialFolder.System);

    public string? GetMachineVariable(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return name.Contains('%') ? null : _cache.GetOrAdd(name, Query);
    }

    private static string? Query(string name)
    {
        var reference = $"%{name}%";
        var buffer = new StringBuilder(MaxLength);
        if (!ExpandEnvironmentStringsForUserW(IntPtr.Zero, reference, buffer, MaxLength))
            return null;

        var value = buffer.ToString();
        return value.Length == 0 || string.Equals(value, reference, StringComparison.Ordinal) ? null : value;
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ExpandEnvironmentStringsForUserW(IntPtr token, string source, StringBuilder destination, int size);
}
