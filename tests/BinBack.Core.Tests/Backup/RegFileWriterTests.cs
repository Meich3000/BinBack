using System.Text;
using Microsoft.Win32;
using BinBack.Core.Backup;

namespace BinBack.Core.Tests.Backup;

public class RegFileWriterTests
{
    private static readonly RegFileKey AllTypes = new(@"HKLM\SOFTWARE\Foo",
    [
        new("", RegistryValueKind.String, "default"),
        new("Sz", RegistryValueKind.String, @"C:\Program Files\Foo ""x"""),
        new("Expand", RegistryValueKind.ExpandString, "%A%"),
        new("Dword", RegistryValueKind.DWord, 42),
        new("Negative", RegistryValueKind.DWord, -1),
        new("Qword", RegistryValueKind.QWord, 1L << 40),
        new("Bin", RegistryValueKind.Binary, new byte[] { 0x01, 0x02, 0xFF }),
        new("Multi", RegistryValueKind.MultiString, new[] { "a", "b" }),
        new("None", RegistryValueKind.None, new byte[] { 0x07 }),
        new(@"Na""me\x", RegistryValueKind.String, "v"),
    ]);

    [Fact]
    public void RegFileWriter_exports_all_value_types()
    {
        var text = RegFileWriter.Format([AllTypes, new RegFileKey(@"HKU\S-1-5-21-1\Software\Foo\Empty", [])]);

        var expected = string.Join("\r\n",
            "Windows Registry Editor Version 5.00",
            "",
            @"[HKEY_LOCAL_MACHINE\SOFTWARE\Foo]",
            @"@=""default""",
            @"""Sz""=""C:\\Program Files\\Foo \""x\""""",
            @"""Expand""=hex(2):25,00,41,00,25,00,00,00",
            @"""Dword""=dword:0000002a",
            @"""Negative""=dword:ffffffff",
            @"""Qword""=hex(b):00,00,00,00,00,01,00,00",
            @"""Bin""=hex:01,02,ff",
            @"""Multi""=hex(7):61,00,00,00,62,00,00,00,00,00",
            @"""None""=hex(0):07",
            @"""Na\""me\\x""=""v""",
            "",
            @"[HKEY_USERS\S-1-5-21-1\Software\Foo\Empty]",
            "",
            "");
        Assert.Equal(expected, text);
    }

    [Fact]
    public void Write_produces_utf16le_with_bom()
    {
        using var stream = new MemoryStream();

        RegFileWriter.Write(stream, [AllTypes]);

        var bytes = stream.ToArray();
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xFE, bytes[1]);
        Assert.Equal(RegFileWriter.Format([AllTypes]), Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2));
    }

    [Fact]
    public void Strings_with_control_characters_are_written_as_hex_sz()
    {
        var text = RegFileWriter.Format([new RegFileKey(@"HKCU\Software\Foo", [new("Lines", RegistryValueKind.String, "a\nb")])]);

        Assert.Contains(@"""Lines""=hex(1):61,00,0a,00,62,00,00,00", text);
    }

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\X", @"HKEY_LOCAL_MACHINE\SOFTWARE\X")]
    [InlineData(@"hkcu\Software\X", @"HKEY_CURRENT_USER\Software\X")]
    [InlineData(@"HKU\S-1-5-18", @"HKEY_USERS\S-1-5-18")]
    [InlineData(@"HKCR\CLSID\{1}", @"HKEY_CLASSES_ROOT\CLSID\{1}")]
    public void Maps_hive_prefixes_both_ways(string shortName, string longName)
    {
        Assert.Equal(longName, RegFileWriter.ToRegFileKeyName(shortName));
        Assert.Equal(shortName, RegFileWriter.FromRegFileKeyName(longName), ignoreCase: true);
    }

    [Fact]
    public void Rejects_unknown_hive_and_unsupported_values()
    {
        Assert.Throws<ArgumentException>(() => RegFileWriter.ToRegFileKeyName(@"HKXX\Software"));
        Assert.False(RegFileWriter.IsSupported(new RegFileValue("x", RegistryValueKind.Unknown, new byte[] { 1 })));
        Assert.False(RegFileWriter.IsSupported(new RegFileValue("x", RegistryValueKind.DWord, "not an int")));
        Assert.False(RegFileWriter.IsSupported(new RegFileValue("line\nbreak", RegistryValueKind.String, "v")));
        Assert.Throws<ArgumentException>(() => RegFileWriter.Format(
            [new RegFileKey(@"HKCU\Software\Foo", [new("x", RegistryValueKind.Unknown, new byte[] { 1 })])]));
    }

    [Fact]
    public void Reader_round_trips_everything_the_writer_produces()
    {
        var keys = new[]
        {
            AllTypes with { Values = [.. AllTypes.Values, new("Lines", RegistryValueKind.String, "a\r\nb"),
                new("EmptyMulti", RegistryValueKind.MultiString, Array.Empty<string>()),
                new("OneEmpty", RegistryValueKind.MultiString, new[] { "" }),
                new("EmptyBin", RegistryValueKind.Binary, Array.Empty<byte>())] },
            new RegFileKey(@"HKCU\Software\Foo\Sub", []),
        };

        var parsed = RegFileReader.Parse(RegFileWriter.Format(keys));

        Assert.Equal(keys.Length, parsed.Count);
        for (var k = 0; k < keys.Length; k++)
        {
            Assert.Equal(keys[k].Path, parsed[k].Path, ignoreCase: true);
            Assert.Equal(keys[k].Values.Count, parsed[k].Values.Count);
            for (var v = 0; v < keys[k].Values.Count; v++)
            {
                Assert.Equal(keys[k].Values[v].Name, parsed[k].Values[v].Name);
                Assert.Equal(keys[k].Values[v].Kind, parsed[k].Values[v].Kind);
                Assert.Equal(keys[k].Values[v].Data, parsed[k].Values[v].Data);
            }
        }
    }

    [Fact]
    public void Reader_accepts_wrapped_hex_lines_and_rejects_deletions()
    {
        var wrapped = "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\Software\\Foo]\r\n\"Bin\"=hex:01,02,\\\r\n  03\r\n";
        var parsed = RegFileReader.Parse(wrapped);
        Assert.Equal(new byte[] { 1, 2, 3 }, parsed[0].Values[0].Data);

        Assert.Throws<FormatException>(() => RegFileReader.Parse(
            "Windows Registry Editor Version 5.00\r\n\r\n[-HKEY_CURRENT_USER\\Software\\Foo]\r\n"));
        Assert.Throws<FormatException>(() => RegFileReader.Parse(
            "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\Software\\Foo]\r\n\"x\"=-\r\n"));
        Assert.Throws<FormatException>(() => RegFileReader.Parse("REGEDIT4\r\n"));
    }
}
