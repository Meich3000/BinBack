using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using BinBack.App.Resources;
using BinBack.App.Services;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.App.Tests;

public class RegeditPathTests
{
    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\A", RegArch.X64,
        @"Computer\HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\A")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\A", RegArch.X86,
        @"Computer\HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\A")]
    [InlineData(@"hklm\Software\WOW6432Node\Microsoft\X", RegArch.X86, @"Computer\HKEY_LOCAL_MACHINE\Software\WOW6432Node\Microsoft\X")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet", RegArch.X86, @"Computer\HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\B", RegArch.X64,
        @"Computer\HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\B")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Software\X", RegArch.X86, @"Computer\HKEY_USERS\S-1-5-21-1-2-3-1001\Software\X")]
    [InlineData(@"HKCR\Installer\Products\ABC", RegArch.X64, @"Computer\HKEY_CLASSES_ROOT\Installer\Products\ABC")]
    public void Converts_core_paths_to_regedit_locations(string path, RegArch arch, string expected)
    {
        Assert.Equal(expected, RegeditPath.For(path, arch));
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"HKXX\Software")]
    public void Rejects_unknown_hives(string path)
    {
        Assert.ThrowsAny<ArgumentException>(() => RegeditPath.For(path, RegArch.X64));
    }
}

public class WindowsShellLauncherTests
{
    private static readonly WindowsShellLauncher Launcher = new(WindowsMachineEnvironment.Instance, new WindowsRegistryView());

    [Fact]
    public void Existing_local_directory_is_openable()
    {
        var folder = Directory.CreateTempSubdirectory("BinBack.Tests.");
        try
        {
            Assert.Equal(folder.FullName.TrimEnd('\\'), Launcher.ResolveOpenableFolder(folder.FullName), ignoreCase: true);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void Machine_variables_are_expanded()
    {
        Assert.NotNull(Launcher.ResolveOpenableFolder(@"%SystemRoot%\System32"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"\\server\share\Tool")]
    [InlineData(@"\\?\C:\Windows")]
    [InlineData(@"%LOCALAPPDATA%\Programs")]
    [InlineData(@"%USERPROFILE%")]
    [InlineData(@"Programs\Tool")]
    [InlineData(@"C:\BinBack.Tests.missing\Tool")]
    [InlineData(@"%SystemRoot%\explorer.exe")] // a file, not a folder
    [InlineData(@"C:\Tools\A,B")] // R56: explorer.exe treats ',' as an option separator
    [InlineData(@"%SystemRoot%\System32,")]
    public void Everything_else_is_not_openable(string? location)
    {
        Assert.Null(Launcher.ResolveOpenableFolder(location));
    }

    [Fact]
    public void Existing_folder_with_a_comma_is_not_openable()
    {
        var root = Directory.CreateTempSubdirectory("BinBack.Tests.");
        try
        {
            var folder = root.CreateSubdirectory("Foo,Inc");
            Assert.True(folder.Exists);
            Assert.Null(Launcher.ResolveOpenableFolder(folder.FullName));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Folder_that_is_a_junction_is_not_openable()
    {
        var root = Directory.CreateTempSubdirectory("BinBack.Tests.");
        try
        {
            var target = root.CreateSubdirectory("target");
            var link = Path.Combine(root.FullName, "link");
            CreateJunction(link, target.FullName); // junctions need no symlink privilege: always asserted

            Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
            Assert.NotNull(Launcher.ResolveOpenableFolder(target.FullName));
            Assert.Null(Launcher.ResolveOpenableFolder(link));
        }
        finally
        {
            var link = Path.Combine(root.FullName, "link");
            if (Directory.Exists(link))
                Directory.Delete(link); // non-recursive: removes only the junction, never the target through it
            root.Delete(recursive: true);
        }
    }

    /// <summary><c>cmd /c mklink /J</c> from System32 (both paths are inside the test's own temp folder).</summary>
    private static void CreateJunction(string link, string target)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, target })
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0 && Directory.Exists(link), $"mklink /J failed: {output}");
    }
}

public class RegistryProgramDetailsSourceTests : IDisposable
{
    private readonly string _keyPath = $@"HKCU\Software\BinBack.Tests\{Guid.NewGuid():N}";

    public void Dispose()
    {
        new WindowsRegistryView().DeleteKeyTree(_keyPath, RegArch.X64);
    }

    [Fact]
    public void Lists_all_values_with_type_and_text_default_value_first()
    {
        var registry = new WindowsRegistryView();
        registry.CreateKey(_keyPath, RegArch.X64);
        registry.SetValue(_keyPath, "", RegistryValueKind.String, "default", RegArch.X64);
        registry.SetValue(_keyPath, "DisplayName", RegistryValueKind.String, "Tool", RegArch.X64);
        registry.SetValue(_keyPath, "DisplayIcon", RegistryValueKind.ExpandString, @"%ProgramFiles%\Tool\t.exe", RegArch.X64);
        registry.SetValue(_keyPath, "EstimatedSize", RegistryValueKind.DWord, 1234, RegArch.X64);
        registry.SetValue(_keyPath, "Big", RegistryValueKind.QWord, -1L, RegArch.X64);
        registry.SetValue(_keyPath, "Blob", RegistryValueKind.Binary, new byte[] { 0x01, 0xAB }, RegArch.X64);
        registry.SetValue(_keyPath, "Lines", RegistryValueKind.MultiString, new[] { "a", "b" }, RegArch.X64);

        var program = new InstalledProgram("Exe|t", "Tool", null, null, ProgramKind.Exe, ProgramScope.User, RegArch.X64,
            null, null, null, null, null, null, null, _keyPath, false, false, null, null, null);
        var values = new RegistryProgramDetailsSource(registry).Load(program);

        Assert.Equal(
        [
            new DetailValue(Strings.Detail_DefaultValue, "REG_SZ", "default"),
            new DetailValue("Big", "REG_QWORD", "0xffffffffffffffff (18446744073709551615)"),
            new DetailValue("Blob", "REG_BINARY", "01 AB"),
            new DetailValue("DisplayIcon", "REG_EXPAND_SZ", @"%ProgramFiles%\Tool\t.exe"),
            new DetailValue("DisplayName", "REG_SZ", "Tool"),
            new DetailValue("EstimatedSize", "REG_DWORD", "0x000004d2 (1234)"),
            new DetailValue("Lines", "REG_MULTI_SZ", "a | b"),
        ], values);
    }

    [Fact]
    public void Long_binary_data_is_truncated()
    {
        var text = RegistryProgramDetailsSource.FormatData(new RegistryValueData(RegistryValueKind.Binary, new byte[100]));

        Assert.EndsWith(" …", text, StringComparison.Ordinal);
        Assert.Equal(RegistryProgramDetailsSource.MaxBinaryBytes, text.Split(' ').Count(p => p == "00"));
    }

    [Fact]
    public void Store_rows_without_key_yield_no_values()
    {
        var program = new InstalledProgram("Store|x", "X", null, null, ProgramKind.Store, ProgramScope.User, RegArch.X64,
            null, null, null, null, null, null, null, "", false, false, null, "x_1.0_x64__a", "x_a");

        Assert.Empty(new RegistryProgramDetailsSource(new WindowsRegistryView()).Load(program));
    }
}
