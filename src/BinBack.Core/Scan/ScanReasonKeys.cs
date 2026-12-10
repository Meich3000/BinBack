namespace BinBack.Core.Scan;

/// <summary>
/// <see cref="Model.Leftover.ReasonKey"/> values produced by <see cref="LeftoverScanner"/> (resource keys for the
/// "Begründung" column). MSI registration findings use <see cref="Msi.MsiReasonKeys"/>.
/// </summary>
public static class ScanReasonKeys
{
    /// <summary>The (reliable) install folder itself.</summary>
    public const string InInstallFolder = "scan.inInstallFolder";

    /// <summary>The unreliable install folder (e.g. a vendor folder), reported only if empty after the other findings.</summary>
    public const string InstallFolderUnreliable = "scan.installFolderUnreliable";

    /// <summary>Folder named exactly like the program in AppData (Roaming, Local, LocalLow) of the session user.</summary>
    public const string AppDataExactName = "scan.appDataExactName";

    /// <summary>Folder named exactly like the program in ProgramData.</summary>
    public const string ExactNameFolder = "scan.exactNameFolder";

    /// <summary>
    /// Folder named like the program in Program Files / Program Files (x86) — only "Unsicher" (R34), the reliable
    /// install folder is reported separately.
    /// </summary>
    public const string ProgramFilesName = "scan.programFilesName";

    /// <summary>Registry key <c>Software\&lt;DisplayName&gt;</c>.</summary>
    public const string ExactNameKey = "scan.exactNameKey";

    /// <summary>Folder or key matched only by the DisplayName without version/architecture suffixes.</summary>
    public const string NameSimilar = "scan.nameSimilar";

    /// <summary>Publisher folder/key, reported only if empty after deleting the other findings.</summary>
    public const string PublisherOnly = "scan.publisherOnly";

    /// <summary>Registry key <c>Software\&lt;Publisher&gt;\&lt;DisplayName&gt;</c>.</summary>
    public const string PublisherProductKey = "scan.publisherProductKey";

    /// <summary>Run/RunOnce value whose command points into the install folder.</summary>
    public const string RunValue = "scan.runValue";

    /// <summary>App Paths key whose executable lies in the install folder.</summary>
    public const string AppPath = "scan.appPath";

    /// <summary>Service whose image lies in the install folder.</summary>
    public const string Service = "scan.service";

    /// <summary>Driver service whose image lies in the install folder: shown only, never deleted.</summary>
    public const string ServiceDriverInfo = "scan.serviceDriverInfo";

    /// <summary>Scheduled task whose action points into the install folder.</summary>
    public const string Task = "scan.task";

    /// <summary>Shortcut whose target lies in the install folder.</summary>
    public const string Shortcut = "scan.shortcut";

    /// <summary>Shortcut whose target lay in the install folder and no longer exists.</summary>
    public const string ShortcutMissingTarget = "scan.shortcutMissingTarget";

    /// <summary>COM class (<c>CLSID\{…}</c>) whose server lies in the install folder.</summary>
    public const string ComServer = "scan.comServer";

    /// <summary><c>%LOCALAPPDATA%\Packages\&lt;PackageFamilyName&gt;</c> of a Store app.</summary>
    public const string StorePackageFolder = "scan.storePackageFolder";

    /// <summary>The cached installer package <c>C:\Windows\Installer\&lt;x&gt;.msi</c> (LocalPackage).</summary>
    public const string CachedMsi = "scan.cachedMsi";

    /// <summary>PATH contains an entry in the install folder (info only).</summary>
    public const string InfoPath = "scan.infoPath";

    /// <summary>SharedDLLs counter for a file in the install folder (info only).</summary>
    public const string InfoSharedDlls = "scan.infoSharedDlls";

    /// <summary>File association (ProgID) whose command points into the install folder (info only).</summary>
    public const string InfoFileAssoc = "scan.infoFileAssoc";
}
