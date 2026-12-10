using System.Globalization;
using System.Text;
using Microsoft.Win32;

namespace BinBack.Core.Backup;

/// <summary>
/// Parses the <c>.reg</c> files written by <see cref="RegFileWriter"/> back into keys and typed values (for restore).
/// Accepts the same subset regedit produces for these types, including hex data wrapped over several lines with a
/// trailing <c>\</c>. Deletion entries (<c>[-…]</c>, <c>"x"=-</c>), unknown hives, unknown <c>hex(n)</c> types and
/// anything else outside that subset throw <see cref="FormatException"/> — a restore never deletes anything.
/// </summary>
public static class RegFileReader
{
    public static IReadOnlyList<RegFileKey> Parse(string text)
    {
        var lines = text.TrimStart('﻿').Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var index = 0;
        while (index < lines.Count && lines[index].Trim().Length == 0)
            index++;
        if (index == lines.Count || lines[index].Trim() != RegFileWriter.Header)
            throw new FormatException("Missing .reg header.");
        index++;

        var keys = new List<RegFileKey>();
        string? path = null;
        List<RegFileValue>? values = null;
        for (; index < lines.Count; index++)
        {
            var line = lines[index];
            if (line.Trim().Length == 0 || line.StartsWith(';'))
                continue;

            if (line.StartsWith('['))
            {
                if (path is not null)
                    keys.Add(new RegFileKey(path, values!));
                if (line.StartsWith("[-", StringComparison.Ordinal) || !line.EndsWith(']'))
                    throw new FormatException($"Unsupported key line: {line}");
                path = FromRegFileKeyName(line[1..^1]);
                values = [];
                continue;
            }

            if (path is null)
                throw new FormatException($"Value outside of a key: {line}");

            var (name, rest) = ParseName(line);
            if (rest.StartsWith("hex", StringComparison.OrdinalIgnoreCase))
            {
                while (rest.EndsWith('\\') && index + 1 < lines.Count)
                    rest = rest[..^1] + lines[++index].Trim();
            }
            values!.Add(ParseData(name, rest));
        }

        if (path is not null)
            keys.Add(new RegFileKey(path, values!));
        return keys;
    }

    private static string FromRegFileKeyName(string name)
    {
        try
        {
            return RegFileWriter.FromRegFileKeyName(name);
        }
        catch (ArgumentException ex)
        {
            throw new FormatException(ex.Message, ex);
        }
    }

    private static (string Name, string Data) ParseName(string line)
    {
        if (line.StartsWith("@=", StringComparison.Ordinal))
            return ("", line[2..]);
        if (!line.StartsWith('"'))
            throw new FormatException($"Invalid value line: {line}");

        var (name, end) = ReadQuoted(line, 0);
        if (end >= line.Length || line[end] != '=')
            throw new FormatException($"Invalid value line: {line}");
        return (name, line[(end + 1)..]);
    }

    /// <summary>Reads a quoted string starting at <paramref name="start"/>; returns it and the index after the closing quote.</summary>
    private static (string Text, int End) ReadQuoted(string s, int start)
    {
        var sb = new StringBuilder();
        for (var i = start + 1; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '"')
                return (sb.ToString(), i + 1);
            if (c == '\\' && i + 1 < s.Length && s[i + 1] is '\\' or '"')
                c = s[++i];
            sb.Append(c);
        }
        throw new FormatException($"Unterminated string: {s}");
    }

    private static RegFileValue ParseData(string name, string data)
    {
        if (data.StartsWith('"'))
        {
            var (text, end) = ReadQuoted(data, 0);
            if (end != data.Length)
                throw new FormatException($"Invalid string data: {data}");
            return new RegFileValue(name, RegistryValueKind.String, text);
        }

        if (data.StartsWith("dword:", StringComparison.OrdinalIgnoreCase))
        {
            if (!uint.TryParse(data[6..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var dword))
                throw new FormatException($"Invalid dword: {data}");
            return new RegFileValue(name, RegistryValueKind.DWord, unchecked((int)dword));
        }

        string type;
        string hex;
        if (data.StartsWith("hex:", StringComparison.OrdinalIgnoreCase))
        {
            type = "3";
            hex = data[4..];
        }
        else if (data.StartsWith("hex(", StringComparison.OrdinalIgnoreCase) && data.IndexOf("):", StringComparison.Ordinal) is > 4 and var close)
        {
            type = data[4..close].ToLowerInvariant();
            hex = data[(close + 2)..];
        }
        else
        {
            throw new FormatException($"Unsupported value data: {data}");
        }

        var bytes = ParseHex(hex);
        return type switch
        {
            "0" => new RegFileValue(name, RegistryValueKind.None, bytes),
            "1" => new RegFileValue(name, RegistryValueKind.String, Utf16WithoutTerminator(bytes)),
            "2" => new RegFileValue(name, RegistryValueKind.ExpandString, Utf16WithoutTerminator(bytes)),
            "3" => new RegFileValue(name, RegistryValueKind.Binary, bytes),
            "4" when bytes.Length == 4 => new RegFileValue(name, RegistryValueKind.DWord, BitConverter.ToInt32(bytes)),
            "7" => new RegFileValue(name, RegistryValueKind.MultiString, MultiString(bytes)),
            "b" when bytes.Length == 8 => new RegFileValue(name, RegistryValueKind.QWord, BitConverter.ToInt64(bytes)),
            _ => throw new FormatException($"Unsupported value type hex({type}) for '{name}'."),
        };
    }

    private static byte[] ParseHex(string hex)
    {
        var parts = hex.Split(',', StringSplitOptions.TrimEntries);
        if (parts is [""])
            return [];
        var bytes = new byte[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length is < 1 or > 2
                || !byte.TryParse(parts[i], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out bytes[i]))
                throw new FormatException($"Invalid hex data: {hex}");
        }
        return bytes;
    }

    private static string Utf16WithoutTerminator(byte[] bytes)
    {
        if (bytes.Length % 2 != 0)
            throw new FormatException("UTF-16 data with odd length.");
        var text = Encoding.Unicode.GetString(bytes);
        return text.EndsWith('\0') ? text[..^1] : text;
    }

    /// <summary>"a\0b\0\0" → [a, b]; "\0" → []; "\0\0" → [""].</summary>
    private static string[] MultiString(byte[] bytes)
    {
        var text = Utf16WithoutTerminator(bytes); // drops the list terminator
        if (text.Length == 0)
            return [];
        if (text.EndsWith('\0'))
            text = text[..^1]; // terminator of the last string
        return text.Split('\0');
    }
}
