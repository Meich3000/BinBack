using System.Runtime.InteropServices;
using BinBack.Core.Safety;

namespace BinBack.Core.Tests.Safety;

public class PathNormalizerTests
{
    private static readonly string ProgramFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

    [Fact]
    public void Normalize_expands_env_trims_and_strips_prefix()
    {
        var fromEnv = PathNormalizer.Normalize(@"%ProgramFiles%\Foo\");
        var fromPrefixed = PathNormalizer.Normalize($@"\\?\{ProgramFiles.ToUpperInvariant()}\foo");

        Assert.Equal(fromEnv, fromPrefixed, ignoreCase: true);
        Assert.Equal($@"{ProgramFiles}\Foo", fromEnv, ignoreCase: true);
        Assert.False(fromEnv.EndsWith('\\'));
    }

    [Theory]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"c:\", @"c:\")]
    [InlineData(@"C:\Foo\..\", @"C:\")]
    [InlineData(@"C:\Foo\\Bar\\", @"C:\Foo\Bar")]
    [InlineData(@"C:/Foo/Bar/", @"C:\Foo\Bar")]
    [InlineData(@"C:\Foo\.\Bar\..\Baz", @"C:\Foo\Baz")]
    [InlineData(@"  C:\Foo  ", @"C:\Foo")]
    [InlineData(@"\??\C:\Foo\x.sys", @"C:\Foo\x.sys")]
    [InlineData(@"\\.\C:\Foo", @"C:\Foo")]
    [InlineData(@"\\?\UNC\server\share\dir\", @"\\server\share\dir")]
    [InlineData(@"\\server\share\dir\", @"\\server\share\dir")]
    public void Normalize_canonicalizes_and_keeps_drive_root(string input, string expected)
    {
        Assert.Equal(expected, PathNormalizer.Normalize(input), ignoreCase: true);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"relative\path")]
    [InlineData(@"C:relative")]
    [InlineData(@"C:")]
    [InlineData(@"\rooted\but\no\drive")]
    [InlineData(@"\\?\Volume{12345678-1234-1234-1234-123456789012}\x")]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume1\Windows")]
    [InlineData("%BINBACK_SURELY_UNDEFINED_VAR%\\x")]
    public void Normalize_rejects_empty_relative_and_device_paths(string input)
    {
        Assert.Throws<ArgumentException>(() => PathNormalizer.Normalize(input));
    }

    [Fact]
    public void Normalize_expands_8dot3_short_names_of_existing_paths()
    {
        var shortPath = GetShortPath(ProgramFiles);
        if (string.Equals(shortPath, ProgramFiles, StringComparison.OrdinalIgnoreCase))
            return; // 8.3 name generation disabled on this volume - nothing to expand

        Assert.Equal(ProgramFiles, PathNormalizer.Normalize(shortPath), ignoreCase: true);
    }

    [Fact]
    public void Normalize_expands_short_names_in_existing_ancestor_of_missing_path()
    {
        var shortPath = GetShortPath(ProgramFiles);
        if (string.Equals(shortPath, ProgramFiles, StringComparison.OrdinalIgnoreCase))
            return;

        var missing = $@"{shortPath}\BinBack-{Guid.NewGuid():N}\sub\file.txt";
        var expected = $@"{ProgramFiles}\{missing[(shortPath.Length + 1)..]}";

        Assert.Equal(expected, PathNormalizer.Normalize(missing), ignoreCase: true);
    }

    [Fact]
    public void IsUnder_requires_separator_boundary()
    {
        Assert.False(PathNormalizer.IsUnder(@"C:\Program Files\Foo2", @"C:\Program Files\Foo"));
        Assert.False(PathNormalizer.IsUnder(@"C:\Program Files\Foo2\x.dll", @"C:\Program Files\Foo"));
        Assert.True(PathNormalizer.IsUnder(@"C:\Program Files\Foo\x.dll", @"C:\Program Files\Foo"));
        Assert.True(PathNormalizer.IsUnder(@"c:\program files\foo\BAR", @"C:\Program Files\Foo\"));
        Assert.True(PathNormalizer.IsUnder(@"C:\x", @"C:\"));
        Assert.False(PathNormalizer.IsUnder(@"D:\x", @"C:\"));
    }

    [Fact]
    public void IsUnder_is_false_for_the_path_itself_IsSameOrUnder_is_true()
    {
        Assert.False(PathNormalizer.IsUnder(@"C:\Program Files\Foo\", @"C:\program files\foo"));
        Assert.False(PathNormalizer.IsUnder(@"C:\", @"C:\"));
        Assert.True(PathNormalizer.IsSameOrUnder(@"C:\Program Files\Foo\", @"C:\program files\foo"));
        Assert.True(PathNormalizer.IsSameOrUnder(@"C:\Program Files\Foo\x", @"C:\program files\foo"));
        Assert.False(PathNormalizer.IsSameOrUnder(@"C:\Program Files\Foo2", @"C:\program files\foo"));
        Assert.False(PathNormalizer.IsUnder(@"C:\Program Files", @"C:\Program Files\Foo"));
    }

    private static string GetShortPath(string path)
    {
        var buffer = new char[1024];
        var length = GetShortPathNameW(path, buffer, (uint)buffer.Length);
        Assert.True(length > 0 && length < buffer.Length, $"GetShortPathName failed for '{path}'.");
        return new string(buffer, 0, (int)length);
    }

    [Theory]
    [InlineData(@"%ProgramFiles(x86)%\A\u.exe", false)]
    [InlineData(@"%SystemRoot%\x.exe %windir%", false)]
    [InlineData(@"%programdata%\A", false)]
    [InlineData(@"C:\A\b.exe", false)]
    [InlineData(@"%APPDATA%\A\u.exe", true)]
    [InlineData(@"%ProgramFiles%\A\%TEMP%\u.exe", true)]
    public void ContainsNonMachineVariable_uses_shared_allow_list(string path, bool expected) =>
        Assert.Equal(expected, PathNormalizer.ContainsNonMachineVariable(path));

    [Fact]
    public void Machine_variables_come_only_from_the_machine_source_R49()
    {
        // The fake's machine values differ from this process's environment: if Normalize used the process environment
        // (where HKCU\Environment can override %ProgramFiles%/%SystemRoot% under UAC), the result would differ.
        var machine = new Fakes.FakeMachineEnvironment();
        machine.Variables["ProgramFiles"] = @"D:\MachinePF";
        machine.Variables["SystemRoot"] = @"D:\MachineWin";

        Assert.Equal(@"D:\MachinePF\A", PathNormalizer.Normalize(@"%ProgramFiles%\A", machine));
        Assert.Equal(@"D:\MachineWin\System32", PathNormalizer.Normalize(@"%systemroot%\System32", machine));
    }

    [Fact]
    public void Normalize_never_expands_non_machine_variables_R51()
    {
        var name = $"BINBACK_EVIL_{Guid.NewGuid():N}"; // unique: no other test sees it
        Environment.SetEnvironmentVariable(name, @"..\..\..\..\ProgramData\Victim");
        try
        {
            Assert.Equal($@"C:\Users\u\AppData\Roaming\%{name}%",
                PathNormalizer.Normalize($@"C:\Users\u\AppData\Roaming\%{name}%"));
            Assert.Throws<ArgumentException>(() => PathNormalizer.Normalize($@"%{name}%\x")); // stays relative
            Assert.Throws<ArgumentException>(() => PathNormalizer.Normalize(@"%TEMP%\x"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void ExpandVariables_takes_other_variables_only_from_the_given_source()
    {
        var machine = new Fakes.FakeMachineEnvironment();

        Assert.Equal(@"C:\Windows\x %TEMP%\y",
            PathNormalizer.ExpandVariables(@"%windir%\x %TEMP%\y", machine, otherVariables: null));
        Assert.Equal(@"C:\Windows\x T\y %UNDEFINED%",
            PathNormalizer.ExpandVariables(@"%windir%\x %TEMP%\y %UNDEFINED%", machine, n => n == "TEMP" ? "T" : null));
        Assert.Equal(@"C:\Program Files\x",
            PathNormalizer.ExpandVariables(@"%ProgramFiles%\x", machine, _ => @"C:\Users\u\evil")); // never for machine names
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string longPath, char[] buffer, uint bufferLength);
}
