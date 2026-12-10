using System.Diagnostics.CodeAnalysis;

namespace BinBack.Core.Msi;

/// <summary>
/// Conversion between an MSI product/component code (<c>{XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}</c>) and the
/// "packed" 32-hex-digit form Windows Installer uses as registry key and value names.
/// Packing reverses the characters of the first three groups and swaps the two characters of every byte in the
/// last two groups; the transform is its own inverse.
/// </summary>
public static class MsiGuid
{
    // Length of each GUID group in hex digits; the first three are reversed whole, the rest byte-wise.
    private static readonly int[] GroupLengths = [8, 4, 4, 4, 12];

    /// <summary>Packs a code given with or without braces, any case. Returns 32 uppercase hex digits.</summary>
    /// <exception cref="ArgumentException">The code is not a GUID in braced or dashed form.</exception>
    public static string Pack(string productCode)
    {
        if (!TryNormalize(productCode, out var normalized))
            throw new ArgumentException($"Not a valid MSI code: '{productCode}'.", nameof(productCode));
        return Transform(normalized.Replace("-", "").Trim('{', '}'));
    }

    /// <summary>Unpacks 32 hex digits (any case) into <c>{UPPERCASE-GUID}</c> with braces.</summary>
    /// <exception cref="ArgumentException">The input is not exactly 32 hex digits.</exception>
    public static string Unpack(string packed)
    {
        if (packed is null || packed.Length != 32 || !packed.All(Uri.IsHexDigit))
            throw new ArgumentException($"Not a packed MSI code: '{packed}'.", nameof(packed));

        var hex = Transform(packed.ToUpperInvariant());
        return $"{{{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}}}";
    }

    /// <summary>
    /// True if <paramref name="code"/> is a GUID in braced (<c>{…}</c>) or dashed form; <paramref name="normalized"/>
    /// is then <c>{UPPERCASE-GUID}</c>. Other GUID notations (32 digits, parentheses, hex lists) are rejected.
    /// </summary>
    public static bool TryNormalize(string? code, [NotNullWhen(true)] out string? normalized)
    {
        normalized = null;
        if (code is null)
            return false;
        if (!Guid.TryParseExact(code, "B", out var guid) && !Guid.TryParseExact(code, "D", out guid))
            return false;
        normalized = guid.ToString("B").ToUpperInvariant();
        return true;
    }

    private static string Transform(string hex32)
    {
        var result = new char[32];
        var start = 0;
        for (var group = 0; group < GroupLengths.Length; group++)
        {
            var length = GroupLengths[group];
            for (var i = 0; i < length; i++)
            {
                var source = group < 3
                    ? start + length - 1 - i      // reverse whole group
                    : start + (i ^ 1);            // swap the two nibbles of each byte
                result[start + i] = char.ToUpperInvariant(hex32[source]);
            }
            start += length;
        }
        return new string(result);
    }
}
