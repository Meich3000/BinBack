using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.Core.Msi;

/// <summary>
/// Resolves the MSI packages chained by a Burn (WiX) bundle via the dependency registrations under
/// <c>HKLM\SOFTWARE\Classes\Installer\Dependencies</c> (64-bit view).
/// </summary>
/// <remarks>
/// [Annahme] Layout from model knowledge; NOT yet verified by installing a WiX bundle (Task 17 sandbox run).
/// Each chained package registers <c>Dependencies\&lt;provider key&gt;</c> whose default value is the package's
/// product code, and the bundle adds itself as <c>Dependents\&lt;dependent name&gt;</c> below it.
/// <para>
/// Read-only observation on the development PC (2026-12-09, VC++ 14.50 redistributable and .NET SDK 10.0.201 bundles):
/// the dependent name is the bundle id (the Uninstall subkey name), which can differ from <c>BundleProviderKey</c>
/// (e.g. provider key <c>VC,redist.x64,amd64,14.50,bundle</c>, bundle id <c>{91ee571b-…}</c>); the bundle also
/// registers its own provider key, whose default value is the bundle id and which lists itself as dependent.
/// Therefore both the provider key and the bundle id read from <c>Dependencies\&lt;BundleProviderKey&gt;</c> count as
/// dependent names, and the bundle's own provider key and the bundle id are never returned as product codes (R24).
/// Live check with this logic (read-only, same PC/date): <c>VC,redist.x64,amd64,14.50,bundle</c> → 2 MSIs,
/// .NET SDK 10.0.201 bundle <c>{3FEE3199-…}</c> → 27 MSIs, bundle id not among them.
/// </para>
/// </remarks>
public sealed class BundleResolver(IRegistryView reg)
{
    private const RegArch View = RegArch.X64;
    private const string Dependencies = @"HKLM\SOFTWARE\Classes\Installer\Dependencies";

    /// <summary>
    /// Product codes (<c>{UPPERCASE-GUID}</c>, distinct) of all providers the bundle depends on. Providers whose
    /// default value is not a GUID, and unreadable provider keys, are ignored.
    /// </summary>
    public IReadOnlyList<string> GetChainedProductCodes(string bundleProviderKey)
    {
        if (string.IsNullOrWhiteSpace(bundleProviderKey) || bundleProviderKey.Contains('\\'))
            return [];

        var dependentNames = new List<string> { bundleProviderKey };
        var excludedCodes = new List<string>();
        if (MsiGuid.TryNormalize(bundleProviderKey, out var providerAsCode))
            excludedCodes.Add(providerAsCode);
        if (DefaultValue($@"{Dependencies}\{bundleProviderKey}") is { } bundleId
            && !string.IsNullOrWhiteSpace(bundleId) && !bundleId.Contains('\\'))
        {
            dependentNames.Add(bundleId);
            if (MsiGuid.TryNormalize(bundleId, out var bundleIdAsCode))
                excludedCodes.Add(bundleIdAsCode);
        }

        var codes = new List<string>();
        foreach (var provider in reg.GetSubKeyNames(Dependencies, View))
        {
            if (provider.Equals(bundleProviderKey, StringComparison.OrdinalIgnoreCase))
                continue;

            var path = $@"{Dependencies}\{provider}";
            if (!reg.CanRead(path, View)
                || !dependentNames.Any(name => reg.KeyExists($@"{path}\Dependents\{name}", View)))
                continue;

            if (MsiGuid.TryNormalize(DefaultValue(path), out var productCode)
                && !excludedCodes.Contains(productCode)
                && !codes.Contains(productCode))
                codes.Add(productCode);
        }
        return codes;
    }

    private string? DefaultValue(string path) =>
        reg.CanRead(path, View) && reg.GetValues(path, View).TryGetValue("", out var value) ? value as string : null;
}
