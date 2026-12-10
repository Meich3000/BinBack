using System.IO.Abstractions;
using System.Text.RegularExpressions;
using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Platform;
using BinBack.Core.Safety;

namespace BinBack.Core.Inventory;

/// <summary>
/// The complete program list (spec §7.1): Uninstall entries of HKLM (64/32 bit) and of the session user's hive,
/// followed by the session user's Store packages. Returns the FULL population — system components, patches
/// (<c>ParentKeyName</c>), chained bundle MSIs, Store frameworks and system apps stay in the list (flagged via
/// <see cref="InstalledProgram.IsSystemComponent"/>/<see cref="InstalledProgram.HasParent"/>); the UI filters,
/// the scanner relies on all entries.
/// </summary>
/// <remarks>
/// <para>Orphans (<see cref="InstalledProgram.IsBroken"/>). Principle: a false "broken" would offer forced removal of
/// a working program, a missed orphan only keeps the normal uninstall action — whatever cannot be checked is not
/// broken.</para>
/// <list type="bullet">
/// <item>MSI entries: the product code checked is the key name if <c>WindowsInstaller=1</c>, otherwise the GUID of
///   the <c>/X{…}</c> or <c>/I{…}</c> argument of the UninstallString (or of ModifyPath, only if the UninstallString
///   is missing or itself msiexec — R32: a non-msiexec UninstallString gets the EXE rule) — a visible ARP entry may
///   sit under another GUID (e.g. the UpgradeCode) than the real product. No GUID argument → not checkable, not broken;
///   <c>WindowsInstaller=1</c> with a non-GUID key name → EXE rule. Broken if <c>MsiQueryProductState</c> is
///   Absent/Unknown, or (state Installed) the cached package (<c>LocalPackage</c>) is unknown or missing on disk.
///   Advertised is never broken (R30: advertised products may have no cached package). A per-user MSI entry while
///   the tool runs as a foreign admin is never broken (Windows Installer only sees this process's user context).
///   C1: a per-user entry (user-controlled) is checked with the session user's per-user contexts only
///   (<see cref="IMsiApi.QueryUserProductState"/>/<see cref="IMsiApi.GetUserLocalPackage"/>); a code that is not
///   registered for the user but known elsewhere (e.g. a machine product) gets the EXE rule, a code known nowhere is
///   an orphan.</item>
/// <item>EXE entries (R13): broken if the UninstallString is missing, or if every candidate executable (quoted path, or
///   every unquoted prefix ending in <c>.exe</c>) is definitely missing. Not broken if no executable can be parsed or
///   any candidate cannot be checked (relative or invalid path, user variable, drive/share not reachable, access
///   denied). 32-bit (WOW6432Node) entries are also checked in their 32-bit view: <c>%ProgramFiles%</c> →
///   <c>%ProgramFiles(x86)%</c>, <c>%CommonProgramFiles%</c> → <c>%CommonProgramFiles(x86)%</c>, <c>System32</c> →
///   <c>SysWOW64</c>, <c>Sysnative</c> → <c>System32</c>; a candidate exists if any variant exists.</item>
/// <item>A file counts as missing only if its drive/share root is reachable and the lookup reports file/directory not
///   found (or the name contains characters no file name can have). An elevated token does not see the user's mapped
///   network drives, and removable drives may be unplugged; access denied and other I/O errors are not checkable.</item>
/// <item>Store packages are never marked broken here.</item>
/// </list>
/// <para>Environment variables: user-scope entries get <c>%USERPROFILE%</c>, <c>%APPDATA%</c> and
/// <c>%LOCALAPPDATA%</c> from <see cref="SessionUser.ProfilePath"/> (<c>""</c> = unknown: not substituted); afterwards
/// only <see cref="PathNormalizer.MachineVariables"/> are expanded. Any other variable makes the path uncheckable,
/// because this process may run under a different account than the session user.</para>
/// <para>Bundles: machine entries with <c>BundleProviderKey</c> get <see cref="InstalledProgram.ChainedProductCodes"/>
/// from <see cref="BundleResolver"/> (HKLM providers; per-user entries never, C1); the chained MSI entries are not
/// hidden or removed.</para>
/// </remarks>
public sealed partial class ProgramInventory(
    IRegistryView registry, IMsiApi msi, IFileSystem fileSystem, IStoreAppSource storeApps, BundleResolver bundles)
{
    private static readonly string WindowsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string System32 = Path.Join(WindowsFolder, "System32");
    private static readonly string SysWow64 = Path.Join(WindowsFolder, "SysWOW64");
    private static readonly string Sysnative = Path.Join(WindowsFolder, "Sysnative");

    /// <summary>Characters not allowed in Windows file/folder names (besides the separators and the root's colon).</summary>
    private static readonly System.Buffers.SearchValues<char> InvalidNameChars =
        System.Buffers.SearchValues.Create(":*?\"<>|");

    /// <summary><c>HRESULT_FROM_WIN32(ERROR_INVALID_NAME)</c>: "The filename, directory name, or volume label syntax is incorrect".</summary>
    private const int ErrorInvalidNameHResult = unchecked((int)0x8007007B);

    private enum FileCheck { Exists, Missing, Uncheckable }

    /// <summary>Reads the full program list of <paramref name="user"/> (see class remarks).</summary>
    /// <remarks>
    /// Blocking: registry, file-system (possibly network shares), Windows Installer and WinRT (PackageManager) calls.
    /// Never call on the UI thread.
    /// </remarks>
    public IReadOnlyList<InstalledProgram> Load(SessionUser user)
    {
        ArgumentNullException.ThrowIfNull(user);

        var programs = new List<InstalledProgram>();
        foreach (var entry in new UninstallEntryReader(registry).ReadAll(user.Sid))
        {
            programs.Add(entry with
            {
                IsBroken = IsBroken(entry, user),
                // C1: the dependency providers are machine-wide (HKLM); a per-user entry never claims machine MSIs
                ChainedProductCodes = entry.Scope == ProgramScope.Machine && entry.BundleProviderKey is { } key
                    ? bundles.GetChainedProductCodes(key)
                    : [],
            });
        }

        programs.AddRange(storeApps.List(user.Sid));
        return programs;
    }

    private bool IsBroken(InstalledProgram entry, SessionUser user)
    {
        if (entry.Kind != ProgramKind.Msi)
            return IsBrokenExe(entry, user);

        var values = registry.CanRead(entry.RegistryKeyPath, entry.Arch)
            ? registry.GetValues(entry.RegistryKeyPath, entry.Arch)
            : new Dictionary<string, object?>();
        if (RegistryValueParser.ParseInteger(values.GetValueOrDefault("WindowsInstaller")) == 1)
            return entry.ProductCode is { } keyCode ? IsBrokenMsi(entry, keyCode, user) : IsBrokenExe(entry, user);

        // R32: a non-msiexec UninstallString (wrapper/setup.exe) is what actually uninstalls; a ModifyPath GUID may be
        // stale (major upgrade), so such entries follow the EXE rule.
        if (!string.IsNullOrWhiteSpace(entry.UninstallString) && !UninstallEntryReader.IsMsiExecCommand(entry.UninstallString))
            return IsBrokenExe(entry, user);

        var argumentCode = MsiExecProductCode(entry.UninstallString)
                           ?? MsiExecProductCode(RegistryValueParser.ParseString(values.GetValueOrDefault("ModifyPath")));
        return argumentCode is not null && IsBrokenMsi(entry, argumentCode, user); // no GUID argument: not checkable
    }

    /// <summary>Normalized product code of a <c>/X{…}</c> or <c>/I{…}</c> msiexec argument; null if none.</summary>
    private static string? MsiExecProductCode(string? command) =>
        command is not null
        && MsiExecProductArgument().Match(command) is { Success: true } match
        && MsiGuid.TryNormalize(match.Groups[1].Value, out var code)
            ? code
            : null;

    private bool IsBrokenMsi(InstalledProgram entry, string productCode, SessionUser user)
    {
        if (entry.Scope == ProgramScope.User && user.IsForeignAdmin)
            return false;
        if (entry.Scope == ProgramScope.User)
            return IsBrokenUserMsi(entry, productCode, user);

        switch (msi.QueryProductState(productCode))
        {
            case MsiProductState.Advertised:
                return false; // R30
            case MsiProductState.Installed:
                break;
            default:
                return true; // Absent, Unknown
        }

        var localPackage = msi.GetLocalPackage(productCode);
        if (string.IsNullOrWhiteSpace(localPackage))
            return true;
        return TryNormalize(localPackage, out var path) && CheckFile(path) == FileCheck.Missing;
    }

    /// <summary>
    /// C1: a per-user entry is judged in the session user's per-user contexts only. Registered there → the MSI rule
    /// with the user's state and cached package. Not registered there but known to this process's contexts (i.e. a
    /// machine product, or another context) → the code says nothing about this entry: EXE rule. Known nowhere → orphan.
    /// </summary>
    private bool IsBrokenUserMsi(InstalledProgram entry, string productCode, SessionUser user)
    {
        switch (msi.QueryUserProductState(productCode, user.Sid))
        {
            case MsiProductState.Advertised:
                return false; // R30
            case MsiProductState.Installed:
                var localPackage = msi.GetUserLocalPackage(productCode, user.Sid);
                if (string.IsNullOrWhiteSpace(localPackage))
                    return true;
                return TryNormalize(localPackage, out var path) && CheckFile(path) == FileCheck.Missing;
        }

        return msi.QueryProductState(productCode) is MsiProductState.Installed or MsiProductState.Advertised
            ? IsBrokenExe(entry, user)
            : true;
    }

    private bool IsBrokenExe(InstalledProgram entry, SessionUser user)
    {
        if (string.IsNullOrWhiteSpace(entry.UninstallString))
            return true;

        var candidates = RegistryValueParser.ParseCommandExecutableCandidates(entry.UninstallString);
        if (candidates.Count == 0)
            return false; // no executable parseable: unknown, not broken (R13)

        // Broken only if every candidate is definitely missing; one existing or uncheckable candidate is enough.
        return candidates.All(candidate => CheckCandidate(ExpandForEntry(candidate, entry, user), entry.Arch) == FileCheck.Missing);
    }

    /// <summary>
    /// Checks a candidate in all its views: exists if any variant exists, otherwise uncheckable if any variant is,
    /// otherwise missing.
    /// </summary>
    private FileCheck CheckCandidate(string rawPath, RegArch arch)
    {
        var rawVariants = new List<string> { rawPath };
        if (arch == RegArch.X86)
        {
            var redirected = rawPath
                .Replace("%ProgramFiles%", "%ProgramFiles(x86)%", StringComparison.OrdinalIgnoreCase)
                .Replace("%CommonProgramFiles%", "%CommonProgramFiles(x86)%", StringComparison.OrdinalIgnoreCase);
            if (!redirected.Equals(rawPath, StringComparison.Ordinal))
                rawVariants.Add(redirected);
        }

        var paths = new List<string>();
        foreach (var raw in rawVariants)
        {
            if (!TryNormalize(raw, out var path))
                return FileCheck.Uncheckable;
            paths.Add(path);
            if (arch == RegArch.X86 && RemapSystemFolder(path) is { } remapped)
                paths.Add(remapped);
        }

        var checks = paths.Select(CheckFile).ToList();
        if (checks.Contains(FileCheck.Exists))
            return FileCheck.Exists;
        return checks.Contains(FileCheck.Uncheckable) ? FileCheck.Uncheckable : FileCheck.Missing;
    }

    /// <summary>What a 32-bit process sees: <c>System32</c> is <c>SysWOW64</c>, <c>Sysnative</c> is <c>System32</c>.</summary>
    private static string? RemapSystemFolder(string normalizedPath)
    {
        foreach (var (from, to) in new[] { (System32, SysWow64), (Sysnative, System32) })
        {
            if (PathNormalizer.IsUnderNormalized(normalizedPath, from))
                return Path.Join(to, normalizedPath[(from.Length + 1)..]);
        }
        return null;
    }

    /// <summary>Substitutes the session user's profile variables in user-scope entries.</summary>
    private static string ExpandForEntry(string path, InstalledProgram entry, SessionUser user)
    {
        if (entry.Scope != ProgramScope.User || !path.Contains('%') || string.IsNullOrWhiteSpace(user.ProfilePath))
            return path;

        var profile = user.ProfilePath.Trim();
        return path
            .Replace("%USERPROFILE%", profile, StringComparison.OrdinalIgnoreCase)
            .Replace("%APPDATA%", Path.Join(profile, "AppData", "Roaming"), StringComparison.OrdinalIgnoreCase)
            .Replace("%LOCALAPPDATA%", Path.Join(profile, "AppData", "Local"), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Normalizes; false if a non-machine variable remains or the path is relative/invalid.</summary>
    private static bool TryNormalize(string path, out string normalized)
    {
        normalized = "";
        if (PathNormalizer.ContainsNonMachineVariable(path))
            return false;

        try
        {
            normalized = PathNormalizer.Normalize(path);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Missing only if the root (drive or share) is reachable and the lookup reports not found, or the name is
    /// syntactically impossible; access denied, other I/O errors and unreachable roots are uncheckable. A directory at
    /// the path counts as missing (not a file).
    /// </summary>
    private FileCheck CheckFile(string normalizedPath)
    {
        try
        {
            var root = Path.GetPathRoot(normalizedPath);
            if (string.IsNullOrEmpty(root) || !fileSystem.Directory.Exists(root))
                return FileCheck.Uncheckable;

            // A name that no file can have (e.g. the prefix "C:\A\u.exe /log C:\L\x.exe") does not exist (R13).
            if (normalizedPath.AsSpan(root.Length).IndexOfAny(InvalidNameChars) >= 0)
                return FileCheck.Missing;

            var attributes = fileSystem.File.GetAttributes(normalizedPath);
            return attributes.HasFlag(FileAttributes.Directory) ? FileCheck.Missing : FileCheck.Exists;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or ArgumentException
                                       or NotSupportedException
                                   || (ex is IOException && ex.HResult == ErrorInvalidNameHResult))
        {
            return FileCheck.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FileCheck.Uncheckable;
        }
    }

    /// <summary><c>/X{GUID}</c>, <c>/x {GUID}</c>, <c>/I{GUID}</c> (also with <c>-</c>).</summary>
    [GeneratedRegex(@"(?:^|\s)[/-][XxIi]\s*(\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\})")]
    private static partial Regex MsiExecProductArgument();
}
