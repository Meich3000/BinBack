using System.Globalization;
using System.Text;
using Microsoft.Win32;

namespace BinBack.Core.Backup;

/// <summary>One value of a <c>.reg</c> export. Data uses the forms of <see cref="Platform.RegistryValueData"/>.</summary>
public sealed record RegFileValue(string Name, RegistryValueKind Kind, object Data);

/// <summary>One key of a <c>.reg</c> export; <paramref name="Path"/> uses the short hive prefix (<c>HKLM\…</c>).</summary>
public sealed record RegFileKey(string Path, IReadOnlyList<RegFileValue> Values);

/// <summary>
/// Writes registry keys in the regedit export format (<c>Windows Registry Editor Version 5.00</c>, UTF-16LE with BOM,
/// CRLF) so that a backup can also be imported with <c>reg import</c> / regedit.
/// <list type="bullet">
/// <item>Key header <c>[HKEY_LOCAL_MACHINE\…]</c>; short prefixes HKLM/HKCU/HKU/HKCR are mapped to the long names.</item>
/// <item>Default value <c>@=</c>; value names escape <c>\</c> and <c>"</c>.</item>
/// <item>REG_SZ as <c>"…"</c> (escaping <c>\</c> and <c>"</c>); a string with control characters (line breaks, NUL)
/// cannot be written as a quoted string and is written as <c>hex(1):</c> instead.</item>
/// <item>EXPAND_SZ <c>hex(2):</c>, DWORD <c>dword:xxxxxxxx</c>, QWORD <c>hex(b):</c>, BINARY <c>hex:</c>,
/// MULTI_SZ <c>hex(7):</c>, NONE <c>hex(0):</c>; strings in hex form are UTF-16LE with terminating NUL.</item>
/// <item>Hex data stays on one line (valid for <c>reg import</c>; regedit's 80-column wrapping is optional).</item>
/// </list>
/// Values that cannot be represented (<see cref="RegistryValueKind.Unknown"/>, data not matching the kind, names or
/// key paths with line breaks) are rejected — check <see cref="IsSupported"/> first.
/// </summary>
public static class RegFileWriter
{
    public const string Header = "Windows Registry Editor Version 5.00";

    private static readonly (string Short, string Long)[] Hives =
    [
        ("HKLM", "HKEY_LOCAL_MACHINE"),
        ("HKCU", "HKEY_CURRENT_USER"),
        ("HKU", "HKEY_USERS"),
        ("HKCR", "HKEY_CLASSES_ROOT"),
    ];

    /// <summary><c>HKLM\X</c> → <c>HKEY_LOCAL_MACHINE\X</c>; unknown prefixes throw <see cref="ArgumentException"/>.</summary>
    public static string ToRegFileKeyName(string path) => MapHive(path, toLong: true);

    /// <summary><c>HKEY_LOCAL_MACHINE\X</c> → <c>HKLM\X</c>; unknown prefixes throw <see cref="ArgumentException"/>.</summary>
    public static string FromRegFileKeyName(string name) => MapHive(name, toLong: false);

    /// <summary>True if the key path can be written as a header line.</summary>
    public static bool IsSupportedKeyPath(string path) => !HasLineBreak(path);

    /// <summary>True if the value can be written exactly (and read back by <see cref="RegFileReader"/>).</summary>
    public static bool IsSupported(RegFileValue value) =>
        !HasLineBreak(value.Name) && value.Kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString => value.Data is string,
            RegistryValueKind.DWord => value.Data is int,
            RegistryValueKind.QWord => value.Data is long,
            RegistryValueKind.Binary or RegistryValueKind.None => value.Data is byte[],
            RegistryValueKind.MultiString => value.Data is string[] list && list.All(s => !s.Contains('\0')),
            _ => false,
        };

    /// <summary>The complete file text (header, one block per key, trailing blank line).</summary>
    public static string Format(IEnumerable<RegFileKey> keys)
    {
        var sb = new StringBuilder();
        sb.Append(Header).Append("\r\n\r\n");
        foreach (var key in keys)
        {
            if (!IsSupportedKeyPath(key.Path))
                throw new ArgumentException($"Key path cannot be written to a .reg file: '{key.Path}'.", nameof(keys));

            sb.Append('[').Append(ToRegFileKeyName(key.Path)).Append("]\r\n");
            foreach (var value in key.Values)
            {
                if (!IsSupported(value))
                    throw new ArgumentException($"Value '{value.Name}' ({value.Kind}) cannot be written to a .reg file.", nameof(keys));

                sb.Append(value.Name.Length == 0 ? "@" : Quote(value.Name)).Append('=').Append(FormatData(value)).Append("\r\n");
            }
            sb.Append("\r\n");
        }
        return sb.ToString();
    }

    /// <summary>Writes <see cref="Format"/> as UTF-16LE with BOM.</summary>
    public static void Write(Stream stream, IEnumerable<RegFileKey> keys)
    {
        var text = Format(keys);
        var encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        stream.Write(encoding.GetPreamble());
        stream.Write(encoding.GetBytes(text));
    }

    private static string FormatData(RegFileValue value) => value.Kind switch
    {
        RegistryValueKind.String when ((string)value.Data).Any(char.IsControl) => "hex(1):" + Hex(Utf16Z((string)value.Data)),
        RegistryValueKind.String => Quote((string)value.Data),
        RegistryValueKind.ExpandString => "hex(2):" + Hex(Utf16Z((string)value.Data)),
        RegistryValueKind.DWord => "dword:" + unchecked((uint)(int)value.Data).ToString("x8", CultureInfo.InvariantCulture),
        RegistryValueKind.QWord => "hex(b):" + Hex(BitConverter.GetBytes((long)value.Data)),
        RegistryValueKind.Binary => "hex:" + Hex((byte[])value.Data),
        RegistryValueKind.None => "hex(0):" + Hex((byte[])value.Data),
        RegistryValueKind.MultiString => "hex(7):" + Hex(Encoding.Unicode.GetBytes(
            string.Concat(((string[])value.Data).Select(s => s + "\0")) + "\0")),
        _ => throw new ArgumentException($"Unsupported value kind {value.Kind}."),
    };

    private static byte[] Utf16Z(string s) => Encoding.Unicode.GetBytes(s + "\0");

    private static string Hex(byte[] bytes) =>
        string.Join(',', bytes.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));

    private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static bool HasLineBreak(string s) => s.Contains('\r') || s.Contains('\n');

    private static string MapHive(string path, bool toLong)
    {
        var trimmed = path.Trim('\\'); // M4: separators only; key names may start or end with spaces
        var sep = trimmed.IndexOf('\\');
        var hive = sep < 0 ? trimmed : trimmed[..sep];
        var rest = sep < 0 ? "" : trimmed[sep..];
        foreach (var (shortName, longName) in Hives)
        {
            if (hive.Equals(toLong ? shortName : longName, StringComparison.OrdinalIgnoreCase))
                return (toLong ? longName : shortName) + rest;
        }
        throw new ArgumentException($"Unsupported registry hive in '{path}'.", nameof(path));
    }
}
