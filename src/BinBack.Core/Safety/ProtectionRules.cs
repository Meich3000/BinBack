using System.Security;

namespace BinBack.Core.Safety;

/// <summary>
/// Hard protection rules (spec §7.3 "Schutzregeln"): anything for which these return <c>true</c> must never be
/// offered for deletion or deleted, not even on manual selection. Every rule fails closed: input that cannot be
/// parsed is protected.
/// </summary>
/// <remarks>
/// File system — protected are:
/// <list type="bullet">
/// <item>the whole Windows directory subtree (incl. System32/SysWOW64); the only exception is the single file passed
///   as <c>allowedCachedMsi</c>, and only if it is an <c>.msi</c> lying directly in <c>&lt;Windows&gt;\Installer</c>;</item>
/// <item>every <see cref="IKnownFolders"/> root itself plus the derived search roots <c>Start Menu\Programs</c>,
///   <c>Start Menu\Programs\Startup</c> (common and session) and <c>&lt;SessionLocalAppData&gt;\Packages</c>, and the
///   container folders (R16) <c>ProgramFiles\WindowsApps</c>, <c>ProgramFilesX86\InstallShield Installation
///   Information</c>, <c>ProgramData\Package Cache</c>, <c>ProgramData\Microsoft</c>, session
///   <c>AppData\Roaming\Microsoft</c>, <c>AppData\Local\Microsoft</c>, <c>AppData\Local\Temp</c>,
///   <c>AppData\Local\Programs</c>;</item>
/// <item>every ancestor of such a root (e.g. <c>…\AppData</c>, <c>C:\ProgramData\Microsoft\Windows</c>);</item>
/// <item>every profile root directly below <see cref="IKnownFolders.UsersRoot"/> and its <c>AppData</c>,
///   <c>AppData\Roaming</c>, <c>AppData\Local</c>, <c>AppData\LocalLow</c> (all users, not only the session user);</item>
/// <item>every drive root, and every path that is not a plain local drive path (empty, relative, UNC, device or
///   volume paths, alternate data streams, wildcards).</item>
/// </list>
/// Everything strictly below a non-Windows root (e.g. <c>C:\Program Files\Foo</c>) is not protected by these rules.
/// Profile containers (R18) apply to every profile below UsersRoot and to the session profile:
/// <c>AppData\Roaming\Microsoft</c>, <c>AppData\Local\{Microsoft,Temp,Programs,Package Cache,Packages}</c>,
/// <c>AppData\LocalLow</c> and their ancestors; <c>InstallShield Installation Information</c> is protected below
/// both Program Files folders.
/// <para>
/// Links (R17): a path is checked twice — lexically and after resolving junctions/symlinks via
/// <see cref="IPathResolver"/> — and is protected if EITHER form is protected, if resolution fails, or if it
/// resolves to a non-local path. (E.g. <c>C:\Users\All Users\Microsoft</c> resolves to
/// <c>C:\ProgramData\Microsoft</c>.)
/// </para>
/// <para>
/// Registry — protected are the listed keys THEMSELVES and their ancestors, never their subtrees (otherwise MSI
/// cleanup would be impossible): every hive root (<c>HKLM</c>, <c>HKCU</c>, <c>HKU</c>, <c>HKCR</c>, every
/// <c>HKLM\&lt;hive&gt;</c> such as <c>HKLM\SOFTWARE</c>/<c>HKLM\SYSTEM</c>, every <c>HKU\&lt;sid&gt;</c> and
/// <c>HKU\&lt;sid&gt;_Classes</c>); in HKLM, HKCU and <c>HKU\&lt;sid&gt;</c>: <c>SOFTWARE</c>,
/// <c>SOFTWARE\Microsoft</c>, <c>SOFTWARE\Classes</c>, <c>SOFTWARE\WOW6432Node</c>, <c>SOFTWARE\WOW6432Node\Microsoft</c>,
/// <c>SOFTWARE\WOW6432Node\Classes</c>; below both Classes keys and below every classes root (<c>HKCR</c>,
/// <c>HKU\&lt;sid&gt;_Classes</c>) the containers <c>Installer</c>, <c>WOW6432Node</c>, <c>CLSID</c>, <c>TypeLib</c>,
/// <c>Interface</c>, <c>AppID</c>, <c>WOW6432Node\{CLSID,TypeLib,Interface,AppID}</c>,
/// <c>Installer\{Products,Features,UpgradeCodes,Dependencies,Patches,Components}</c>;
/// every top-level key of HKLM, HKCU and <c>HKU\&lt;sid&gt;</c> (not of <c>_Classes</c> hives: ProgIDs);
/// below <c>SOFTWARE[\WOW6432Node]\Microsoft\Windows\CurrentVersion</c>: <c>Uninstall</c>, <c>Run</c>,
/// <c>RunOnce</c>, <c>App Paths</c>; <c>…\CurrentVersion\Installer</c>, <c>…\Installer\UserData</c>,
/// <c>…\UserData\&lt;anySid&gt;[\Products|\Components]</c>, <c>…\Installer\Managed</c>;
/// <c>SOFTWARE\Microsoft\Installer\{Products,Features,UpgradeCodes}</c>. The software-hive list is applied to HKLM,
/// HKCU and <c>HKU\&lt;sid&gt;</c> alike (stricter where a key only exists in one of them). In HKLM additionally
/// <c>SYSTEM\CurrentControlSet\Services</c> and <c>SYSTEM\ControlSetNNN\Services</c>.
/// Long hive names (<c>HKEY_LOCAL_MACHINE</c> …) are accepted; unknown hives are protected.
/// Comparison is case-insensitive; trailing and duplicate <c>\</c> are ignored.
/// </para>
/// </remarks>
public sealed class ProtectionRules
{
    /// <summary>Container keys below every classes root (R16): the keys themselves, never their subkeys.</summary>
    private static readonly string[] ClassesContainers =
    [
        @"Installer",
        @"WOW6432Node",
        @"CLSID",
        @"TypeLib",
        @"Interface",
        @"AppID",
        @"WOW6432Node\CLSID",
        @"WOW6432Node\TypeLib",
        @"WOW6432Node\Interface",
        @"WOW6432Node\AppID",
        @"Installer\Products",
        @"Installer\Features",
        @"Installer\UpgradeCodes",
        @"Installer\Dependencies",
        @"Installer\Patches",
        @"Installer\Components",
    ];

    /// <summary>Containers below <c>…\Microsoft\Windows\CurrentVersion</c> (native and WOW6432Node).</summary>
    private static readonly string[] CurrentVersionContainers = [@"Uninstall", @"Run", @"RunOnce", @"App Paths"];

    /// <summary>
    /// Protected keys relative to a software hive (HKLM, HKCU, <c>HKU\&lt;sid&gt;</c>). A <c>*</c> segment matches
    /// exactly one arbitrary segment (e.g. a SID). Machine-only keys also apply to user hives, where they normally
    /// do not exist; that only makes the rules stricter.
    /// </summary>
    private static readonly string[] SoftwareKeys =
    [
        @"SOFTWARE",
        @"SOFTWARE\Microsoft",
        @"SOFTWARE\Classes",
        .. ClassesContainers.Select(c => $@"SOFTWARE\Classes\{c}"),
        @"SOFTWARE\WOW6432Node",
        @"SOFTWARE\WOW6432Node\Microsoft",
        @"SOFTWARE\WOW6432Node\Classes",
        .. ClassesContainers.Select(c => $@"SOFTWARE\WOW6432Node\Classes\{c}"),
        .. CurrentVersionContainers.Select(c => $@"SOFTWARE\Microsoft\Windows\CurrentVersion\{c}"),
        .. CurrentVersionContainers.Select(c => $@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\{c}"),
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\*",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\*\Products",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\*\Components",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\Managed",
        @"SOFTWARE\Microsoft\Installer\Products",
        @"SOFTWARE\Microsoft\Installer\Features",
        @"SOFTWARE\Microsoft\Installer\UpgradeCodes",
    ];

    private static readonly string[] MachineKeys = [.. SoftwareKeys, @"SYSTEM\CurrentControlSet\Services"];

    /// <summary>Protected keys relative to a classes root (<c>HKCR</c>, <c>HKU\&lt;sid&gt;_Classes</c>).</summary>
    private static readonly string[] ClassesRootKeys = ClassesContainers;

    /// <summary>
    /// Protected folders relative to EVERY profile root (each child of UsersRoot and the session profile), plus
    /// the profile root itself and every ancestor of these (R18).
    /// </summary>
    private static readonly string[] ProfileFolders =
    [
        @"AppData\Roaming\Microsoft",
        @"AppData\Local\Microsoft",
        @"AppData\Local\Temp",
        @"AppData\Local\Programs",
        @"AppData\Local\Package Cache",
        @"AppData\Local\Packages",
        @"AppData\LocalLow",
    ];

    private readonly string _windows;
    private readonly string _windowsInstaller;
    private readonly string _usersRoot;
    private readonly string _sessionProfile;
    private readonly string[] _roots;

    private readonly IPathResolver _resolver;

    /// <summary>Rules over the live file system (links resolved by <see cref="WindowsPathResolver"/>).</summary>
    /// <exception cref="ArgumentException">A known folder is empty, relative or not a local drive path.</exception>
    public ProtectionRules(IKnownFolders folders) : this(folders, new WindowsPathResolver())
    {
    }

    /// <exception cref="ArgumentException">A known folder is empty, relative or not a local drive path.</exception>
    public ProtectionRules(IKnownFolders folders, IPathResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(resolver);
        _resolver = resolver;

        _windows = Require(folders.Windows, nameof(folders.Windows));
        _windowsInstaller = Path.Join(_windows, "Installer");
        _usersRoot = Require(folders.UsersRoot, nameof(folders.UsersRoot));

        var commonStartMenu = Require(folders.CommonStartMenu, nameof(folders.CommonStartMenu));
        var sessionStartMenu = Require(folders.SessionStartMenu, nameof(folders.SessionStartMenu));
        var sessionLocal = Require(folders.SessionLocalAppData, nameof(folders.SessionLocalAppData));
        var sessionRoaming = Require(folders.SessionRoamingAppData, nameof(folders.SessionRoamingAppData));
        var programFiles = Require(folders.ProgramFiles, nameof(folders.ProgramFiles));
        var programFilesX86 = Require(folders.ProgramFilesX86, nameof(folders.ProgramFilesX86));
        var programData = Require(folders.ProgramData, nameof(folders.ProgramData));
        _sessionProfile = Require(folders.SessionProfile, nameof(folders.SessionProfile));

        _roots =
        [
            _windows,
            Require(folders.System32, nameof(folders.System32)),
            Require(folders.SysWOW64, nameof(folders.SysWOW64)),
            programFiles,
            Path.Join(programFiles, "WindowsApps"),
            Path.Join(programFiles, "InstallShield Installation Information"),
            programFilesX86,
            Path.Join(programFilesX86, "InstallShield Installation Information"),
            programData,
            Path.Join(programData, "Package Cache"),
            Path.Join(programData, "Microsoft"),
            Require(folders.CommonFiles, nameof(folders.CommonFiles)),
            Require(folders.CommonFilesX86, nameof(folders.CommonFilesX86)),
            _usersRoot,
            Require(folders.PublicProfile, nameof(folders.PublicProfile)),
            Require(folders.PublicDesktop, nameof(folders.PublicDesktop)),
            commonStartMenu,
            Path.Join(commonStartMenu, "Programs"),
            Path.Join(commonStartMenu, "Programs", "Startup"),
            _sessionProfile,
            sessionRoaming,
            Path.Join(sessionRoaming, "Microsoft"),
            sessionLocal,
            Path.Join(sessionLocal, "Packages"),
            Path.Join(sessionLocal, "Microsoft"),
            Path.Join(sessionLocal, "Temp"),
            Path.Join(sessionLocal, "Programs"),
            Path.Join(sessionLocal, "Package Cache"),
            Require(folders.SessionLocalLow, nameof(folders.SessionLocalLow)),
            sessionStartMenu,
            Path.Join(sessionStartMenu, "Programs"),
            Path.Join(sessionStartMenu, "Programs", "Startup"),
            Require(folders.SessionDesktop, nameof(folders.SessionDesktop)),
        ];
    }

    /// <summary>
    /// True if the path must never be deleted. The path is (re-)normalized with <see cref="PathNormalizer.Normalize"/>,
    /// so passing a normalized path is recommended but not required.
    /// </summary>
    /// <param name="normalizedPath">File or directory path.</param>
    /// <param name="allowedCachedMsi">
    /// The <c>LocalPackage</c> of the product being removed (spec §7.3). Only this exact file is exempt from the
    /// Windows-subtree rule, and only if it is an <c>.msi</c> directly inside <c>&lt;Windows&gt;\Installer</c>.
    /// </param>
    public bool IsProtectedPath(string normalizedPath, string? allowedCachedMsi = null)
    {
        if (!TryNormalizeLocal(normalizedPath, out var path) || IsProtectedLexically(path, allowedCachedMsi))
            return true;

        // R17: the OS follows junctions/symlinks on open, so the resolved form must be safe as well (fail closed).
        var resolved = _resolver.Resolve(path);
        if (resolved is null || !TryNormalizeLocal(resolved, out var resolvedPath))
            return true;

        return !string.Equals(resolvedPath, path, PathNormalizer.Comparison)
               && IsProtectedLexically(resolvedPath, allowedCachedMsi);
    }

    private bool IsProtectedLexically(string path, string? allowedCachedMsi)
    {
        if (IsDriveRoot(path))
            return true;

        if (IsSameOrUnder(path, _windows))
            return !IsAllowedCachedMsi(path, allowedCachedMsi);

        foreach (var root in _roots)
        {
            if (string.Equals(path, root, PathNormalizer.Comparison) || PathNormalizer.IsUnderNormalized(root, path))
                return true;
        }

        return IsProfileStructure(path);
    }

    /// <summary>
    /// True if the registry key itself must never be deleted (its subkeys may be). Expects a fully qualified path
    /// with hive prefix (<c>HKLM\</c>, <c>HKCU\</c>, <c>HKU\</c>, <c>HKCR\</c>; long names accepted).
    /// </summary>
    public bool IsProtectedRegistryKey(string fullKeyPath)
    {
        if (string.IsNullOrWhiteSpace(fullKeyPath))
            return true;

        var segments = fullKeyPath.Trim().Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length <= 1)
            return true; // empty or a bare hive root (unknown hives included)

        var relative = segments[1..];
        switch (segments[0].ToUpperInvariant())
        {
            case "HKLM" or "HKEY_LOCAL_MACHINE":
                return relative.Length == 1 // HKLM\SOFTWARE, HKLM\SYSTEM, HKLM\SAM, … are hives themselves
                       || IsKeyOrAncestor(relative, MachineKeys)
                       || IsControlSetServices(relative);

            case "HKCU" or "HKEY_CURRENT_USER":
                return relative.Length == 1 // R18: HKCU\Software, HKCU\Environment, HKCU\Console, …
                       || IsKeyOrAncestor(relative, SoftwareKeys);

            case "HKCR" or "HKEY_CLASSES_ROOT":
                return IsKeyOrAncestor(relative, ClassesRootKeys);

            case "HKU" or "HKEY_USERS":
                if (relative.Length == 1)
                    return true; // HKU\<sid>, HKU\<sid>_Classes, HKU\.DEFAULT
                return relative[0].EndsWith("_Classes", StringComparison.OrdinalIgnoreCase)
                    ? IsKeyOrAncestor(relative[1..], ClassesRootKeys) // top level = ProgIDs/extensions: deletable
                    : relative.Length == 2 // R18: HKU\<sid>\<top-level key>
                      || IsKeyOrAncestor(relative[1..], SoftwareKeys);

            default:
                return true; // unknown hive: fail closed
        }
    }

    /// <summary>
    /// True if no value of this key may be deleted (a <see cref="Model.LeftoverKind.RegistryValue"/> finding): the key
    /// is protected by <see cref="IsProtectedRegistryKey"/> — except the value containers <c>Run</c> and <c>RunOnce</c>
    /// below <c>SOFTWARE[\WOW6432Node]\Microsoft\Windows\CurrentVersion</c> of HKLM, HKCU and <c>HKU\&lt;sid&gt;</c>,
    /// whose per-program values are leftovers by spec §7.3 ("Run/RunOnce-Werte") although the keys themselves are
    /// protected.
    /// </summary>
    public bool IsProtectedValueKey(string fullKeyPath) =>
        IsProtectedRegistryKey(fullKeyPath) && !IsRunValueContainer(fullKeyPath);

    private static readonly string[] RunValueContainers =
    [
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce",
    ];

    private static bool IsRunValueContainer(string fullKeyPath)
    {
        var segments = fullKeyPath.Trim().Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
            return false;
        var relative = segments[0].ToUpperInvariant() switch
        {
            "HKLM" or "HKEY_LOCAL_MACHINE" or "HKCU" or "HKEY_CURRENT_USER" => segments[1..],
            "HKU" or "HKEY_USERS" when !segments[1].EndsWith("_Classes", StringComparison.OrdinalIgnoreCase) => segments[2..],
            _ => [],
        };
        return RunValueContainers.Any(c => c.Split('\\').SequenceEqual(relative, StringComparer.OrdinalIgnoreCase));
    }

    private bool IsAllowedCachedMsi(string path, string? allowedCachedMsi)
    {
        if (allowedCachedMsi is null || !TryNormalizeLocal(allowedCachedMsi, out var allowed))
            return false;

        var fileName = Path.GetFileName(allowed);
        return string.Equals(path, allowed, PathNormalizer.Comparison)
               && string.Equals(Path.GetDirectoryName(allowed), _windowsInstaller, PathNormalizer.Comparison)
               && fileName.Length > ".msi".Length
               && fileName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Profile roots (every child of UsersRoot, and the session profile wherever it lies) and, below each,
    /// <see cref="ProfileFolders"/> with their ancestors (<c>AppData</c>, <c>AppData\Local</c>, …).
    /// </summary>
    private bool IsProfileStructure(string path)
    {
        if (PathNormalizer.IsUnderNormalized(path, _usersRoot))
        {
            var parts = path[_usersRoot.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (IsKeyOrAncestor(parts[1..], ProfileFolders))
                return true;
        }

        return PathNormalizer.IsUnderNormalized(path, _sessionProfile)
               && IsKeyOrAncestor(
                   path[_sessionProfile.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries), ProfileFolders);
    }

    private static bool IsSameOrUnder(string path, string parent) =>
        string.Equals(path, parent, PathNormalizer.Comparison) || PathNormalizer.IsUnderNormalized(path, parent);

    /// <summary>
    /// True if <paramref name="relative"/> equals a protected key pattern or is an ancestor of one.
    /// A <c>*</c> pattern segment matches exactly one arbitrary key segment.
    /// </summary>
    private static bool IsKeyOrAncestor(string[] relative, string[] protectedKeys)
    {
        if (relative.Length == 0)
            return true;

        foreach (var pattern in protectedKeys)
        {
            var segments = pattern.Split('\\');
            if (relative.Length > segments.Length)
                continue;

            var match = true;
            for (var i = 0; i < relative.Length && match; i++)
                match = segments[i] == "*" || segments[i].Equals(relative[i], StringComparison.OrdinalIgnoreCase);
            if (match)
                return true;
        }
        return false;
    }

    /// <summary><c>SYSTEM\ControlSetNNN</c> and <c>SYSTEM\ControlSetNNN\Services</c> (the sets behind CurrentControlSet).</summary>
    private static bool IsControlSetServices(string[] relative) =>
        relative.Length is 2 or 3
        && relative[0].Equals("SYSTEM", StringComparison.OrdinalIgnoreCase)
        && relative[1].Length == "ControlSet".Length + 3
        && relative[1].StartsWith("ControlSet", StringComparison.OrdinalIgnoreCase)
        && relative[1][^3..].All(char.IsAsciiDigit)
        && (relative.Length == 2 || relative[2].Equals("Services", StringComparison.OrdinalIgnoreCase));

    private static bool IsDriveRoot(string path) => path.Length == 3;

    /// <summary>Normalizes and accepts only plain local drive paths (<c>X:\…</c>) without streams or wildcards.</summary>
    private static bool TryNormalizeLocal(string? input, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(input))
            return false;

        try
        {
            path = PathNormalizer.Normalize(input);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or SecurityException)
        {
            return false;
        }

        return path.Length >= 3
               && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
               && path.IndexOfAny([':', '*', '?', '"', '<', '>', '|'], 2) < 0;
    }

    private static string Require(string value, string name)
    {
        if (!TryNormalizeLocal(value, out var path))
            throw new ArgumentException($"Known folder {name} is not a valid local path: '{value}'.", "folders");
        if (IsDriveRoot(path))
            throw new ArgumentException($"Known folder {name} must not be a drive root: '{value}'.", "folders");
        return path;
    }
}
