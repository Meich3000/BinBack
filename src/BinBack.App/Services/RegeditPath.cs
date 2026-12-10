using BinBack.Core.Model;

namespace BinBack.App.Services;

/// <summary>Converts a registry path of the Core (<c>HKLM\…</c>) into the form Regedit shows (<c>Computer\HKEY_LOCAL_MACHINE\…</c>).</summary>
public static class RegeditPath
{
    private static readonly (string Short, string Long)[] Hives =
    [
        ("HKLM", "HKEY_LOCAL_MACHINE"),
        ("HKCU", "HKEY_CURRENT_USER"),
        ("HKU", "HKEY_USERS"),
        ("HKCR", "HKEY_CLASSES_ROOT"),
    ];

    /// <summary>
    /// Regedit location of <paramref name="registryKeyPath"/> read in view <paramref name="arch"/>. Regedit shows the 32-bit
    /// view of <c>HKLM\SOFTWARE</c> under <c>WOW6432Node</c>, so 32-bit HKLM\SOFTWARE paths get it inserted.
    /// </summary>
    /// <exception cref="ArgumentException">Empty path or unknown hive prefix.</exception>
    public static string For(string registryKeyPath, RegArch arch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registryKeyPath);
        var separator = registryKeyPath.IndexOf('\\');
        var hive = separator < 0 ? registryKeyPath : registryKeyPath[..separator];
        var rest = separator < 0 ? "" : registryKeyPath[(separator + 1)..].Trim('\\');

        var longHive = Hives.FirstOrDefault(h => h.Short.Equals(hive, StringComparison.OrdinalIgnoreCase)
                                                 || h.Long.Equals(hive, StringComparison.OrdinalIgnoreCase)).Long
                       ?? throw new ArgumentException($"Unknown registry hive in '{registryKeyPath}'.", nameof(registryKeyPath));

        const string software = "SOFTWARE";
        if (arch == RegArch.X86 && longHive == "HKEY_LOCAL_MACHINE"
            && (rest.Equals(software, StringComparison.OrdinalIgnoreCase)
                || rest.StartsWith(software + "\\", StringComparison.OrdinalIgnoreCase))
            && !rest.StartsWith(software + "\\WOW6432Node", StringComparison.OrdinalIgnoreCase))
        {
            rest = rest.Length == software.Length
                ? rest + "\\WOW6432Node"
                : string.Concat(rest.AsSpan(0, software.Length), "\\WOW6432Node", rest.AsSpan(software.Length));
        }

        return rest.Length == 0 ? $@"Computer\{longHive}" : $@"Computer\{longHive}\{rest}";
    }
}
