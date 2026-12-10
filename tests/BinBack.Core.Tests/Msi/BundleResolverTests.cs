using BinBack.Core.Msi;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Msi;

// [Annahme] Burn dependency layout from model knowledge – to be verified with a WiX bundle in the Task 17 sandbox run.
public class BundleResolverTests
{
    private const string Dependencies = @"HKLM\SOFTWARE\Classes\Installer\Dependencies";
    private const string Bundle = "{0B8C2A6E-1F7D-4C3A-9E21-5D6F7A8B9C0D}";
    private const string OtherBundle = "{1C9D3B7F-2A8E-4D4B-8F32-6E7A8B9C0D1E}";
    private const string Msi1 = "{CA5A01D0-63E0-4FE2-9947-427039A9DEBF}";
    private const string Msi2 = "{DF3680A9-B4C6-48D1-ACEF-0FF004446314}";

    private readonly FakeRegistryView _reg = new();

    private IReadOnlyList<string> Resolve(string bundle = Bundle) => new BundleResolver(_reg).GetChainedProductCodes(bundle);

    [Fact]
    public void BundleResolver_returns_chained_msis()
    {
        _reg.SetValue($@"{Dependencies}\{{Prov1}}", "", Msi1)
            .AddKey($@"{Dependencies}\{{Prov1}}\Dependents\{Bundle}");

        Assert.Equal([Msi1], Resolve());
    }

    [Fact]
    public void Only_providers_depended_on_by_this_bundle_are_returned_normalized()
    {
        _reg.SetValue($@"{Dependencies}\Prov1", "", Msi1.ToLowerInvariant())
            .AddKey($@"{Dependencies}\Prov1\Dependents\{Bundle.ToLowerInvariant()}")
            .SetValue($@"{Dependencies}\Prov2", "", Msi2.Trim('{', '}'))
            .AddKey($@"{Dependencies}\Prov2\Dependents\{Bundle}")
            .AddKey($@"{Dependencies}\Prov2\Dependents\{OtherBundle}")
            .SetValue($@"{Dependencies}\Prov3", "", "{B0B0B0B0-0000-4000-8000-000000000000}")
            .AddKey($@"{Dependencies}\Prov3\Dependents\{OtherBundle}");

        var codes = Resolve();

        Assert.Equal(2, codes.Count);
        Assert.Contains(Msi1, codes);
        Assert.Contains(Msi2, codes);
    }

    [Fact]
    public void Non_guid_or_missing_default_values_are_ignored()
    {
        _reg.SetValue($@"{Dependencies}\Prov1", "", "Microsoft.VCRedist.14")
            .AddKey($@"{Dependencies}\Prov1\Dependents\{Bundle}")
            .SetValue($@"{Dependencies}\Prov2", "", 42)
            .AddKey($@"{Dependencies}\Prov2\Dependents\{Bundle}")
            .AddKey($@"{Dependencies}\Prov3\Dependents\{Bundle}");

        Assert.Empty(Resolve());
    }

    [Fact]
    public void Duplicate_product_codes_are_returned_once()
    {
        _reg.SetValue($@"{Dependencies}\Prov1", "", Msi1)
            .AddKey($@"{Dependencies}\Prov1\Dependents\{Bundle}")
            .SetValue($@"{Dependencies}\Prov2", "", Msi1.ToLowerInvariant())
            .AddKey($@"{Dependencies}\Prov2\Dependents\{Bundle}");

        Assert.Equal([Msi1], Resolve());
    }

    [Fact]
    public void Unreadable_provider_keys_are_skipped()
    {
        _reg.AddUnreadableKey($@"{Dependencies}\Prov1")
            .AddKey($@"{Dependencies}\Prov1\Dependents\{Bundle}");

        Assert.Empty(Resolve());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"Prov\Sub")]
    public void Empty_or_nested_bundle_keys_yield_nothing(string bundle)
    {
        _reg.SetValue($@"{Dependencies}\Prov1", "", Msi1)
            .AddKey($@"{Dependencies}\Prov1\Dependents\{Bundle}");

        Assert.Empty(Resolve(bundle));
    }

    [Fact]
    public void Missing_dependencies_root_yields_nothing() => Assert.Empty(Resolve());

    // Shape observed read-only on the dev PC 2026-12-09 (VC++ 14.50 redistributable): dependents are named by the
    // bundle id, not by BundleProviderKey, and the bundle registers its own provider key.
    [Fact]
    public void Provider_key_differing_from_bundle_id_resolves_via_own_provider_default()
    {
        const string providerKey = "VC,redist.x64,amd64,14.50,bundle";
        _reg.SetValue($@"{Dependencies}\{providerKey}", "", Bundle.ToLowerInvariant())
            .AddKey($@"{Dependencies}\{providerKey}\Dependents\{Bundle.ToLowerInvariant()}")
            .SetValue($@"{Dependencies}\Microsoft.VS.VC_RuntimeMinimumVSU_amd64,v14", "", Msi1)
            .AddKey($@"{Dependencies}\Microsoft.VS.VC_RuntimeMinimumVSU_amd64,v14\Dependents\{Bundle.ToLowerInvariant()}")
            .SetValue($@"{Dependencies}\Microsoft.VS.VC_RuntimeAdditionalVSU_amd64,v14", "", Msi2)
            .AddKey($@"{Dependencies}\Microsoft.VS.VC_RuntimeAdditionalVSU_amd64,v14\Dependents\{OtherBundle}");

        Assert.Equal([Msi1], Resolve(providerKey));
    }

    // Shape observed read-only on the dev PC 2026-12-09 (.NET SDK 10.0.201): provider key == bundle id, self-dependent.
    [Fact]
    public void Bundle_own_provider_registration_is_not_returned()
    {
        _reg.SetValue($@"{Dependencies}\{Bundle}", "", Bundle)
            .AddKey($@"{Dependencies}\{Bundle}\Dependents\{Bundle}")
            .SetValue($@"{Dependencies}\{Msi1}", "", Msi1)
            .AddKey($@"{Dependencies}\{Msi1}\Dependents\{Bundle}")
            .SetValue($@"{Dependencies}\windowsdesktop_runtime_x64", "", Msi2)
            .AddKey($@"{Dependencies}\windowsdesktop_runtime_x64\Dependents\{Bundle}");

        var codes = Resolve();

        Assert.Equal(2, codes.Count);
        Assert.Contains(Msi1, codes);
        Assert.Contains(Msi2, codes);
    }

    [Fact]
    public void Empty_default_of_bundle_provider_key_is_not_used_as_dependent_name()
    {
        const string providerKey = "Vendor.Bundle";
        _reg.SetValue($@"{Dependencies}\{providerKey}", "", "")
            .SetValue($@"{Dependencies}\Prov1", "", Msi1)
            .AddKey($@"{Dependencies}\Prov1\Dependents\{OtherBundle}");

        Assert.Empty(Resolve(providerKey));
    }
}
