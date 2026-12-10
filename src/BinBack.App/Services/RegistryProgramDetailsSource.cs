using System.Globalization;
using Microsoft.Win32;
using BinBack.App.Resources;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.App.Services;

/// <summary><see cref="IProgramDetailsSource"/> over <see cref="IRegistryView.GetTypedValues"/>.</summary>
public sealed class RegistryProgramDetailsSource(IRegistryView registry) : IProgramDetailsSource
{
    /// <summary>Binary data longer than this is shown truncated.</summary>
    internal const int MaxBinaryBytes = 64;

    public IReadOnlyList<DetailValue> Load(InstalledProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (string.IsNullOrWhiteSpace(program.RegistryKeyPath))
            return [];

        return registry.GetTypedValues(program.RegistryKeyPath, program.Arch)
            .OrderBy(v => v.Key.Length == 0 ? 0 : 1)
            .ThenBy(v => v.Key, StringComparer.OrdinalIgnoreCase)
            .Select(v => new DetailValue(v.Key.Length == 0 ? Strings.Detail_DefaultValue : v.Key, KindName(v.Value.Kind),
                FormatData(v.Value)))
            .ToList();
    }

    internal static string KindName(RegistryValueKind kind) => kind switch
    {
        RegistryValueKind.String => "REG_SZ",
        RegistryValueKind.ExpandString => "REG_EXPAND_SZ",
        RegistryValueKind.DWord => "REG_DWORD",
        RegistryValueKind.QWord => "REG_QWORD",
        RegistryValueKind.Binary => "REG_BINARY",
        RegistryValueKind.MultiString => "REG_MULTI_SZ",
        RegistryValueKind.None => "REG_NONE",
        _ => "?",
    };

    internal static string FormatData(RegistryValueData value)
    {
        var culture = CultureInfo.InvariantCulture;
        return value.Data switch
        {
            null => "",
            string text => text,
            int dword => string.Format(culture, "0x{0:x8} ({1})", dword, unchecked((uint)dword)),
            long qword => string.Format(culture, "0x{0:x16} ({1})", qword, unchecked((ulong)qword)),
            string[] lines => string.Join(" | ", lines),
            byte[] bytes => FormatBytes(bytes),
            var other => Convert.ToString(other, culture) ?? "",
        };
    }

    private static string FormatBytes(byte[] bytes)
    {
        var shown = Convert.ToHexString(bytes, 0, Math.Min(bytes.Length, MaxBinaryBytes));
        var pairs = string.Join(' ', Enumerable.Range(0, shown.Length / 2).Select(i => shown.Substring(i * 2, 2)));
        return bytes.Length > MaxBinaryBytes ? pairs + " …" : pairs;
    }
}
