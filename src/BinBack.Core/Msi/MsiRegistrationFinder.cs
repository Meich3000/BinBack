using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.Core.Msi;

/// <summary>
/// Finds the Windows Installer registration of one product (spec §7.3, "MSI-Registrierung"). All locations are read
/// in the 64-bit view; every <see cref="Leftover.Path"/> is a fully-qualified path of that view. All findings are
/// <see cref="Confidence.Safe"/>; reason keys see <see cref="MsiReasonKeys"/>.
/// </summary>
/// <remarks>
/// Keys that cannot be read are skipped silently; a component key is only reported as a whole key when it was
/// readable, carries no subkeys and has exactly one value: this product's packed code.
/// <c>UserData\&lt;SID&gt;\Components</c> can hold tens of thousands of keys; it is enumerated once per call.
/// </remarks>
public sealed class MsiRegistrationFinder(IRegistryView reg)
{
    private const RegArch View = RegArch.X64;
    private const string MachineSid = "S-1-5-18";
    private const string ClassesInstaller = @"HKLM\SOFTWARE\Classes\Installer";
    private const string InstallerRoot = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer";

    /// <summary>Registration of a machine-scope product (machine locations, plus per-user ones if a SID is given).</summary>
    /// <param name="productCode">Product code with or without braces, any case.</param>
    /// <param name="userSid">SID of the installing user; null skips per-user and managed locations.</param>
    /// <exception cref="ArgumentException"><paramref name="productCode"/> is not a GUID.</exception>
    public IReadOnlyList<Leftover> Find(string productCode, string? userSid) => Find(productCode, userSid, ProgramScope.Machine);

    /// <param name="productCode">Product code with or without braces, any case.</param>
    /// <param name="userSid">SID of the installing user; null skips per-user and managed locations.</param>
    /// <param name="scope">
    /// Scope of the Uninstall entry the code came from. C1: <see cref="ProgramScope.User"/> (a user-controlled HKCU/HKU
    /// entry) searches ONLY the locations of <paramref name="userSid"/> (its hive, <c>UserData\&lt;SID&gt;</c>,
    /// <c>Managed\&lt;SID&gt;</c>) — never the machine registration; without a SID nothing.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="productCode"/> is not a GUID.</exception>
    public IReadOnlyList<Leftover> Find(string productCode, string? userSid, ProgramScope scope)
    {
        var packed = MsiGuid.Pack(productCode);
        var normalized = MsiGuid.Unpack(packed);
        var found = new List<Leftover>();

        if (scope == ProgramScope.Machine)
        {
            // Per machine
            AddKey(found, $@"{ClassesInstaller}\Products\{packed}", MsiReasonKeys.Product);
            AddKey(found, $@"{ClassesInstaller}\Features\{packed}", MsiReasonKeys.Features);
            AddUpgradeCodeValues(found, $@"{ClassesInstaller}\UpgradeCodes", packed);
            AddUserData(found, MachineSid, packed);
            AddDependencyProviders(found, normalized);
        }

        if (!string.IsNullOrWhiteSpace(userSid))
        {
            // Per user
            var userInstaller = $@"HKU\{userSid}\Software\Microsoft\Installer";
            AddKey(found, $@"{userInstaller}\Products\{packed}", MsiReasonKeys.Product);
            AddKey(found, $@"{userInstaller}\Features\{packed}", MsiReasonKeys.Features);
            AddUpgradeCodeValues(found, $@"{userInstaller}\UpgradeCodes", packed);
            if (!userSid.Equals(MachineSid, StringComparison.OrdinalIgnoreCase))
                AddUserData(found, userSid, packed);

            // Managed (per-user installation by policy)
            var managed = $@"{InstallerRoot}\Managed\{userSid}\Installer";
            AddKey(found, $@"{managed}\Products\{packed}", MsiReasonKeys.Managed);
            AddKey(found, $@"{managed}\Features\{packed}", MsiReasonKeys.Managed);
            AddUpgradeCodeValues(found, $@"{managed}\UpgradeCodes", packed);
        }

        return found;
    }

    private void AddUserData(List<Leftover> found, string sid, string packed)
    {
        var userData = $@"{InstallerRoot}\UserData\{sid}";
        AddKey(found, $@"{userData}\Products\{packed}", MsiReasonKeys.UserData);
        AddComponents(found, $@"{userData}\Components", packed);
    }

    private void AddKey(List<Leftover> found, string path, string reason)
    {
        if (reg.CanRead(path, View))
            found.Add(new Leftover(LeftoverKind.MsiRegistration, path, null, Confidence.Safe, reason));
    }

    private void AddUpgradeCodeValues(List<Leftover> found, string container, string packed)
    {
        foreach (var name in reg.GetSubKeyNames(container, View))
        {
            var path = $@"{container}\{name}";
            if (reg.GetValues(path, View).ContainsKey(packed))
                found.Add(new Leftover(LeftoverKind.RegistryValue, path, packed, Confidence.Safe, MsiReasonKeys.UpgradeCode));
        }
    }

    private void AddComponents(List<Leftover> found, string container, string packed)
    {
        foreach (var name in reg.GetSubKeyNames(container, View))
        {
            var path = $@"{container}\{name}";
            if (!reg.CanRead(path, View))
                continue;

            var values = reg.GetValues(path, View);
            if (!values.ContainsKey(packed))
                continue;

            var soleReference = values.Count == 1 && reg.GetSubKeyNames(path, View).Count == 0;
            found.Add(soleReference
                ? new Leftover(LeftoverKind.RegistryKey, path, null, Confidence.Safe, MsiReasonKeys.Component)
                : new Leftover(LeftoverKind.RegistryValue, path, packed, Confidence.Safe, MsiReasonKeys.Component));
        }
    }

    /// <summary>
    /// Provider keys under <c>Classes\Installer\Dependencies</c> that belong to this product: key name or default
    /// value equals the product code. [Annahme] Layout from model knowledge, verified in the Task 17 sandbox run.
    /// Reported only if no other dependents remain (R25): a missing or empty <c>Dependents</c> key, or one whose
    /// subkeys all denote the product itself (name = provider key or = product code). Shared providers and providers
    /// with an unreadable <c>Dependents</c> key are not reported.
    /// </summary>
    private void AddDependencyProviders(List<Leftover> found, string normalizedProductCode)
    {
        var container = $@"{ClassesInstaller}\Dependencies";
        foreach (var name in reg.GetSubKeyNames(container, View))
        {
            var path = $@"{container}\{name}";
            if (!reg.CanRead(path, View))
                continue;

            var nameMatches = MsiGuid.TryNormalize(name, out var fromName) && fromName == normalizedProductCode;
            var defaultMatches = reg.GetValues(path, View).TryGetValue("", out var value)
                                 && MsiGuid.TryNormalize(value as string, out var fromValue)
                                 && fromValue == normalizedProductCode;
            if ((nameMatches || defaultMatches) && HasNoOtherDependents(path, name, normalizedProductCode))
                found.Add(new Leftover(LeftoverKind.MsiRegistration, path, null, Confidence.Safe, MsiReasonKeys.Dependency));
        }
    }

    private bool HasNoOtherDependents(string providerPath, string providerName, string normalizedProductCode)
    {
        var dependents = $@"{providerPath}\Dependents";
        if (!reg.KeyExists(dependents, View))
            return true;
        if (!reg.CanRead(dependents, View))
            return false;

        return reg.GetSubKeyNames(dependents, View).All(dependent =>
            dependent.Equals(providerName, StringComparison.OrdinalIgnoreCase)
            || (MsiGuid.TryNormalize(dependent, out var code) && code == normalizedProductCode));
    }
}
