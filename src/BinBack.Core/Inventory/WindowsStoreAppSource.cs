using Windows.ApplicationModel;
using Windows.Management.Deployment;
using BinBack.Core.Model;

namespace BinBack.Core.Inventory;

/// <summary>
/// <see cref="IStoreAppSource"/> over <see cref="PackageManager"/>. Listing packages of another user requires
/// administrator rights (the tool always runs elevated).
/// </summary>
public sealed class WindowsStoreAppSource : IStoreAppSource
{
    public IReadOnlyList<InstalledProgram> List(string userSid)
    {
        ArgumentNullException.ThrowIfNull(userSid);

        var programs = new List<InstalledProgram>();
        try
        {
            foreach (var package in new PackageManager().FindPackagesForUser(userSid))
            {
                try
                {
                    programs.Add(ToProgram(package));
                }
                catch (Exception)
                {
                    // A single unreadable package (e.g. being serviced, broken registration) is skipped.
                }
            }
        }
        catch (Exception)
        {
            // The whole enumeration failed (deployment service unavailable, access denied, invalid SID): the program
            // list stays usable without Store apps. No logger exists yet.
            return [];
        }
        return programs;
    }

    public async Task<bool> RemoveAsync(string packageFullName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageFullName);
        try
        {
            var result = await new PackageManager().RemovePackageAsync(packageFullName);
            return result.ExtendedErrorCode is null || result.ExtendedErrorCode.HResult == 0;
        }
        catch (Exception)
        {
            return false; // the operation reports failure by throwing (COMException with the deployment HRESULT)
        }
    }

    private static InstalledProgram ToProgram(Package package)
    {
        var id = package.Id;
        var version = id.Version;
        var displayName = package.DisplayName;

        return new InstalledProgram(
            Id: $"Store|{id.FullName}",
            DisplayName: string.IsNullOrWhiteSpace(displayName) ? id.Name : displayName,
            Publisher: package.PublisherDisplayName,
            Version: $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}",
            Kind: ProgramKind.Store,
            Scope: ProgramScope.User,
            Arch: id.Architecture == global::Windows.System.ProcessorArchitecture.X86 ? RegArch.X86 : RegArch.X64,
            InstallLocation: InstalledPath(package),
            UninstallString: null,
            QuietUninstallString: null,
            DisplayIcon: null,
            EstimatedSizeKb: null,
            InstallDate: InstalledDate(package),
            ProductCode: null,
            RegistryKeyPath: "",
            IsSystemComponent: package.IsFramework || package.IsResourcePackage
                                                   || package.SignatureKind == PackageSignatureKind.System,
            HasParent: false,
            BundleProviderKey: null,
            PackageFullName: id.FullName,
            PackageFamilyName: id.FamilyName);
    }

    private static string? InstalledPath(Package package)
    {
        try
        {
            return package.InstalledLocation?.Path;
        }
        catch (Exception)
        {
            return null; // InstalledLocation throws if the package folder is missing or inaccessible
        }
    }

    private static DateOnly? InstalledDate(Package package)
    {
        try
        {
            var date = package.InstalledDate;
            return date == default ? null : DateOnly.FromDateTime(date.LocalDateTime);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
