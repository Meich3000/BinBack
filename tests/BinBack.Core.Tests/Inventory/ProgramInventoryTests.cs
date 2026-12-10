using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using BinBack.Core.Inventory;
using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Platform;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Inventory;

public class ProgramInventoryTests
{
    private const string MachineUninstall = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Sid = "S-1-5-21-1000";
    private const string UserUninstall = @"HKU\S-1-5-21-1000\Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Profile = @"C:\Users\Session";
    private const string Dependencies = @"HKLM\SOFTWARE\Classes\Installer\Dependencies";
    private const string ProductA = "{11111111-2222-3333-4444-555555555555}";
    private const string ProductB = "{22222222-3333-4444-5555-666666666666}";
    private const string CachedMsi = @"C:\Windows\Installer\1a2b3c.msi";

    private static readonly SessionUser User = new(Sid, @"PC\Session", Profile, IsForeignAdmin: false);
    private static readonly SessionUser ForeignAdminUser = User with { IsForeignAdmin = true };

    private readonly FakeRegistryView _reg = new();
    private readonly FakeMsiApi _msi = new();
    private static readonly string WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string System32 = Path.Join(WindowsDir, "System32");
    private static readonly string SysWow64 = Path.Join(WindowsDir, "SysWOW64");

    private MockFileSystem _fs = new();
    private readonly FakeStoreAppSource _store = new();

    private IReadOnlyList<InstalledProgram> Load(SessionUser? user = null) =>
        new ProgramInventory(_reg, _msi, _fs, _store, new BundleResolver(_reg)).Load(user ?? User);

    private InstalledProgram Single(string keyName, SessionUser? user = null) =>
        Assert.Single(Load(user), p => p.Id.EndsWith("|" + keyName, StringComparison.Ordinal));

    private void AddExe(string keyName, string? uninstallString, string root = MachineUninstall, RegArch arch = RegArch.X64)
    {
        _reg.SetValue($@"{root}\{keyName}", "DisplayName", keyName, arch);
        if (uninstallString is not null)
            _reg.SetValue($@"{root}\{keyName}", "UninstallString", uninstallString, arch);
    }

    private void AddMsi(string productCode, string root = MachineUninstall)
    {
        _reg.SetValue($@"{root}\{productCode}", "DisplayName", "Msi " + productCode)
            .SetValue($@"{root}\{productCode}", "WindowsInstaller", 1)
            .SetValue($@"{root}\{productCode}", "UninstallString", $"MsiExec.exe /X{productCode}");
    }

    private void AddFile(string path) => _fs.AddFile(path, new MockFileData("x"));

    // ---- EXE entries (R13) ----

    [Fact]
    public void Exe_entry_with_missing_uninstaller_is_broken()
    {
        AddExe("App", @"""C:\Program Files\App\uninst.exe"" /S");

        Assert.True(Single("App").IsBroken);
    }

    [Theory]
    [InlineData(@"""C:\Program Files\App\uninst.exe"" /S")]
    [InlineData(@"C:\Program Files\App\uninst.exe /S")]
    [InlineData(@"C:\Program Files\App\uninst.exe")]
    public void Exe_entry_with_existing_uninstaller_is_not_broken(string uninstallString)
    {
        AddFile(@"C:\Program Files\App\uninst.exe");
        AddExe("App", uninstallString);

        Assert.False(Single("App").IsBroken);
    }

    [Fact]
    public void Exe_entry_is_not_broken_if_a_shorter_exe_prefix_exists()
    {
        // The longest .exe prefix ends at the argument path; the real uninstaller is the shorter prefix (R13).
        AddFile(@"C:\Program Files\App\uninst.exe");
        AddExe("App", @"C:\Program Files\App\uninst.exe /log C:\Logs\other.exe");

        Assert.False(Single("App").IsBroken);
    }

    [Fact]
    public void Exe_entry_is_broken_if_no_exe_prefix_exists()
    {
        AddExe("App", @"C:\Program Files\App\uninst.exe /log C:\Logs\other.exe");

        Assert.True(Single("App").IsBroken);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Exe_entry_without_uninstall_string_is_broken(string? uninstallString)
    {
        AddExe("App", uninstallString);

        Assert.True(Single("App").IsBroken);
    }

    [Theory]
    [InlineData(@"C:\Program Files\App\uninst.bat /q")] // no executable parseable → unknown
    [InlineData(@"rundll32.exe C:\Program Files\App\x.dll,Uninstall")] // relative → resolved via search path, unknown
    [InlineData(@"""uninst.exe"" /S")]
    public void Exe_entry_with_uncheckable_uninstaller_is_not_broken(string uninstallString)
    {
        AddExe("App", uninstallString);

        Assert.False(Single("App").IsBroken);
    }

    [Fact]
    public void Machine_entry_expands_machine_variables()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        AddFile(Path.Join(programFiles, "App", "uninst.exe"));
        AddExe("Present", @"""%ProgramFiles%\App\uninst.exe"" /S");
        AddExe("Missing", @"""%ProgramFiles%\App\gone.exe"" /S");

        Assert.False(Single("Present").IsBroken);
        Assert.True(Single("Missing").IsBroken);
    }

    [Theory]
    [InlineData(@"%USERPROFILE%\App\uninst.exe", @"C:\Users\Session\App\uninst.exe")]
    [InlineData(@"%APPDATA%\App\uninst.exe", @"C:\Users\Session\AppData\Roaming\App\uninst.exe")]
    [InlineData(@"%LOCALAPPDATA%\App\uninst.exe", @"C:\Users\Session\AppData\Local\App\uninst.exe")]
    public void User_entry_expands_profile_variables_against_session_profile(string uninstaller, string expected)
    {
        AddExe("App", $@"""{uninstaller}"" /S", UserUninstall);

        Assert.True(Single("App").IsBroken);

        AddFile(expected);

        Assert.False(Single("App").IsBroken);
    }

    [Fact]
    public void User_entry_with_profile_variable_and_unknown_profile_is_not_broken()
    {
        // R28: ProfilePath "" = unknown.
        AddExe("App", @"""%LOCALAPPDATA%\App\uninst.exe"" /S", UserUninstall);

        Assert.False(Single("App", ForeignAdminUser with { ProfilePath = "" }).IsBroken);
    }

    [Theory]
    [InlineData(MachineUninstall)]
    [InlineData(UserUninstall)]
    public void Entry_with_unresolvable_user_variable_is_not_broken(string root)
    {
        AddExe("App", @"""%TEMP%\App\uninst.exe"" /S", root);

        Assert.False(Single("App").IsBroken);
    }

    [Fact]
    public void Machine_entry_with_profile_variable_is_not_expanded_for_this_process()
    {
        // %APPDATA% in a machine entry would resolve to the (possibly foreign) admin's profile → unknown, not broken.
        AddExe("App", @"""%APPDATA%\App\uninst.exe"" /S");

        Assert.False(Single("App").IsBroken);
    }

    // ---- 32-bit view of WOW6432Node entries ----

    [Fact]
    public void X86_entry_with_System32_path_is_checked_in_SysWOW64()
    {
        AddFile(Path.Join(SysWow64, "uninst32.exe"));
        AddExe("App32", $@"""{System32}\uninst32.exe"" /S", arch: RegArch.X86);
        AddExe("App64", $@"""{System32}\uninst32.exe"" /S");

        Assert.False(Single("App32").IsBroken);
        Assert.True(Single("App64").IsBroken); // 64-bit entries are not remapped
    }

    [Fact]
    public void X86_entry_with_Sysnative_path_is_checked_in_System32()
    {
        AddFile(Path.Join(System32, "native.exe"));
        AddExe("App32", $@"{WindowsDir}\Sysnative\native.exe /S", arch: RegArch.X86);

        Assert.False(Single("App32").IsBroken);
    }

    [Theory]
    [InlineData("%ProgramFiles%", Environment.SpecialFolder.ProgramFilesX86)]
    [InlineData("%CommonProgramFiles%", Environment.SpecialFolder.CommonProgramFilesX86)]
    public void X86_entry_program_files_variables_are_checked_in_32_bit_folders(
        string variable, Environment.SpecialFolder folder32)
    {
        AddExe("App32", $@"""{variable}\App\uninst.exe""", arch: RegArch.X86);

        Assert.True(Single("App32").IsBroken);

        AddFile(Path.Join(Environment.GetFolderPath(folder32), "App", "uninst.exe"));

        Assert.False(Single("App32").IsBroken);
    }

    // ---- Unreachable files ----

    [Fact]
    public void Uninstaller_on_unreachable_drive_is_not_broken()
    {
        // Mapped network drive invisible to the elevated token, unplugged USB drive, offline share.
        AddExe("Mapped", @"""Q:\Apps\App\uninst.exe""");
        AddExe("Share", @"""\\offline-server\share\App\uninst.exe""");

        Assert.False(Single("Mapped").IsBroken);
        Assert.False(Single("Share").IsBroken);
    }

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(IOException))]
    public void Uninstaller_that_cannot_be_inspected_is_not_broken(Type exceptionType)
    {
        const string uninstaller = @"C:\Program Files\App\uninst.exe";
        _fs = new ThrowingFileSystem(uninstaller, (Exception)Activator.CreateInstance(exceptionType)!);
        AddFile(@"C:\Program Files\App\other.txt");
        AddExe("App", $@"""{uninstaller}""");

        Assert.False(Single("App").IsBroken);
    }

    [Fact]
    public void Directory_at_uninstaller_path_counts_as_missing()
    {
        _fs.AddDirectory(@"C:\Program Files\App\uninst.exe");
        AddExe("App", @"""C:\Program Files\App\uninst.exe""");

        Assert.True(Single("App").IsBroken);
    }

    // ---- MSI entries ----

    [Theory]
    [InlineData(MsiProductState.Absent, CachedMsi)]
    [InlineData(MsiProductState.Unknown, CachedMsi)]
    [InlineData(MsiProductState.Installed, null)]
    [InlineData(MsiProductState.Installed, "")]
    [InlineData(MsiProductState.Installed, @"C:\Windows\Installer\missing.msi")]
    public void Msi_entry_broken_when_state_not_installed_or_localpackage_missing(
        MsiProductState state, string? localPackage)
    {
        AddFile(CachedMsi);
        _msi.Set(ProductA, state, localPackage);
        AddMsi(ProductA);

        Assert.True(Single(ProductA).IsBroken);
    }

    [Theory]
    [InlineData(MsiProductState.Installed)]
    [InlineData(MsiProductState.Advertised)]
    public void Msi_entry_with_existing_msiexec_but_installed_state_is_not_broken(MsiProductState state)
    {
        // msiexec.exe is not part of the mock file system: the UninstallString must not be used for MSI entries.
        AddFile(CachedMsi);
        _msi.Set(ProductA, state, CachedMsi);
        AddMsi(ProductA);

        var program = Single(ProductA);

        Assert.Equal(ProgramKind.Msi, program.Kind);
        Assert.False(program.IsBroken);
    }

    [Fact]
    public void Msi_entry_without_product_code_uses_exe_rule()
    {
        _reg.SetValue($@"{MachineUninstall}\NoGuid", "DisplayName", "NoGuid")
            .SetValue($@"{MachineUninstall}\NoGuid", "WindowsInstaller", 1)
            .SetValue($@"{MachineUninstall}\NoGuid", "UninstallString", @"""C:\Tools\setup.exe"" /x");

        Assert.True(Single("NoGuid").IsBroken);

        AddFile(@"C:\Tools\setup.exe");

        var program = Single("NoGuid");
        Assert.Equal(ProgramKind.Msi, program.Kind);
        Assert.Null(program.ProductCode);
        Assert.False(program.IsBroken);
        Assert.Empty(_msi.Queried);
    }

    [Fact]
    public void Per_user_msi_of_session_user_is_checked_normally()
    {
        _msi.Set(ProductA, MsiProductState.Unknown, null);
        AddMsi(ProductA, UserUninstall);

        Assert.True(Single(ProductA).IsBroken);
    }

    [Fact]
    public void Per_user_entry_with_a_machine_msi_code_is_judged_by_the_exe_rule_C1()
    {
        // HKCU\…\Uninstall\{GUID of an HKLM MSI}: the machine product (Installed, cached package missing) says nothing
        // about this per-user entry — no "broken" (which would offer forced removal of the machine product).
        _msi.Set(ProductA, MsiProductState.Installed, @"C:\Windows\Installer\missing.msi");
        AddMsi(ProductA, UserUninstall);

        Assert.False(Single(ProductA).IsBroken);
    }

    [Fact]
    public void Per_user_msi_registered_for_the_user_is_checked_in_the_user_context_C1()
    {
        AddFile(CachedMsi);
        _msi.Set(ProductA, MsiProductState.Unknown, null); // machine context: unknown
        _msi.SetUser(Sid, ProductA, MsiProductState.Installed, CachedMsi);
        AddMsi(ProductA, UserUninstall);

        Assert.False(Single(ProductA).IsBroken);

        _msi.SetUser(Sid, ProductA, MsiProductState.Installed, @"C:\Windows\Installer\missing.msi");

        Assert.True(Single(ProductA).IsBroken);
    }

    [Fact]
    public void Per_user_bundle_gets_no_machine_chained_codes_C1()
    {
        const string bundleId = "{0B8C2A6E-1F7D-4C3A-9E21-5D6F7A8B9C0D}";
        _reg.SetValue($@"{UserUninstall}\{bundleId}", "DisplayName", "Bundle")
            .SetValue($@"{UserUninstall}\{bundleId}", "BundleProviderKey", bundleId)
            .SetValue($@"{Dependencies}\ProvA", "", ProductA)
            .AddKey($@"{Dependencies}\ProvA\Dependents\{bundleId}");

        Assert.Empty(Single(bundleId).ChainedProductCodes);
    }

    [Fact]
    public void Per_user_msi_is_not_broken_when_tool_runs_as_foreign_admin()
    {
        // MsiQueryProductState sees only this process's user context; another user's per-user product is
        // always Unknown there, which says nothing about the product.
        _msi.Set(ProductA, MsiProductState.Unknown, null);
        AddMsi(ProductA, UserUninstall);

        Assert.False(Single(ProductA, ForeignAdminUser).IsBroken);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"C:\Windows\Installer\missing.msi")]
    public void Advertised_msi_is_never_broken(string? localPackage)
    {
        // R30: advertised products may have no cached package.
        _msi.Set(ProductA, MsiProductState.Advertised, localPackage);
        AddMsi(ProductA);

        Assert.False(Single(ProductA).IsBroken);
    }

    [Theory]
    [InlineData("MsiExec.exe /X" + ProductB, null)]
    [InlineData(@"C:\Windows\System32\MsiExec.exe /qb /x " + ProductB, null)]
    [InlineData(null, "MsiExec.exe /I" + ProductB)] // ModifyPath used: no UninstallString
    [InlineData("MsiExec.exe /qb", "MsiExec.exe /I" + ProductB)] // ModifyPath used: UninstallString is msiexec without GUID
    public void Msi_entry_without_WindowsInstaller_checks_the_msiexec_argument_product(
        string? uninstallString, string? modifyPath)
    {
        // Separate ARP entry (real product hidden via ARPSYSTEMCOMPONENT) under another GUID, e.g. the UpgradeCode.
        _reg.SetValue($@"{MachineUninstall}\{ProductA}", "DisplayName", "Visible");
        if (uninstallString is not null)
            _reg.SetValue($@"{MachineUninstall}\{ProductA}", "UninstallString", uninstallString);
        if (modifyPath is not null)
            _reg.SetValue($@"{MachineUninstall}\{ProductA}", "ModifyPath", modifyPath);
        AddFile(CachedMsi);
        _msi.Set(ProductB, MsiProductState.Installed, CachedMsi); // ProductA itself is Unknown to Windows Installer

        var program = Single(ProductA);
        Assert.Equal(ProgramKind.Msi, program.Kind);
        Assert.False(program.IsBroken);

        _msi.Set(ProductB, MsiProductState.Absent, null);

        Assert.True(Single(ProductA).IsBroken);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Msi_via_ModifyPath_with_exe_UninstallString_uses_exe_rule(bool uninstallerExists, bool expectedBroken)
    {
        // R32: wrapper setup.exe uninstalls; ModifyPath still names the product code from before a major upgrade.
        const string setup = @"C:\Program Files\Vendor\setup.exe";
        _reg.SetValue($@"{MachineUninstall}\App", "DisplayName", "App")
            .SetValue($@"{MachineUninstall}\App", "UninstallString", $@"""{setup}"" /uninstall")
            .SetValue($@"{MachineUninstall}\App", "ModifyPath", "MsiExec.exe /I" + ProductB);
        _msi.Set(ProductB, MsiProductState.Unknown, null);
        if (uninstallerExists)
            AddFile(setup);
        else
            _fs.AddDirectory(@"C:\Program Files\Vendor");

        var program = Single("App");

        Assert.Equal(ProgramKind.Msi, program.Kind);
        Assert.Equal(expectedBroken, program.IsBroken);
        Assert.Empty(_msi.Queried);
    }

    [Fact]
    public void Msi_entry_without_WindowsInstaller_and_without_guid_argument_is_not_broken()
    {
        _reg.SetValue($@"{MachineUninstall}\{ProductA}", "DisplayName", "Visible")
            .SetValue($@"{MachineUninstall}\{ProductA}", "UninstallString", "MsiExec.exe /qb");

        Assert.False(Single(ProductA).IsBroken);
        Assert.Empty(_msi.Queried);
    }

    // ---- Bundles ----

    [Fact]
    public void Bundle_gets_ChainedProductCodes()
    {
        const string bundleId = "{0B8C2A6E-1F7D-4C3A-9E21-5D6F7A8B9C0D}";
        AddFile(@"C:\ProgramData\Package Cache\bundle\setup.exe");
        _reg.SetValue($@"{MachineUninstall}\{bundleId}", "DisplayName", "Bundle")
            .SetValue($@"{MachineUninstall}\{bundleId}", "BundleProviderKey", bundleId)
            .SetValue($@"{MachineUninstall}\{bundleId}", "UninstallString",
                @"""C:\ProgramData\Package Cache\bundle\setup.exe"" /uninstall")
            .SetValue($@"{Dependencies}\ProvA", "", ProductA)
            .AddKey($@"{Dependencies}\ProvA\Dependents\{bundleId}")
            .SetValue($@"{Dependencies}\ProvB", "", ProductB)
            .AddKey($@"{Dependencies}\ProvB\Dependents\{bundleId}");
        AddFile(CachedMsi);
        _msi.Set(ProductA, MsiProductState.Installed, CachedMsi);
        _reg.SetValue($@"{MachineUninstall}\{ProductA}", "DisplayName", "Chained A")
            .SetValue($@"{MachineUninstall}\{ProductA}", "WindowsInstaller", 1)
            .SetValue($@"{MachineUninstall}\{ProductA}", "SystemComponent", 1);

        var programs = Load();

        var bundle = Assert.Single(programs, p => p.ProductCode == bundleId);
        Assert.Equal(2, bundle.ChainedProductCodes.Count);
        Assert.Contains(ProductA, bundle.ChainedProductCodes);
        Assert.Contains(ProductB, bundle.ChainedProductCodes);
        Assert.False(bundle.IsBroken);

        // The chained MSI stays in the list (hidden only via IsSystemComponent).
        var chained = Assert.Single(programs, p => p.ProductCode == ProductA);
        Assert.True(chained.IsSystemComponent);
        Assert.Empty(chained.ChainedProductCodes);
    }

    // ---- Population ----

    [Fact]
    public void Load_returns_full_population_with_store_apps()
    {
        AddExe("Visible", @"""C:\A\u.exe""");
        _reg.SetValue($@"{MachineUninstall}\SysComp", "DisplayName", "SysComp")
            .SetValue($@"{MachineUninstall}\SysComp", "SystemComponent", 1)
            .SetValue($@"{MachineUninstall}\Patch", "DisplayName", "Patch")
            .SetValue($@"{MachineUninstall}\Patch", "ParentKeyName", "Visible")
            .SetValue($@"{MachineUninstall}\X86App", "DisplayName", "X86App", RegArch.X86);
        AddExe("UserApp", @"""C:\B\u.exe""", UserUninstall);
        _store.Programs.Add(StoreProgram("Contoso.App_1.0.0.0_x64__abc", isSystem: false));
        _store.Programs.Add(StoreProgram("Microsoft.VCLibs_14.0.0.0_x64__8wekyb3d8bbwe", isSystem: true));

        var programs = Load();

        Assert.Equal(7, programs.Count);
        Assert.Contains(programs, p => p.DisplayName == "SysComp" && p.IsSystemComponent);
        Assert.Contains(programs, p => p.DisplayName == "Patch" && p.HasParent);
        Assert.Contains(programs, p => p.DisplayName == "X86App" && p.Arch == RegArch.X86);
        Assert.Contains(programs, p => p.DisplayName == "UserApp" && p.Scope == ProgramScope.User);
        Assert.Contains(programs, p => p.Id == "Store|Microsoft.VCLibs_14.0.0.0_x64__8wekyb3d8bbwe" && p.IsSystemComponent);
        Assert.Contains(programs, p => p.Id == "Store|Contoso.App_1.0.0.0_x64__abc" && !p.IsBroken);
        Assert.Equal([Sid], _store.RequestedSids);
    }

    private static InstalledProgram StoreProgram(string fullName, bool isSystem) => new(
        Id: $"Store|{fullName}", DisplayName: fullName, Publisher: null, Version: null, Kind: ProgramKind.Store,
        Scope: ProgramScope.User, Arch: RegArch.X64, InstallLocation: null, UninstallString: null,
        QuietUninstallString: null, DisplayIcon: null, EstimatedSizeKb: null, InstallDate: null, ProductCode: null,
        RegistryKeyPath: "", IsSystemComponent: isSystem, HasParent: false, BundleProviderKey: null,
        PackageFullName: fullName, PackageFamilyName: null);

    private sealed class FakeMsiApi : IMsiApi
    {
        private readonly Dictionary<string, (MsiProductState State, string? LocalPackage)> _products =
            new(StringComparer.OrdinalIgnoreCase);

        public List<string> Queried { get; } = [];

        public void Set(string productCode, MsiProductState state, string? localPackage) =>
            _products[productCode] = (state, localPackage);

        public MsiProductState QueryProductState(string productCode)
        {
            Queried.Add(productCode);
            return _products.TryGetValue(productCode, out var p) ? p.State : MsiProductState.Unknown;
        }

        public string? GetLocalPackage(string productCode)
        {
            Queried.Add(productCode);
            return _products.TryGetValue(productCode, out var p) ? p.LocalPackage : null;
        }

        public int ConfigureProductAbsent(string productCode) =>
            throw new InvalidOperationException("Inventory must never remove products.");

        private readonly Dictionary<string, (MsiProductState State, string? LocalPackage)> _userProducts =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Registers the product in a per-user context of <paramref name="sid"/> (C1).</summary>
        public void SetUser(string sid, string productCode, MsiProductState state, string? localPackage) =>
            _userProducts[$"{sid} {productCode}"] = (state, localPackage);

        public MsiProductState QueryUserProductState(string productCode, string userSid) =>
            _userProducts.TryGetValue($"{userSid} {productCode}", out var p) ? p.State : MsiProductState.Unknown;

        public string? GetUserLocalPackage(string productCode, string userSid) =>
            _userProducts.TryGetValue($"{userSid} {productCode}", out var p) ? p.LocalPackage : null;
    }

    /// <summary>Mock file system whose <c>File.GetAttributes</c> throws for one path (access denied, I/O error).</summary>
    private sealed class ThrowingFileSystem : MockFileSystem
    {
        private readonly ThrowingFile _file;

        public ThrowingFileSystem(string path, Exception exception) => _file = new ThrowingFile(this, path, exception);

        public override IFile File => _file ?? base.File;

        private sealed class ThrowingFile(IMockFileDataAccessor fs, string path, Exception exception) : MockFile(fs)
        {
            public override FileAttributes GetAttributes(string p) =>
                string.Equals(p, path, StringComparison.OrdinalIgnoreCase) ? throw exception : base.GetAttributes(p);

            // Like the real File.Exists, which swallows access-denied/I/O errors and reports false.
            public override bool Exists(string? p) =>
                !string.Equals(p, path, StringComparison.OrdinalIgnoreCase) && base.Exists(p);
        }
    }

    private sealed class FakeStoreAppSource : IStoreAppSource
    {
        public List<InstalledProgram> Programs { get; } = [];

        public List<string> RequestedSids { get; } = [];

        public IReadOnlyList<InstalledProgram> List(string userSid)
        {
            RequestedSids.Add(userSid);
            return Programs;
        }

        public Task<bool> RemoveAsync(string packageFullName) =>
            throw new InvalidOperationException("Inventory must never remove packages.");
    }
}
