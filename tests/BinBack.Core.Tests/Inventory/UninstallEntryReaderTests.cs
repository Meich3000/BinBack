using BinBack.Core.Inventory;
using BinBack.Core.Model;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Inventory;

public class UninstallEntryReaderTests
{
    private const string MachineUninstall = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Sid = "S-1-5-21-1";
    private const string UserUninstall = @"HKU\S-1-5-21-1\Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Guid1 = "{11111111-2222-3333-4444-555555555555}";

    private static InstalledProgram Single(FakeRegistryView reg) => Assert.Single(new UninstallEntryReader(reg).ReadAll(Sid));

    [Fact]
    public void Reads_machine_x64_x86_and_user_hives()
    {
        var reg = new FakeRegistryView();
        reg.SetValue($@"{MachineUninstall}\App64", "DisplayName", "App 64", RegArch.X64);
        reg.SetValue($@"{MachineUninstall}\App32", "DisplayName", "App 32", RegArch.X86);
        reg.SetValue($@"{UserUninstall}\AppUser", "DisplayName", "App User", RegArch.X64);
        reg.SetValue(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Hkcu", "DisplayName", "Not read", RegArch.X64);

        var programs = new UninstallEntryReader(reg).ReadAll(Sid).OrderBy(p => p.DisplayName).ToList();

        Assert.Equal(3, programs.Count);

        var a32 = programs[0];
        Assert.Equal("App 32", a32.DisplayName);
        Assert.Equal(ProgramScope.Machine, a32.Scope);
        Assert.Equal(RegArch.X86, a32.Arch);
        Assert.Equal("Machine|X86|App32", a32.Id);
        Assert.Equal($@"{MachineUninstall}\App32", a32.RegistryKeyPath);

        var a64 = programs[1];
        Assert.Equal("App 64", a64.DisplayName);
        Assert.Equal(ProgramScope.Machine, a64.Scope);
        Assert.Equal(RegArch.X64, a64.Arch);
        Assert.Equal("Machine|X64|App64", a64.Id);
        Assert.Equal($@"{MachineUninstall}\App64", a64.RegistryKeyPath);

        var user = programs[2];
        Assert.Equal("App User", user.DisplayName);
        Assert.Equal(ProgramScope.User, user.Scope);
        Assert.Equal(RegArch.X64, user.Arch);
        Assert.Equal("User|X64|AppUser", user.Id);
        Assert.Equal($@"{UserUninstall}\AppUser", user.RegistryKeyPath);
    }

    [Fact]
    public void Reads_all_display_values()
    {
        var reg = new FakeRegistryView();
        var key = $@"{MachineUninstall}\Full";
        reg.SetValue(key, "DisplayName", "Full App");
        reg.SetValue(key, "Publisher", "Vendor");
        reg.SetValue(key, "DisplayVersion", "1.2.3");
        reg.SetValue(key, "InstallLocation", @"C:\Program Files\Full");
        reg.SetValue(key, "UninstallString", @"""C:\Program Files\Full\uninst.exe""");
        reg.SetValue(key, "QuietUninstallString", @"""C:\Program Files\Full\uninst.exe"" /S");
        reg.SetValue(key, "DisplayIcon", @"C:\Program Files\Full\full.exe,0");
        reg.SetValue(key, "EstimatedSize", 2048);
        reg.SetValue(key, "InstallDate", "20221124");

        var p = Single(reg);

        Assert.Equal("Vendor", p.Publisher);
        Assert.Equal("1.2.3", p.Version);
        Assert.Equal(@"C:\Program Files\Full", p.InstallLocation);
        Assert.Equal(@"""C:\Program Files\Full\uninst.exe""", p.UninstallString);
        Assert.Equal(@"""C:\Program Files\Full\uninst.exe"" /S", p.QuietUninstallString);
        Assert.Equal(@"C:\Program Files\Full\full.exe,0", p.DisplayIcon);
        Assert.Equal(2048, p.EstimatedSizeKb);
        Assert.Equal(new DateOnly(2022, 11, 24), p.InstallDate);
        Assert.Equal(ProgramKind.Exe, p.Kind);
        Assert.Null(p.ProductCode);
        Assert.False(p.IsSystemComponent);
        Assert.False(p.HasParent);
        Assert.Null(p.BundleProviderKey);
        Assert.Null(p.PackageFullName);
        Assert.Null(p.PackageFamilyName);
    }

    [Fact]
    public void Msi_detected_by_WindowsInstaller_flag_or_msiexec_string()
    {
        var reg = new FakeRegistryView();
        reg.SetValue($@"{MachineUninstall}\{Guid1}", "DisplayName", "Flag");
        reg.SetValue($@"{MachineUninstall}\{Guid1}", "WindowsInstaller", 1);
        const string guid2 = "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}";
        reg.SetValue($@"{MachineUninstall}\{guid2}", "DisplayName", "String", RegArch.X86);
        reg.SetValue($@"{MachineUninstall}\{guid2}", "UninstallString", $"MsiExec.exe /X{guid2}", RegArch.X86);
        reg.SetValue($@"{MachineUninstall}\Modify", "DisplayName", "Modify");
        reg.SetValue($@"{MachineUninstall}\Modify", "ModifyPath", "msiexec.exe /I{00000000-0000-0000-0000-000000000000}");
        reg.SetValue($@"{MachineUninstall}\FullPath", "DisplayName", "FullPath");
        reg.SetValue($@"{MachineUninstall}\FullPath", "UninstallString", @"C:\Windows\System32\MsiExec.exe /X{00000000-0000-0000-0000-000000000000}");
        reg.SetValue($@"{MachineUninstall}\Exe", "DisplayName", "Exe");
        reg.SetValue($@"{MachineUninstall}\Exe", "WindowsInstaller", 0);
        reg.SetValue($@"{MachineUninstall}\Exe", "UninstallString", @"C:\x\uninst.exe");

        var programs = new UninstallEntryReader(reg).ReadAll(Sid).ToDictionary(p => p.DisplayName);

        Assert.Equal(ProgramKind.Msi, programs["Flag"].Kind);
        Assert.Equal(Guid1, programs["Flag"].ProductCode);
        Assert.Equal(ProgramKind.Msi, programs["String"].Kind);
        Assert.Equal(guid2, programs["String"].ProductCode);
        Assert.Equal(ProgramKind.Msi, programs["Modify"].Kind);
        Assert.Null(programs["Modify"].ProductCode);
        Assert.Equal(ProgramKind.Msi, programs["FullPath"].Kind);
        Assert.Equal(ProgramKind.Exe, programs["Exe"].Kind);
        Assert.Null(programs["Exe"].ProductCode);
    }

    [Fact]
    public void ProductCode_only_for_guid_shaped_key_names()
    {
        var reg = new FakeRegistryView();
        reg.SetValue($@"{MachineUninstall}\{{1234}}", "DisplayName", "Short");
        reg.SetValue($@"{MachineUninstall}\{{1234}}", "WindowsInstaller", 1);
        reg.SetValue($@"{MachineUninstall}\11111111-2222-3333-4444-555555555555", "DisplayName", "NoBraces");
        reg.SetValue($@"{MachineUninstall}\{{11111111-2222-3333-4444-555555555555}}.KB1", "DisplayName", "Suffix");
        reg.SetValue($@"{MachineUninstall}\{{abcdef01-2222-3333-4444-555555555555}}", "DisplayName", "Lower");

        var programs = new UninstallEntryReader(reg).ReadAll(Sid).ToDictionary(p => p.DisplayName);

        Assert.Null(programs["Short"].ProductCode);
        Assert.Null(programs["NoBraces"].ProductCode);
        Assert.Null(programs["Suffix"].ProductCode);
        Assert.Equal("{abcdef01-2222-3333-4444-555555555555}", programs["Lower"].ProductCode);
    }

    [Fact]
    public void Skips_entries_without_DisplayName()
    {
        var reg = new FakeRegistryView();
        reg.SetValue($@"{MachineUninstall}\NoName", "UninstallString", @"C:\x\u.exe");
        reg.SetValue($@"{MachineUninstall}\Blank", "DisplayName", "   ");
        reg.SetValue($@"{MachineUninstall}\NotString", "DisplayName", 42);
        reg.AddKey($@"{MachineUninstall}\Empty");
        reg.SetValue($@"{MachineUninstall}\Named", "DisplayName", "Named");

        var p = Single(reg);

        Assert.Equal("Named", p.DisplayName);
    }

    [Fact]
    public void Flags_SystemComponent_and_ParentKeyName()
    {
        var reg = new FakeRegistryView();
        reg.SetValue($@"{MachineUninstall}\Sys", "DisplayName", "Sys");
        reg.SetValue($@"{MachineUninstall}\Sys", "SystemComponent", 1);
        reg.SetValue($@"{MachineUninstall}\Patch", "DisplayName", "Patch");
        reg.SetValue($@"{MachineUninstall}\Patch", "ParentKeyName", "OfficeParent");
        reg.SetValue($@"{MachineUninstall}\Plain", "DisplayName", "Plain");
        reg.SetValue($@"{MachineUninstall}\Plain", "SystemComponent", 0);
        reg.SetValue($@"{MachineUninstall}\Plain", "ParentKeyName", "");

        var programs = new UninstallEntryReader(reg).ReadAll(Sid).ToDictionary(p => p.DisplayName);

        Assert.Equal(3, programs.Count);
        Assert.True(programs["Sys"].IsSystemComponent);
        Assert.False(programs["Sys"].HasParent);
        Assert.True(programs["Patch"].HasParent);
        Assert.False(programs["Patch"].IsSystemComponent);
        Assert.False(programs["Plain"].IsSystemComponent);
        Assert.False(programs["Plain"].HasParent);
    }

    [Fact]
    public void Survives_malformed_values()
    {
        var reg = new FakeRegistryView();
        var a = $@"{MachineUninstall}\A";
        reg.SetValue(a, "DisplayName", "A");
        reg.SetValue(a, "EstimatedSize", "12345");
        reg.SetValue(a, "InstallDate", "2022-11-24");
        reg.SetValue(a, "DisplayIcon", @"""C:\Program Files\A\a.exe"",0");
        reg.SetValue(a, "UninstallString", @"C:\Program Files\A\unins000.exe /SILENT");
        var b = $@"{MachineUninstall}\B";
        reg.SetValue(b, "DisplayName", "B");
        reg.SetValue(b, "EstimatedSize", new byte[] { 1, 2 });
        reg.SetValue(b, "InstallDate", "junk");
        reg.SetValue(b, "Publisher", new[] { "multi", "sz" });
        reg.SetValue(b, "DisplayVersion", null);
        reg.SetValue(b, "SystemComponent", "garbage");
        reg.SetValue(b, "WindowsInstaller", new byte[] { 1 });

        var programs = new UninstallEntryReader(reg).ReadAll(Sid).ToDictionary(p => p.DisplayName);

        var pa = programs["A"];
        Assert.Equal(12345, pa.EstimatedSizeKb);
        Assert.Equal(new DateOnly(2022, 11, 24), pa.InstallDate);
        Assert.Equal(@"C:\Program Files\A\a.exe", RegistryValueParser.ParseIconPath(pa.DisplayIcon));
        Assert.Equal(@"C:\Program Files\A\unins000.exe", RegistryValueParser.ParseCommandExecutable(pa.UninstallString));

        var pb = programs["B"];
        Assert.Null(pb.EstimatedSizeKb);
        Assert.Null(pb.InstallDate);
        Assert.Null(pb.Publisher);
        Assert.Null(pb.Version);
        Assert.False(pb.IsSystemComponent);
        Assert.Equal(ProgramKind.Exe, pb.Kind);
    }

    [Fact]
    public void Reads_BundleProviderKey()
    {
        var reg = new FakeRegistryView();
        reg.SetValue($@"{MachineUninstall}\{Guid1}", "DisplayName", "Bundle", RegArch.X86);
        reg.SetValue($@"{MachineUninstall}\{Guid1}", "BundleProviderKey", "{BBBBBBBB-0000-0000-0000-000000000000}", RegArch.X86);
        reg.SetValue($@"{MachineUninstall}\{Guid1}", "UninstallString", @"""C:\ProgramData\Package Cache\{x}\setup.exe"" /uninstall", RegArch.X86);

        var p = Single(reg);

        Assert.Equal("{BBBBBBBB-0000-0000-0000-000000000000}", p.BundleProviderKey);
        Assert.Equal(ProgramKind.Exe, p.Kind);
    }

    [Fact]
    public void Skips_unreadable_uninstall_key_and_unreadable_entries()
    {
        var reg = new FakeRegistryView();
        reg.AddUnreadableKey(MachineUninstall, RegArch.X64);
        reg.SetValue($@"{MachineUninstall}\Ok", "DisplayName", "Ok", RegArch.X86);
        reg.AddUnreadableKey($@"{MachineUninstall}\Locked", RegArch.X86);
        reg.SetValue($@"{UserUninstall}\User", "DisplayName", "User");

        var programs = new UninstallEntryReader(reg).ReadAll(Sid).Select(p => p.Id).Order().ToList();

        Assert.Equal(["Machine|X86|Ok", "User|X64|User"], programs);
    }

    [Fact]
    public void Missing_keys_and_blank_sid_yield_machine_entries_only()
    {
        var reg = new FakeRegistryView();
        Assert.Empty(new UninstallEntryReader(reg).ReadAll(Sid));

        reg.SetValue($@"{MachineUninstall}\M", "DisplayName", "M");
        reg.SetValue($@"{UserUninstall}\U", "DisplayName", "U");

        var p = Assert.Single(new UninstallEntryReader(reg).ReadAll(""));
        Assert.Equal("Machine|X64|M", p.Id);
    }

    [Theory]
    [InlineData("20221124")]
    [InlineData("2022-11-24")]
    [InlineData(" 20221124 ")]
    [InlineData(20221124)]
    [InlineData(20221124L)]
    public void ParseInstallDate_accepts_registry_formats(object value) =>
        Assert.Equal(new DateOnly(2022, 11, 24), RegistryValueParser.ParseInstallDate(value));

    [Theory]
    [InlineData("junk")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("20221324")]
    [InlineData("24.11.2022")]
    [InlineData(0)]
    public void ParseInstallDate_rejects_garbage(object? value) =>
        Assert.Null(RegistryValueParser.ParseInstallDate(value));

    [Fact]
    public void ParseSizeKb_accepts_int_long_and_numeric_string()
    {
        Assert.Equal(12345L, RegistryValueParser.ParseSizeKb(12345));
        Assert.Equal(5_000_000_000L, RegistryValueParser.ParseSizeKb(5_000_000_000L));
        Assert.Equal(12345L, RegistryValueParser.ParseSizeKb("12345"));
        Assert.Equal(12345L, RegistryValueParser.ParseSizeKb(" 12345 "));
        Assert.Equal(4_294_967_295L, RegistryValueParser.ParseSizeKb(-1)); // REG_DWORD is unsigned
        Assert.Null(RegistryValueParser.ParseSizeKb("12 MB"));
        Assert.Null(RegistryValueParser.ParseSizeKb("-5"));
        Assert.Null(RegistryValueParser.ParseSizeKb(""));
        Assert.Null(RegistryValueParser.ParseSizeKb(null));
        Assert.Null(RegistryValueParser.ParseSizeKb(new byte[] { 1 }));
        Assert.Null(RegistryValueParser.ParseSizeKb(new[] { "1" }));
    }

    [Theory]
    [InlineData(@"""C:\Program Files\A\a.exe"",0", @"C:\Program Files\A\a.exe")]
    [InlineData(@"C:\Program Files\A\a.exe,0", @"C:\Program Files\A\a.exe")]
    [InlineData(@"C:\Program Files\A\a.exe,-101", @"C:\Program Files\A\a.exe")]
    [InlineData(@"C:\Program Files\A\a.ico", @"C:\Program Files\A\a.ico")]
    [InlineData(@"  ""C:\A\a.exe""  ", @"C:\A\a.exe")]
    [InlineData(@"""C:\A\unterminated.exe", @"C:\A\unterminated.exe")]
    [InlineData(@"""""", null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void ParseIconPath_strips_quotes_and_icon_index(string? input, string? expected) =>
        Assert.Equal(expected, RegistryValueParser.ParseIconPath(input));

    [Theory]
    [InlineData(@"C:\Program Files\A\unins000.exe /SILENT", @"C:\Program Files\A\unins000.exe")]
    [InlineData(@"""C:\Program Files\A\uninst.exe"" /S", @"C:\Program Files\A\uninst.exe")]
    [InlineData(@"C:\Program Files\A\uninst.EXE", @"C:\Program Files\A\uninst.EXE")]
    [InlineData(@"C:\Tools\my.exe.files\u.exe /x", @"C:\Tools\my.exe.files\u.exe")]
    [InlineData("MsiExec.exe /X{11111111-2222-3333-4444-555555555555}", "MsiExec.exe")]
    [InlineData(@"""C:\A\uninst.bat""", @"C:\A\uninst.bat")]
    [InlineData(@"C:\A\uninst.bat /q", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseCommandExecutable_extracts_executable(string? input, string? expected) =>
        Assert.Equal(expected, RegistryValueParser.ParseCommandExecutable(input));

    [Theory]
    [InlineData(@"C:\A\u.exe /log C:\L\x.exe", new[] { @"C:\A\u.exe", @"C:\A\u.exe /log C:\L\x.exe" })]
    [InlineData(@"C:\Program Files\A\unins000.exe /SILENT", new[] { @"C:\Program Files\A\unins000.exe" })]
    [InlineData(@"C:\Tools\my.exe.files\u.exe /x", new[] { @"C:\Tools\my.exe.files\u.exe" })]
    [InlineData(@"""C:\A\uninst.exe"" /S C:\B\c.exe", new[] { @"C:\A\uninst.exe" })]
    [InlineData(@"""C:\A\uninst.bat""", new[] { @"C:\A\uninst.bat" })]
    [InlineData(@"C:\A\uninst.bat /q", new string[0])]
    [InlineData("", new string[0])]
    [InlineData(null, new string[0])]
    public void ParseCommandExecutableCandidates_returns_every_exe_prefix(string? input, string[] expected) =>
        Assert.Equal(expected, RegistryValueParser.ParseCommandExecutableCandidates(input));

    [Theory]
    [InlineData("MsiExec.exe /X{11111111-2222-3333-4444-555555555555}", true)]
    [InlineData("MsiExec /I{11111111-2222-3333-4444-555555555555}", true)]
    [InlineData("  msiexec.exe /x{11111111-2222-3333-4444-555555555555}", true)]
    [InlineData(@"C:\Windows\System32\MsiExec.exe /X{11111111-2222-3333-4444-555555555555}", true)]
    [InlineData(@"""C:\Windows\System32\msiexec.exe"" /x {11111111-2222-3333-4444-555555555555}", true)]
    [InlineData(@"""MsiExec.exe"" /x", true)]
    [InlineData("MsiExecWrapper.exe /x", false)]
    [InlineData(@"""C:\Tools\MsiExecHelper.exe"" /x", false)]
    [InlineData(@"C:\Tools\MsiExecHelper.exe /x", false)]
    [InlineData("MsiExec2 /x", false)]
    [InlineData(@"C:\Program Files\App\uninst.exe /x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsMsiExecCommand_requires_the_file_name_msiexec(string? command, bool expected) =>
        Assert.Equal(expected, UninstallEntryReader.IsMsiExecCommand(command));
}
