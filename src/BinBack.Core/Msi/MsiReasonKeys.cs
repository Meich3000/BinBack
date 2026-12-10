namespace BinBack.Core.Msi;

/// <summary><see cref="Model.Leftover.ReasonKey"/> values produced by <see cref="MsiRegistrationFinder"/>.</summary>
public static class MsiReasonKeys
{
    /// <summary>Whole product key: <c>…\Installer\Products\&lt;packed&gt;</c> (machine: Classes, user: HKU).</summary>
    public const string Product = "msi.product";

    /// <summary>Whole feature key: <c>…\Installer\Features\&lt;packed&gt;</c> (machine: Classes, user: HKU).</summary>
    public const string Features = "msi.features";

    /// <summary>Whole key <c>…\Installer\UserData\&lt;SID&gt;\Products\&lt;packed&gt;</c>.</summary>
    public const string UserData = "msi.userdata";

    /// <summary>Value <c>&lt;packed&gt;</c> under an <c>UpgradeCodes\&lt;packed upgrade code&gt;</c> key.</summary>
    public const string UpgradeCode = "msi.upgradecode";

    /// <summary>
    /// <c>UserData\&lt;SID&gt;\Components\&lt;packed component&gt;</c>: the value <c>&lt;packed&gt;</c>, or the whole key
    /// when this product is its only reference.
    /// </summary>
    public const string Component = "msi.component";

    /// <summary>Whole key <c>…\Installer\Managed\&lt;SID&gt;\Installer\{Products,Features}\&lt;packed&gt;</c>.</summary>
    public const string Managed = "msi.managed";

    /// <summary>Whole dependency provider key <c>HKLM\SOFTWARE\Classes\Installer\Dependencies\&lt;provider&gt;</c> of the product.</summary>
    public const string Dependency = "msi.dependency";
}
