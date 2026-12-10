using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.Core.Scan;

/// <summary>
/// Everything the leftover scan needs, collected BEFORE the uninstall (the Uninstall entry is gone afterwards).
/// </summary>
/// <param name="Program">The uninstalled program (identifiers: DisplayName, Publisher, ProductCode, PackageFamilyName…).</param>
/// <param name="Folder">Its install folder from <see cref="InstallFolderResolver"/>, or null.</param>
/// <param name="User">The session user (HKU hive, profile folders; <c>ProfilePath == ""</c> = unknown).</param>
/// <param name="OtherPrograms">
/// The full program population (hidden entries included) minus the scanned program itself (R58: a bundle's chained MSIs
/// stay in it while the bundle is scanned). Nothing in or pointing into these programs' folders is returned.
/// </param>
/// <param name="ServiceNames">Services whose ImagePath lay in the install folder before the uninstall.</param>
/// <param name="CachedMsiPath">The program's <c>LocalPackage</c> (MSI only), or null.</param>
public sealed record ScanContext(InstalledProgram Program, InstallFolder? Folder, SessionUser User,
    IReadOnlyList<InstalledProgram> OtherPrograms, IReadOnlyList<string> ServiceNames, string? CachedMsiPath);
