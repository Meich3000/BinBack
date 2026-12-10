namespace BinBack.Core.Model;

public enum ProgramKind { Msi, Exe, Store }

public enum ProgramScope { Machine, User }

/// <summary>Registry view: <see cref="X64"/> = 64-bit view, <see cref="X86"/> = 32-bit (WOW6432Node) view.</summary>
public enum RegArch { X64, X86 }

/// <summary>One installed program as read from an Uninstall key or the Store package list.</summary>
public sealed record InstalledProgram(
    string Id, string DisplayName, string? Publisher, string? Version, ProgramKind Kind, ProgramScope Scope, RegArch Arch,
    string? InstallLocation, string? UninstallString, string? QuietUninstallString, string? DisplayIcon,
    long? EstimatedSizeKb, DateOnly? InstallDate, string? ProductCode, string RegistryKeyPath,
    bool IsSystemComponent, bool HasParent, string? BundleProviderKey,
    string? PackageFullName, string? PackageFamilyName)
{
    public bool IsBroken { get; init; }

    public IReadOnlyList<string> ChainedProductCodes { get; init; } = [];
}
