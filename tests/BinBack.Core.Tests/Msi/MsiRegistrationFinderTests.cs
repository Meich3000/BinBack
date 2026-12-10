using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Msi;

public class MsiRegistrationFinderTests
{
    private const string ProductCode = "{91E79414-DB41-4030-9A13-E133EE30F1D5}";
    private const string P = "41497E1914BD0304A9311E33EE031F5D";
    private const string Q = "0D10A5AC0E362EF499742407939AEDFB";
    private const string Sid = "S-1-5-21-1000-2000-3000-1001";

    private const string ClassesInstaller = @"HKLM\SOFTWARE\Classes\Installer";
    private const string InstallerRoot = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer";
    private const string MachineUserData = $@"{InstallerRoot}\UserData\S-1-5-18";

    private readonly FakeRegistryView _reg = new();

    private IReadOnlyList<Leftover> Find(string? userSid = null) =>
        new MsiRegistrationFinder(_reg).Find(ProductCode, userSid);

    private static Leftover Key(string path, string reason) =>
        new(LeftoverKind.MsiRegistration, path, null, Confidence.Safe, reason);

    [Fact]
    public void Finds_machine_registration()
    {
        _reg.AddKey($@"{ClassesInstaller}\Products\{P}")
            .AddKey($@"{ClassesInstaller}\Features\{P}")
            .AddKey($@"{MachineUserData}\Products\{P}\InstallProperties")
            .AddKey($@"{ClassesInstaller}\Products\{Q}");

        var found = Find();

        Assert.Equal(3, found.Count);
        Assert.All(found, l => Assert.Equal(LeftoverKind.MsiRegistration, l.Kind));
        Assert.All(found, l => Assert.Equal(Confidence.Safe, l.Confidence));
        Assert.Contains(Key($@"{ClassesInstaller}\Products\{P}", MsiReasonKeys.Product), found);
        Assert.Contains(Key($@"{ClassesInstaller}\Features\{P}", MsiReasonKeys.Features), found);
        Assert.Contains(Key($@"{MachineUserData}\Products\{P}", MsiReasonKeys.UserData), found);
    }

    [Fact]
    public void Finds_user_and_managed_registration()
    {
        _reg.AddKey($@"HKU\{Sid}\Software\Microsoft\Installer\Products\{P}")
            .AddKey($@"HKU\{Sid}\Software\Microsoft\Installer\Features\{P}")
            .AddKey($@"{InstallerRoot}\UserData\{Sid}\Products\{P}\InstallProperties")
            .AddKey($@"{InstallerRoot}\Managed\{Sid}\Installer\Products\{P}")
            .AddKey($@"{InstallerRoot}\Managed\{Sid}\Installer\Features\{P}");

        var found = Find(Sid);

        Assert.Equal(5, found.Count);
        Assert.Contains(Key($@"HKU\{Sid}\Software\Microsoft\Installer\Products\{P}", MsiReasonKeys.Product), found);
        Assert.Contains(Key($@"HKU\{Sid}\Software\Microsoft\Installer\Features\{P}", MsiReasonKeys.Features), found);
        Assert.Contains(Key($@"{InstallerRoot}\UserData\{Sid}\Products\{P}", MsiReasonKeys.UserData), found);
        Assert.Contains(Key($@"{InstallerRoot}\Managed\{Sid}\Installer\Products\{P}", MsiReasonKeys.Managed), found);
        Assert.Contains(Key($@"{InstallerRoot}\Managed\{Sid}\Installer\Features\{P}", MsiReasonKeys.Managed), found);
    }

    [Fact]
    public void User_scope_never_reports_machine_locations_C1()
    {
        _reg.AddKey($@"{ClassesInstaller}\Products\{P}")
            .AddKey($@"{ClassesInstaller}\Features\{P}")
            .AddKey($@"{MachineUserData}\Products\{P}\InstallProperties")
            .SetValue($@"{ClassesInstaller}\UpgradeCodes\AAAAAAAABBBBCCCCDDDDEEEEEEEEEEEE", P, "")
            .SetValue($@"{MachineUserData}\Components\C1", P, @"C:\x.dll")
            .SetValue($@"{ClassesInstaller}\Dependencies\Prov", "", ProductCode)
            .AddKey($@"HKU\{Sid}\Software\Microsoft\Installer\Products\{P}")
            .AddKey($@"{InstallerRoot}\UserData\{Sid}\Products\{P}\InstallProperties");

        var found = new MsiRegistrationFinder(_reg).Find(ProductCode, Sid, ProgramScope.User);

        Assert.Equal(2, found.Count);
        Assert.Contains(Key($@"HKU\{Sid}\Software\Microsoft\Installer\Products\{P}", MsiReasonKeys.Product), found);
        Assert.Contains(Key($@"{InstallerRoot}\UserData\{Sid}\Products\{P}", MsiReasonKeys.UserData), found);
        Assert.Empty(new MsiRegistrationFinder(_reg).Find(ProductCode, null, ProgramScope.User));
    }

    [Fact]
    public void Without_user_sid_per_user_and_managed_locations_are_skipped()
    {
        _reg.AddKey($@"HKU\{Sid}\Software\Microsoft\Installer\Products\{P}")
            .AddKey($@"{InstallerRoot}\UserData\{Sid}\Products\{P}")
            .AddKey($@"{InstallerRoot}\Managed\{Sid}\Installer\Products\{P}");

        Assert.Empty(Find());
    }

    [Fact]
    public void UpgradeCode_value_only()
    {
        var machineUpgrade = $@"{ClassesInstaller}\UpgradeCodes\AAAAAAAABBBBCCCCDDDDEEEEEEEEEEEE";
        var userUpgrade = $@"HKU\{Sid}\Software\Microsoft\Installer\UpgradeCodes\11111111222233334444555555555555";
        var managedUpgrade = $@"{InstallerRoot}\Managed\{Sid}\Installer\UpgradeCodes\99999999888877776666555555555555";
        _reg.SetValue(machineUpgrade, P, "").SetValue(machineUpgrade, Q, "")
            .SetValue(userUpgrade, P, "")
            .SetValue(managedUpgrade, P, "")
            .SetValue($@"{ClassesInstaller}\UpgradeCodes\FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF", Q, "");

        var found = Find(Sid);

        Assert.Equal(3, found.Count);
        Assert.Contains(new Leftover(LeftoverKind.RegistryValue, machineUpgrade, P, Confidence.Safe, MsiReasonKeys.UpgradeCode), found);
        Assert.Contains(new Leftover(LeftoverKind.RegistryValue, userUpgrade, P, Confidence.Safe, MsiReasonKeys.UpgradeCode), found);
        Assert.Contains(new Leftover(LeftoverKind.RegistryValue, managedUpgrade, P, Confidence.Safe, MsiReasonKeys.UpgradeCode), found);
    }

    [Fact]
    public void Component_key_deleted_only_if_sole_reference()
    {
        var shared = $@"{MachineUserData}\Components\00000000000000000000000000000001";
        var sole = $@"{MachineUserData}\Components\00000000000000000000000000000002";
        var foreign = $@"{MachineUserData}\Components\00000000000000000000000000000003";
        var userSole = $@"{InstallerRoot}\UserData\{Sid}\Components\00000000000000000000000000000004";
        _reg.SetValue(shared, P, @"C:\Program Files\App\shared.dll").SetValue(shared, Q, @"C:\Program Files\Other\shared.dll")
            .SetValue(sole, P, @"C:\Program Files\App\app.exe")
            .SetValue(foreign, Q, @"C:\Program Files\Other\other.exe")
            .SetValue(userSole, P, @"C:\Users\u\AppData\Local\App\app.exe");

        var found = Find(Sid);

        Assert.Equal(3, found.Count);
        Assert.Contains(new Leftover(LeftoverKind.RegistryValue, shared, P, Confidence.Safe, MsiReasonKeys.Component), found);
        Assert.Contains(new Leftover(LeftoverKind.RegistryKey, sole, null, Confidence.Safe, MsiReasonKeys.Component), found);
        Assert.Contains(new Leftover(LeftoverKind.RegistryKey, userSole, null, Confidence.Safe, MsiReasonKeys.Component), found);
    }

    [Fact]
    public void Component_with_permanent_marker_or_subkey_is_not_a_sole_reference()
    {
        var permanent = $@"{MachineUserData}\Components\00000000000000000000000000000001";
        var withSubKey = $@"{MachineUserData}\Components\00000000000000000000000000000002";
        _reg.SetValue(permanent, P, @"C:\Program Files\App\a.dll")
            .SetValue(permanent, "00000000000000000000000000000000", @"C:\Program Files\App\a.dll")
            .SetValue(withSubKey, P, @"C:\Program Files\App\b.dll")
            .AddKey($@"{withSubKey}\Unexpected");

        var found = Find();

        Assert.Equal(2, found.Count);
        Assert.All(found, l => Assert.Equal(LeftoverKind.RegistryValue, l.Kind));
        Assert.All(found, l => Assert.Equal(P, l.ValueName));
    }

    [Fact]
    public void Unreadable_keys_are_skipped()
    {
        _reg.AddUnreadableKey($@"{ClassesInstaller}\Products\{P}")
            .AddUnreadableKey($@"{MachineUserData}\Components\00000000000000000000000000000001")
            .SetValue($@"{MachineUserData}\Components\00000000000000000000000000000002", P, @"C:\x.dll")
            .AddUnreadableKey($@"{ClassesInstaller}\UpgradeCodes")
            .AddKey($@"{ClassesInstaller}\Features\{P}");

        var found = Find();

        Assert.Equal(2, found.Count);
        Assert.Contains(Key($@"{ClassesInstaller}\Features\{P}", MsiReasonKeys.Features), found);
        Assert.Contains(new Leftover(LeftoverKind.RegistryKey,
            $@"{MachineUserData}\Components\00000000000000000000000000000002", null, Confidence.Safe, MsiReasonKeys.Component), found);
    }

    [Fact]
    public void Unreadable_components_container_yields_no_component_findings()
    {
        _reg.AddUnreadableKey($@"{MachineUserData}\Components");

        Assert.Empty(Find());
    }

    [Fact]
    public void Finds_dependency_provider_key_of_the_product()
    {
        var byDefault = $@"{ClassesInstaller}\Dependencies\Vendor.App.Provider";
        var byName = $@"{ClassesInstaller}\Dependencies\{ProductCode.ToLowerInvariant()}";
        _reg.SetValue(byDefault, "", ProductCode.ToLowerInvariant())
            .AddKey(byName)
            .SetValue($@"{ClassesInstaller}\Dependencies\Other.Provider", "", "{CA5A01D0-63E0-4FE2-9947-427039A9DEBF}");

        var found = Find();

        Assert.Equal(2, found.Count);
        Assert.Contains(Key(byDefault, MsiReasonKeys.Dependency), found);
        Assert.Contains(Key(byName, MsiReasonKeys.Dependency), found);
    }

    // R25: a provider key is only reported when no dependents other than the product itself remain.
    [Fact]
    public void Shared_dependency_provider_is_not_reported()
    {
        const string bundle = "{0B8C2A6E-1F7D-4C3A-9E21-5D6F7A8B9C0D}";
        var provider = $@"{ClassesInstaller}\Dependencies\Vendor.App.Provider";
        _reg.SetValue(provider, "", ProductCode)
            .AddKey($@"{provider}\Dependents\{bundle}")
            .AddKey($@"{provider}\Dependents\{ProductCode}");

        Assert.Empty(Find());
    }

    [Fact]
    public void Sole_dependency_provider_is_reported_as_safe()
    {
        var byName = $@"{ClassesInstaller}\Dependencies\{ProductCode}";
        var withEmptyDependents = $@"{ClassesInstaller}\Dependencies\Vendor.App.Provider";
        _reg.SetValue(byName, "", ProductCode)
            .AddKey($@"{byName}\Dependents\{ProductCode.ToLowerInvariant()}")
            .SetValue(withEmptyDependents, "", ProductCode)
            .AddKey($@"{withEmptyDependents}\Dependents");

        var found = Find();

        Assert.Equal(2, found.Count);
        Assert.Contains(Key(byName, MsiReasonKeys.Dependency), found);
        Assert.Contains(Key(withEmptyDependents, MsiReasonKeys.Dependency), found);
    }

    [Fact]
    public void Dependency_provider_listing_only_itself_by_non_guid_name_is_reported()
    {
        var provider = $@"{ClassesInstaller}\Dependencies\Vendor.App.Provider";
        _reg.SetValue(provider, "", ProductCode)
            .AddKey($@"{provider}\Dependents\vendor.app.provider");

        Assert.Equal([Key(provider, MsiReasonKeys.Dependency)], Find());
    }

    [Fact]
    public void Dependency_provider_with_unreadable_dependents_is_not_reported()
    {
        var provider = $@"{ClassesInstaller}\Dependencies\Vendor.App.Provider";
        _reg.SetValue(provider, "", ProductCode)
            .AddUnreadableKey($@"{provider}\Dependents");

        Assert.Empty(Find());
    }

    [Fact]
    public void Machine_sid_as_user_sid_does_not_duplicate_findings()
    {
        _reg.AddKey($@"{MachineUserData}\Products\{P}")
            .SetValue($@"{MachineUserData}\Components\00000000000000000000000000000001", P, @"C:\x.dll");

        var found = Find("S-1-5-18");

        Assert.Equal(2, found.Count);
    }

    [Fact]
    public void Product_code_without_braces_and_lowercase_is_accepted()
    {
        _reg.AddKey($@"{ClassesInstaller}\Products\{P}");

        var found = new MsiRegistrationFinder(_reg).Find(ProductCode.Trim('{', '}').ToLowerInvariant(), null);

        Assert.Single(found);
    }

    [Fact]
    public void Invalid_product_code_throws() =>
        Assert.Throws<ArgumentException>(() => new MsiRegistrationFinder(_reg).Find("not-a-guid", null));
}
