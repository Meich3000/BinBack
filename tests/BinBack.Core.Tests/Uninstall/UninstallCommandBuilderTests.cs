using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Uninstall;

namespace BinBack.Core.Tests.Uninstall;

public class UninstallCommandBuilderTests
{
    private const string Guid = "{11111111-2222-3333-4444-555555555555}";
    private const string Msiexec = @"C:\Windows\System32\msiexec.exe";
    private const string Log = @"C:\ProgramData\BinBack\Logs\msi-20261210-120000-App.log";

    /// <summary>
    /// This process's environment as an elevated process sees it under UAC: the user's HKCU\Environment overrides
    /// machine variables (R49). Every test runs with these hostile values; they must never be used for machine variables.
    /// </summary>
    private static readonly Dictionary<string, string> ProcessVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SystemRoot"] = @"C:\Users\u\evil",
        ["windir"] = @"C:\Users\u\evil",
        ["ProgramFiles"] = @"C:\Users\u\evil\pf",
        ["LOCALAPPDATA"] = @"C:\Users\u\AppData\Local",
    };

    private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase);

    private ProcessCommand Build(InstalledProgram p, bool silent, bool expandUser = false) =>
        UninstallCommandBuilder.Build(p, new UninstallOptions(silent), Log, expandUser, _files.Contains,
            new Fakes.FakeMachineEnvironment(), name => ProcessVariables.GetValueOrDefault(name));

    [Fact]
    public void Hostile_process_variables_never_replace_machine_values_R49()
    {
        foreach (var file in new[] { @"C:\Program Files\App\u.exe", @"C:\Users\u\evil\pf\App\u.exe",
                     @"C:\Users\u\evil\System32\msiexec.exe", @"C:\Users\u\evil\System32\rundll32.exe",
                     @"C:\Windows\System32\rundll32.exe" })
            _files.Add(file);
        var msi = Program(ProgramKind.Msi, uninstall: null, productCode: Guid);
        var machineExe = Program(ProgramKind.Exe, uninstall: @"%ProgramFiles%\App\u.exe /S");
        var userExe = machineExe with { Scope = ProgramScope.User }; // same user: user variables allowed, machine ones not
        var bare = Program(ProgramKind.Exe, uninstall: "rundll32.exe x.dll,Y");

        Assert.Equal(Msiexec, Build(msi, silent: false).FileName);
        Assert.Equal(@"C:\Program Files\App\u.exe", Build(machineExe, silent: false).FileName);
        Assert.Equal(@"C:\Program Files\App\u.exe", Build(userExe, silent: false, expandUser: true).FileName);
        Assert.Equal(@"C:\Windows\System32\rundll32.exe", Build(bare, silent: false).FileName);
    }

    [Fact]
    public void Builder_msi_uses_productcode()
    {
        var p = Program(ProgramKind.Msi, uninstall: "MsiExec.exe /I" + Guid, productCode: Guid.ToLowerInvariant());

        var visible = Build(p, silent: false);
        var silent = Build(p, silent: true);

        Assert.Equal(Msiexec, visible.FileName);
        Assert.Equal($"/x {Guid}", visible.Arguments);
        Assert.Equal(Msiexec, silent.FileName);
        Assert.Equal($"/x {Guid} /qn /norestart /l*v \"{Log}\"", silent.Arguments);
    }

    [Fact]
    public void Msi_ignores_QuietUninstallString_and_uses_productcode()
    {
        _files.Add(@"C:\App\u.exe");
        var p = Program(ProgramKind.Msi, uninstall: null, quiet: @"C:\App\u.exe /S", productCode: Guid);

        Assert.Equal($"/x {Guid} /qn /norestart /l*v \"{Log}\"", Build(p, silent: true).Arguments);
    }

    [Fact]
    public void Msi_without_valid_productcode_runs_the_UninstallString_R14()
    {
        _files.Add(@"C:\Windows\System32\MsiExec.exe");
        var p = Program(ProgramKind.Msi, uninstall: "MsiExec.exe /X" + Guid, productCode: null);
        var invalid = p with { ProductCode = "not-a-guid" };

        var cmd = Build(p, silent: false);
        Assert.Equal(@"C:\Windows\System32\MsiExec.exe", cmd.FileName);
        Assert.Equal("/X" + Guid, cmd.Arguments);
        Assert.Equal(cmd, Build(invalid, silent: false));
    }

    [Fact]
    public void Builder_exe_prefers_QuietUninstallString_when_silent()
    {
        _files.Add(@"C:\Program Files\App\unins000.exe");
        var p = Program(ProgramKind.Exe,
            uninstall: "\"C:\\Program Files\\App\\unins000.exe\"",
            quiet: "\"C:\\Program Files\\App\\unins000.exe\" /VERYSILENT /SUPPRESSMSGBOXES");

        var silent = Build(p, silent: true);
        var visible = Build(p, silent: false);

        Assert.Equal(@"C:\Program Files\App\unins000.exe", silent.FileName);
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES", silent.Arguments);
        Assert.Null(silent.Note);
        Assert.Equal("", visible.Arguments);
    }

    [Fact]
    public void Exe_silent_without_QuietUninstallString_runs_visible_and_says_so()
    {
        _files.Add(@"C:\App\uninst.exe");
        var p = Program(ProgramKind.Exe, uninstall: @"C:\App\uninst.exe /x");

        var cmd = Build(p, silent: true);

        Assert.Equal(@"C:\App\uninst.exe", cmd.FileName);
        Assert.Equal("/x", cmd.Arguments);
        Assert.Equal(UninstallCommandBuilder.NoQuietCommandNote, cmd.Note);
    }

    [Fact]
    public void Quoted_command_splits_at_the_closing_quote()
    {
        _files.Add(@"C:\My Apps\un install.exe");
        var p = Program(ProgramKind.Exe, uninstall: "  \"C:\\My Apps\\un install.exe\"   /S _?=C:\\My Apps  ");

        var cmd = Build(p, silent: false);

        Assert.Equal(@"C:\My Apps\un install.exe", cmd.FileName);
        Assert.Equal(@"/S _?=C:\My Apps", cmd.Arguments);
    }

    [Fact]
    public void Unquoted_command_uses_the_shortest_existing_exe_prefix()
    {
        _files.Add(@"C:\Program Files\App\u.exe");
        _files.Add(@"C:\Program Files\App\u.exe /log C:\L\x.exe"); // can never be a real file, proves the order
        var p = Program(ProgramKind.Exe, uninstall: @"C:\Program Files\App\u.exe /log C:\L\x.exe /S");

        var cmd = Build(p, silent: false);

        Assert.Equal(@"C:\Program Files\App\u.exe", cmd.FileName);
        Assert.Equal(@"/log C:\L\x.exe /S", cmd.Arguments);
    }

    [Fact]
    public void Unquoted_command_skips_prefixes_that_do_not_exist()
    {
        _files.Add(@"C:\Tools\a.exe b\real.exe");
        var p = Program(ProgramKind.Exe, uninstall: @"C:\Tools\a.exe b\real.exe /S");

        var cmd = Build(p, silent: false);

        Assert.Equal(@"C:\Tools\a.exe b\real.exe", cmd.FileName);
        Assert.Equal("/S", cmd.Arguments);
    }

    [Fact]
    public void Machine_variables_are_expanded()
    {
        _files.Add(@"C:\Program Files\App\u.exe");
        var p = Program(ProgramKind.Exe, uninstall: "\"%ProgramFiles%\\App\\u.exe\" /S");

        Assert.Equal(@"C:\Program Files\App\u.exe", Build(p, silent: false).FileName);
    }

    [Fact]
    public void User_variables_are_expanded_only_for_user_programs_of_the_same_user()
    {
        _files.Add(@"C:\Users\u\AppData\Local\App\u.exe");
        var machine = Program(ProgramKind.Exe, uninstall: @"%LOCALAPPDATA%\App\u.exe /S");
        var user = machine with { Scope = ProgramScope.User };

        Assert.Throws<UninstallCommandException>(() => Build(machine, silent: false, expandUser: true));
        Assert.Throws<UninstallCommandException>(() => Build(user, silent: false, expandUser: false));
        Assert.Equal(@"C:\Users\u\AppData\Local\App\u.exe", Build(user, silent: false, expandUser: true).FileName);
    }

    [Fact]
    public void Bare_system_tool_names_resolve_to_System32_only_if_present()
    {
        _files.Add(@"C:\Windows\System32\rundll32.exe");
        var p = Program(ProgramKind.Exe, uninstall: @"rundll32.exe C:\App\x.dll,Uninstall");
        var missing = Program(ProgramKind.Exe, uninstall: @"evil.exe /S");

        var cmd = Build(p, silent: false);

        Assert.Equal(@"C:\Windows\System32\rundll32.exe", cmd.FileName);
        Assert.Equal(@"C:\App\x.dll,Uninstall", cmd.Arguments);
        Assert.Throws<UninstallCommandException>(() => Build(missing, silent: false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData(@"App\u.exe /S")] // relative
    [InlineData(@"C:\App\gone.exe /S")] // missing
    [InlineData(@"C:\App\uninstall.cmd")] // no .exe
    [InlineData("\"C:\\App\\gone.exe\" /S")]
    [InlineData("\"C:\\App\\uninstall.cmd\" /S")] // R50: exists, but would run through cmd.exe
    [InlineData("\"C:\\App\\uninstall.bat\"")]
    [InlineData("uninstall.cmd /S")]
    public void Unresolvable_commands_throw(string? uninstall)
    {
        _files.Add(@"App\u.exe");
        _files.Add(@"C:\App\uninstall.cmd");
        _files.Add(@"C:\App\uninstall.bat");
        _files.Add(@"C:\Windows\System32\uninstall.cmd");
        var p = Program(ProgramKind.Exe, uninstall: uninstall);

        var ex = Assert.Throws<UninstallCommandException>(() => Build(p, silent: false));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
    }

    internal static InstalledProgram Program(
        ProgramKind kind, string? uninstall, string? quiet = null, string? productCode = null,
        ProgramScope scope = ProgramScope.Machine, string keyPath = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\App") =>
        new(Id: "App", DisplayName: "App", Publisher: null, Version: null, Kind: kind, Scope: scope, Arch: RegArch.X64,
            InstallLocation: null, UninstallString: uninstall, QuietUninstallString: quiet, DisplayIcon: null,
            EstimatedSizeKb: null, InstallDate: null, ProductCode: productCode, RegistryKeyPath: keyPath,
            IsSystemComponent: false, HasParent: false, BundleProviderKey: null, PackageFullName: null,
            PackageFamilyName: null);
}
