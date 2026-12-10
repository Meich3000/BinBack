namespace BinBack.Core.Msi;

/// <summary>Installation state of an MSI product as reported by Windows Installer.</summary>
public enum MsiProductState { Unknown, Absent, Advertised, Installed }

/// <summary>The few Windows Installer calls forced removal needs. Product codes are <c>{GUID}</c> strings.</summary>
/// <remarks>
/// C1: <see cref="QueryProductState"/>, <see cref="GetLocalPackage"/> and <see cref="ConfigureProductAbsent"/> resolve
/// the product in THIS process's contexts, which include the machine context. A per-user Uninstall entry (HKCU/HKU) is
/// user-controlled; its product code must first be confirmed with <see cref="QueryUserProductState"/> (see
/// <see cref="MsiUserContext"/>), which never looks at the machine context.
/// </remarks>
public interface IMsiApi
{
    /// <summary><c>MsiQueryProductStateW</c>; unknown products and invalid arguments map to <see cref="MsiProductState.Unknown"/>.</summary>
    MsiProductState QueryProductState(string productCode);

    /// <summary>Path of the cached installer package (<c>INSTALLPROPERTY_LOCALPACKAGE</c>), or null if unavailable.</summary>
    string? GetLocalPackage(string productCode);

    /// <summary>
    /// Removes the product: <c>MsiConfigureProductExW(code, INSTALLLEVEL_DEFAULT, INSTALLSTATE_ABSENT,
    /// "REBOOT=ReallySuppress")</c>. Returns the Windows Installer result code (0/3010/1641 success, 1602 cancelled,
    /// 1605 unknown product).
    /// </summary>
    int ConfigureProductAbsent(string productCode);

    /// <summary>
    /// State of the product in the PER-USER contexts of <paramref name="userSid"/> only — managed, then unmanaged:
    /// <c>MsiGetProductInfoExW(code, sid, MSIINSTALLCONTEXT_USERMANAGED | _USERUNMANAGED, INSTALLPROPERTY_PRODUCTSTATE)</c>,
    /// one context per call. The machine context is never consulted. Not registered for that user, invalid arguments
    /// or any other error → <see cref="MsiProductState.Unknown"/>.
    /// </summary>
    MsiProductState QueryUserProductState(string productCode, string userSid);

    /// <summary>
    /// <c>INSTALLPROPERTY_LOCALPACKAGE</c> of the product in the per-user contexts of <paramref name="userSid"/> only
    /// (managed, then unmanaged); null if the product is not registered for that user or the value is unavailable.
    /// </summary>
    string? GetUserLocalPackage(string productCode, string userSid);
}
