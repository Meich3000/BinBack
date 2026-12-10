using System.IO.Abstractions;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text.RegularExpressions;
using BinBack.Core.Inventory;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Safety;

namespace BinBack.Core.Scan;

/// <summary>
/// The install folder of a program (normalized path). Only a reliable folder may produce "Sicher" file findings;
/// findings in an unreliable folder are at most "Unsicher" (spec §7.3 rules 3 and 4).
/// </summary>
public sealed record InstallFolder(string Path, bool IsReliable);

/// <summary>
/// Determines the install folder of a program (spec §7.3 "Bestimmung des Installationsordners"). Safety-critical:
/// everything inside a reliable folder counts as "Sicher", so every rule fails towards "no folder" or "unreliable".
/// </summary>
/// <remarks>
/// <list type="number">
/// <item><c>InstallLocation</c>, if set and existing on disk. If it lies in an excluded area (see rule 2) or is
///   protected by <see cref="ProtectionRules"/>, the result is <c>null</c> (no fallback).</item>
/// <item>Otherwise the parent folders of the <c>DisplayIcon</c> file and of the <c>UninstallString</c> executable
///   (P1, review 2026-12-10). Both usable and the same folder, or one inside the other → the outer one (normal
///   rule 3). Both usable but disjoint → <c>null</c> (no recursive deletion on contradicting signals). Only one usable
///   → that folder, always unreliable (an icon in a shared folder must never make "Sicher" findings). A source is
///   unusable if the folder — lexically or after link resolution — lies in
///   the Windows directory, <c>ProgramData\Package Cache</c>, <c>InstallShield Installation Information</c> (below
///   either Program Files), any profile's <c>AppData\Local\Temp</c> or <c>AppData\Local\Package Cache</c>,
///   <c>%SystemRoot%\Temp</c> (machine value; R51: never this process's <c>TEMP</c>/<c>TMP</c>, which the user controls
///   under UAC), or if the folder itself is protected (e.g. a Program Files root or a drive root).</item>
/// <item>The folder is unreliable if it lies directly below Program Files, Program Files (x86), ProgramData, either
///   Common Files or the session user's <c>AppData\Local\Programs</c> and is the publisher's folder (R19, see
///   <c>IsVendorFolder</c>), or if any other entry (different <see cref="InstalledProgram.Id"/>, hidden ones included,
///   same-product entries per R20 excepted) has its <c>InstallLocation</c>, <c>DisplayIcon</c> or uninstaller in or
///   below it. Both checks run for the lexical and the link-resolved form of the folder, and other entries' paths
///   are compared in both forms as well; an unresolvable path of another entry counts only if its lexical form is
///   the folder, below or above it (R23).</item>
/// <item>I1: the folder of a <see cref="ProgramScope.User"/> entry (user-controlled) is reliable only if it — lexically
///   and link-resolved — lies inside the session user's profile (<see cref="IKnownFolders.SessionProfile"/>) and the
///   entry comes from the session user's hive; otherwise it is unreliable.</item>
/// </list>
/// Environment variables of the session user (<c>%USERPROFILE%</c>, <c>%APPDATA%</c>, <c>%LOCALAPPDATA%</c>,
/// <c>%TEMP%</c>, <c>%TMP%</c>) are resolved against <see cref="IKnownFolders"/>; others by
/// <see cref="PathNormalizer"/>. R22: only for HKLM entries and entries of the session user's hive; in another
/// user's entry a path containing <c>%</c> is absent for the examined program; for other entries (R23) the profile
/// variables are substituted with that user's profile root from the ProfileList (if an <see cref="IRegistryView"/>
/// is given), otherwise such a path is a rule 3(c) hit only for folders below UsersRoot. Invalid paths count as absent; <see cref="Resolve"/> never throws for them.
/// </remarks>
public sealed partial class InstallFolderResolver
{
    /// <summary>Company suffixes removed (as whole words, repeatedly) before comparing publisher and folder name.</summary>
    private static readonly string[] PublisherSuffixes =
        ["Inc.", "Inc", "GmbH", "LLC", "Corporation", "Corp.", "Ltd.", "Ltd", "Co.", "AG", "S.A."];

    private readonly IFileSystem _fs;
    private readonly IPathResolver _links;
    private readonly ProtectionRules _rules;
    private readonly string _usersRoot;
    private readonly string _sessionProfile;
    private readonly string[] _scanRoots;
    private readonly string[] _vendorParents;
    private readonly string[] _excludedTrees;
    private readonly (string Variable, string Value)[] _sessionVariables;
    private readonly string? _sessionUserSid;
    private readonly IRegistryView? _registry;

    private const string ProfileListKey = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

    /// <summary>
    /// Link resolutions of other entries' paths, cached per <c>allEntries</c> instance to bound the number of
    /// file-system calls (null value = resolution failed).
    /// </summary>
    private readonly ConditionalWeakTable<IReadOnlyList<InstalledProgram>, Dictionary<string, string?>> _resolved = new();

    /// <summary>Profile roots of other users by SID (null value = not derivable), from the ProfileList.</summary>
    private readonly Dictionary<string, string?> _profiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Resolver over the live file system (links resolved by <see cref="WindowsPathResolver"/>).</summary>
    /// <param name="fs">File system.</param>
    /// <param name="kf">Known folders; the session folders belong to <paramref name="sessionUserSid"/>.</param>
    /// <param name="sessionUserSid">SID of the session user; user entries of other hives (or all user entries when
    /// null) never get session-user variable expansion (R22).</param>
    /// <param name="registry">Optional: used to read other users' profile roots from the ProfileList (R23).</param>
    /// <exception cref="ArgumentException">A known folder is empty, relative or not a local drive path.</exception>
    public InstallFolderResolver(
        IFileSystem fs, IKnownFolders kf, string? sessionUserSid = null, IRegistryView? registry = null)
        : this(fs, kf, new WindowsPathResolver(), sessionUserSid, registry)
    {
    }

    /// <exception cref="ArgumentException">A known folder is empty, relative or not a local drive path.</exception>
    public InstallFolderResolver(
        IFileSystem fs, IKnownFolders kf, IPathResolver links, string? sessionUserSid = null,
        IRegistryView? registry = null)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(kf);
        ArgumentNullException.ThrowIfNull(links);
        _fs = fs;
        _links = links;
        _registry = registry;
        _sessionUserSid = string.IsNullOrWhiteSpace(sessionUserSid) ? null : sessionUserSid.Trim();
        _rules = new ProtectionRules(kf, links); // validates every known folder

        var programFiles = PathNormalizer.Normalize(kf.ProgramFiles);
        var programFilesX86 = PathNormalizer.Normalize(kf.ProgramFilesX86);
        var programData = PathNormalizer.Normalize(kf.ProgramData);
        var sessionLocal = PathNormalizer.Normalize(kf.SessionLocalAppData);
        _usersRoot = PathNormalizer.Normalize(kf.UsersRoot);

        _sessionProfile = PathNormalizer.Normalize(kf.SessionProfile);
        _sessionVariables =
        [
            ("%USERPROFILE%", _sessionProfile),
            ("%APPDATA%", PathNormalizer.Normalize(kf.SessionRoamingAppData)),
            ("%LOCALAPPDATA%", sessionLocal),
            ("%TEMP%", Path.Join(sessionLocal, "Temp")),
            ("%TMP%", Path.Join(sessionLocal, "Temp")),
        ];

        _scanRoots = [programFiles, programFilesX86, programData];
        _vendorParents =
        [
            .. _scanRoots,
            PathNormalizer.Normalize(kf.CommonFiles),
            PathNormalizer.Normalize(kf.CommonFilesX86),
            Path.Join(sessionLocal, "Programs"),
        ];

        List<string> excluded =
        [
            PathNormalizer.Normalize(kf.Windows),
            Path.Join(programData, "Package Cache"),
            Path.Join(programFiles, "InstallShield Installation Information"),
            Path.Join(programFilesX86, "InstallShield Installation Information"),
            Path.Join(sessionLocal, "Temp"),
            Path.Join(sessionLocal, "Package Cache"),
        ];
        if (TryNormalizeLocal(@"%SystemRoot%\Temp", out var systemTemp)) // machine source (R49/R51)
            excluded.Add(systemTemp);
        _excludedTrees = [.. excluded];
    }

    /// <summary>
    /// The install folder of <paramref name="p"/>, or <c>null</c> if none can be determined safely.
    /// </summary>
    /// <param name="p">The program being examined.</param>
    /// <param name="allEntries">All registered entries (hidden and system components included); <paramref name="p"/>
    /// itself may be part of it and is skipped by <see cref="InstalledProgram.Id"/>.</param>
    public InstallFolder? Resolve(InstalledProgram p, IReadOnlyList<InstalledProgram> allEntries)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(allEntries);

        // Rule 1: InstallLocation, if set and existing.
        if (TryNormalizeEntryPath(p, Unquote(p.InstallLocation), out var location)
            && _fs.Directory.Exists(location))
        {
            return TryGetUsable(location, out var resolvedLocation)
                ? Classify(location, resolvedLocation, p, allEntries)
                : null;
        }

        // Rule 2 (P1): derived from the folders of DisplayIcon and of the uninstaller, which must agree.
        var icon = UsableParentFolder(p, RegistryValueParser.ParseIconPath(p.DisplayIcon));
        var uninstaller = UsableParentFolder(p, RegistryValueParser.ParseCommandExecutable(p.UninstallString));
        if (icon is null || uninstaller is null)
        {
            // one signal alone (e.g. an icon in a shared folder) never makes "Sicher" findings
            return (icon ?? uninstaller) is { } single
                   && Classify(single.Folder, single.Resolved, p, allEntries) is { } folder
                ? folder with { IsReliable = false }
                : null;
        }
        switch (icon, uninstaller)
        {
            case ({ } a, { } b) when IsSameOrUnder(a.Folder, b.Folder):
                return Classify(b.Folder, b.Resolved, p, allEntries);
            case ({ } a, { } b) when IsSameOrUnder(b.Folder, a.Folder):
                return Classify(a.Folder, a.Resolved, p, allEntries);
            default:
                return null; // contradicting signals: no folder, so nothing is offered for recursive deletion
        }
    }

    /// <summary>Rule 2: the parent folder of a file named by the entry, if it is usable (lexical and resolved form).</summary>
    private (string Folder, string Resolved)? UsableParentFolder(InstalledProgram p, string? file)
    {
        if (!TryNormalizeEntryPath(p, file, out var path) || Path.GetDirectoryName(path) is not { } folder)
            return null;
        return TryGetUsable(folder, out var resolved) ? (folder, resolved) : null;
    }

    /// <summary>
    /// Rule 3: reliability of an already usable folder, checked for its lexical AND its link-resolved form;
    /// a scan root itself yields <c>null</c>.
    /// </summary>
    private InstallFolder? Classify(
        string folder, string resolvedFolder, InstalledProgram p, IReadOnlyList<InstalledProgram> allEntries)
    {
        string[] forms = string.Equals(folder, resolvedFolder, PathNormalizer.Comparison)
            ? [folder]
            : [folder, resolvedFolder];

        if (forms.Any(f => _scanRoots.Any(root => string.Equals(f, root, PathNormalizer.Comparison))))
            return null;

        var reliable = !forms.Any(f => IsVendorFolder(f, p)) && !ContainsOtherEntry(forms, p, allEntries)
                       && (p.Scope != ProgramScope.User || IsInSessionProfile(forms, p));
        return new InstallFolder(folder, reliable);
    }

    /// <summary>
    /// I1: a per-user entry is user-controlled, so its folder counts as reliable only if the entry comes from the
    /// session user's hive and every form (lexical and link-resolved) lies strictly inside the session user's profile
    /// (from <see cref="IKnownFolders.SessionProfile"/>, never this process's environment). A machine folder such as
    /// <c>C:\Program Files\X</c> named by an HKCU entry stays unreliable: at most "Unsicher" findings and never a
    /// source for stopping processes or services.
    /// </summary>
    private bool IsInSessionProfile(string[] forms, InstalledProgram p) =>
        IsSessionScoped(p) && forms.All(f => PathNormalizer.IsUnderNormalized(f, _sessionProfile));

    /// <summary>
    /// False if the folder lies in an excluded area (lexically or after link resolution), cannot be resolved,
    /// or is protected. On success <paramref name="resolvedFolder"/> is the normalized link-resolved form.
    /// </summary>
    private bool TryGetUsable(string folder, out string resolvedFolder)
    {
        resolvedFolder = "";
        if (IsExcluded(folder))
            return false;

        var resolved = ResolveLink(folder);
        if (resolved is null || IsExcluded(resolved) || _rules.IsProtectedPath(folder))
            return false;

        resolvedFolder = resolved;
        return true;
    }

    /// <summary>Normalized link-resolved form of a normalized path; null if resolution fails or is not local.</summary>
    private string? ResolveLink(string path)
    {
        string? resolved;
        try
        {
            resolved = _links.Resolve(path);
        }
        catch (Exception ex) when (IsPathException(ex))
        {
            return null;
        }

        return TryNormalizeLocal(resolved, out var normalized) ? normalized : null;
    }

    private bool IsExcluded(string path)
    {
        if (_excludedTrees.Any(tree => IsSameOrUnder(path, tree)))
            return true;

        // Temp and per-user bundle caches of every profile, not only the session user's.
        if (!PathNormalizer.IsUnderNormalized(path, _usersRoot))
            return false;

        var parts = path[_usersRoot.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 4
               && parts[1].Equals("AppData", PathNormalizer.Comparison)
               && parts[2].Equals("Local", PathNormalizer.Comparison)
               && (parts[3].Equals("Temp", PathNormalizer.Comparison)
                   || parts[3].Equals("Package Cache", PathNormalizer.Comparison));
    }

    /// <summary>
    /// R19: the folder lies at depth 1 below a vendor parent and IS the publisher's folder. With F = normalized folder
    /// name, P = normalized publisher, D = DisplayName: F equals P → publisher folder; F is a proper prefix of P at a
    /// word boundary (F "Dell", P "Dell Technologies") → publisher folder, unless (R21) the core of D equals F
    /// (F "Notepad++", P "Notepad++ Team", D "Notepad++ (64-bit x64)") → product folder.
    /// P a prefix of F (F "Mozilla Firefox", P "Mozilla") or no relation → no publisher folder.
    /// </summary>
    private bool IsVendorFolder(string folder, InstalledProgram p)
    {
        var parent = Path.GetDirectoryName(folder);
        if (parent is null || !_vendorParents.Any(v => string.Equals(parent, v, PathNormalizer.Comparison)))
            return false;

        var name = NormalizeCompanyName(Path.GetFileName(folder));
        var vendor = NormalizeCompanyName(p.Publisher);
        if (name.Length == 0 || vendor.Length == 0)
            return false;

        if (string.Equals(name, vendor, StringComparison.OrdinalIgnoreCase))
            return true;

        // R21: a product folder only if the DisplayName reduced to its core is exactly the folder name.
        return StartsWithWord(vendor, name)
               && !string.Equals(DisplayNameCore(p.DisplayName), name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// R21: the DisplayName without trailing parenthesized groups and without trailing version tokens
    /// (<c>1.2.3</c>, <c>v2…</c>), architecture tokens (<c>x64</c>, <c>x86</c>, <c>amd64</c>, <c>arm64</c>,
    /// <c>64-bit</c>, <c>32-bit</c>, <c>64bit</c>, <c>32bit</c>) and separators (<c>-</c>, <c>–</c>, <c>,</c>),
    /// trimmed. "Notepad++ (64-bit x64)" → "Notepad++", "Foo 2.3.1 x64" → "Foo".
    /// </summary>
    internal static string DisplayNameCore(string? displayName)
    {
        var text = displayName?.Trim() ?? "";
        while (true)
        {
            var before = text;

            if (text.EndsWith(')'))
            {
                var open = MatchingOpenParenthesis(text);
                if (open >= 0)
                    text = text[..open];
            }
            else
            {
                var start = text.LastIndexOfAny([' ', '\t']) + 1;
                if (IsTrailingNoiseToken(text[start..]))
                    text = text[..start];
            }

            text = text.TrimEnd().TrimEnd(',', '-', '–').TrimEnd();
            if (text.Length == before.Length)
                return text;
        }
    }

    /// <summary>Index of the '(' matching the final ')' of <paramref name="text"/>, or -1 if unbalanced.</summary>
    private static int MatchingOpenParenthesis(string text)
    {
        var depth = 0;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            if (text[i] == ')')
                depth++;
            else if (text[i] == '(' && --depth == 0)
                return i;
        }
        return -1;
    }

    private static bool IsTrailingNoiseToken(string token) =>
        token.Length > 0 && (VersionToken().IsMatch(token) || ArchitectureToken().IsMatch(token));

    [GeneratedRegex(@"^(\d+(\.\d+)*|[vV]\d[\w.\-]*)$")]
    private static partial Regex VersionToken();

    [GeneratedRegex(@"^(x64|x86|amd64|arm64|64-bit|32-bit|64bit|32bit)$", RegexOptions.IgnoreCase)]
    private static partial Regex ArchitectureToken();

    /// <summary>
    /// True if <paramref name="text"/> starts with <paramref name="word"/> (case-insensitive) followed by its end or
    /// a character that is not a letter or digit.
    /// </summary>
    private static bool StartsWithWord(string text, string word) =>
        text.StartsWith(word, StringComparison.OrdinalIgnoreCase)
        && (text.Length == word.Length || !char.IsLetterOrDigit(text[word.Length]));

    /// <summary>
    /// Rule 3(c): true if another entry has its install location, icon or uninstaller in or below the folder.
    /// Entries of the same product are ignored (R20): bundle ↔ chained MSI (ProductCode in the other's
    /// <see cref="InstalledProgram.ChainedProductCodes"/>) and duplicate registrations (same DisplayName and same
    /// normalized InstallLocation, both set).
    /// </summary>
    /// <remarks>
    /// Each path of the other entry is compared in its lexical and its link-resolved form against every form of the
    /// folder. R23: a path whose link resolution fails (or leaves the local drives) is a hit if its lexical form is the
    /// folder, below or above it; a user-profile variable of another user that cannot be substituted is a hit if the
    /// folder lies below UsersRoot.
    /// </remarks>
    private bool ContainsOtherEntry(string[] folderForms, InstalledProgram p, IReadOnlyList<InstalledProgram> allEntries)
    {
        var cache = _resolved.GetValue(allEntries, _ => new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));

        foreach (var other in allEntries)
        {
            if (other is null || string.Equals(other.Id, p.Id, StringComparison.OrdinalIgnoreCase)
                || IsChained(p, other) || IsDuplicateRegistration(p, other))
                continue;

            string?[] paths =
            [
                Unquote(other.InstallLocation),
                RegistryValueParser.ParseIconPath(other.DisplayIcon),
                RegistryValueParser.ParseCommandExecutable(other.UninstallString),
                RegistryValueParser.ParseCommandExecutable(other.QuietUninstallString),
            ];
            foreach (var raw in paths)
            {
                switch (NormalizeOtherEntryPath(other, raw, out var path))
                {
                    case OtherPath.Absent:
                        continue;

                    case OtherPath.UnknownUserProfile:
                        // R23: a user-profile variable can only point into a profile.
                        if (folderForms.Any(f => PathNormalizer.IsUnderNormalized(f, _usersRoot)))
                            return true;
                        continue;
                }

                var resolved = ResolveLinkCached(cache, path);
                var hit = resolved is null
                    // R23: unresolvable → its lexical form counts if it is the folder, below or above it.
                    ? folderForms.Any(f => IsSameOrUnder(path, f) || IsSameOrUnder(f, path))
                    : folderForms.Any(f => IsSameOrUnder(path, f) || IsSameOrUnder(resolved, f));
                if (hit)
                    return true;
            }
        }
        return false;
    }

    private string? ResolveLinkCached(Dictionary<string, string?> cache, string path)
    {
        lock (cache)
        {
            if (!cache.TryGetValue(path, out var resolved))
                cache[path] = resolved = ResolveLink(path);
            return resolved;
        }
    }

    /// <summary>R20(i): bundle ↔ chained MSI — one entry's ProductCode is listed in the other's chain.</summary>
    private static bool IsChained(InstalledProgram p, InstalledProgram other) =>
        ChainContains(p.ChainedProductCodes, other.ProductCode) || ChainContains(other.ChainedProductCodes, p.ProductCode);

    private static bool ChainContains(IReadOnlyList<string>? chain, string? productCode) =>
        !string.IsNullOrWhiteSpace(productCode) && chain is not null
        && chain.Any(c => string.Equals(c?.Trim(), productCode.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// R20(ii): the same product registered twice — same DisplayName (case-insensitive) and the same normalized
    /// InstallLocation; both InstallLocations must be set and valid.
    /// </summary>
    private bool IsDuplicateRegistration(InstalledProgram p, InstalledProgram other) =>
        string.Equals(p.DisplayName?.Trim(), other.DisplayName?.Trim(), StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(p.DisplayName)
        && TryNormalizeEntryPath(p, Unquote(p.InstallLocation), out var own)
        && TryNormalizeEntryPath(other, Unquote(other.InstallLocation), out var theirs)
        && string.Equals(own, theirs, PathNormalizer.Comparison);

    /// <summary>
    /// Trims the name and removes, repeatedly, trailing commas/whitespace, whole-word company suffixes
    /// (<see cref="PublisherSuffixes"/>, preceded by whitespace or a comma) and trailing punctuation.
    /// "Dell, Inc." and "Contoso Co., Ltd." become "Dell" and "Contoso".
    /// </summary>
    internal static string NormalizeCompanyName(string? name)
    {
        var text = name?.Trim() ?? "";
        while (true)
        {
            text = text.TrimEnd().TrimEnd(',').TrimEnd();

            var suffix = PublisherSuffixes.FirstOrDefault(s =>
                text.Length > s.Length
                && text.EndsWith(s, StringComparison.OrdinalIgnoreCase)
                && (char.IsWhiteSpace(text[^(s.Length + 1)]) || text[^(s.Length + 1)] == ','));
            if (suffix is not null)
            {
                text = text[..^suffix.Length];
                continue;
            }

            var trimmed = text.TrimEnd();
            while (trimmed.Length > 0 && char.IsPunctuation(trimmed[^1]))
                trimmed = trimmed[..^1].TrimEnd();
            if (trimmed.Length == text.Length)
                return text;
            text = trimmed;
        }
    }

    /// <summary>
    /// R22: <see cref="TryNormalizeLocal"/> for a path read from <paramref name="entry"/>. Session-user variables may
    /// only be expanded for HKLM entries and entries of the session user's hive; a path containing <c>%</c> in an
    /// entry of another user's hive is treated as absent. Used for the examined program and the duplicate check;
    /// other entries' paths for rule 3(c) go through <see cref="NormalizeOtherEntryPath"/> (R23).
    /// </summary>
    private bool TryNormalizeEntryPath(InstalledProgram entry, string? raw, out string path)
    {
        if (raw is not null && raw.Contains('%') && !IsSessionScoped(entry))
        {
            path = "";
            return false;
        }
        return TryNormalizeLocal(raw, out path);
    }

    /// <summary>HKLM entries and user entries from <c>HKU\&lt;session SID&gt;\…</c>.</summary>
    private bool IsSessionScoped(InstalledProgram entry) =>
        entry.Scope == ProgramScope.Machine
        || (_sessionUserSid is not null
            && string.Equals(HiveSid(entry), _sessionUserSid, StringComparison.OrdinalIgnoreCase));

    /// <summary>SID of the <c>HKU\&lt;sid&gt;\…</c> hive the entry was read from, or null.</summary>
    private static string? HiveSid(InstalledProgram entry)
    {
        var segments = (entry.RegistryKeyPath ?? "").Trim().Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2
               && (segments[0].Equals("HKU", StringComparison.OrdinalIgnoreCase)
                   || segments[0].Equals("HKEY_USERS", StringComparison.OrdinalIgnoreCase))
            ? segments[1]
            : null;
    }

    private enum OtherPath { Absent, Normalized, UnknownUserProfile }

    /// <summary>
    /// Normalizes a path of ANOTHER entry for rule 3(c). Session-scoped entries: like <see cref="TryNormalizeLocal"/>.
    /// Entries of another user's hive (R23): <c>%USERPROFILE%</c>, <c>%APPDATA%</c>, <c>%LOCALAPPDATA%</c> are
    /// substituted with that user's profile root from the ProfileList; if a non-machine variable remains (profile not
    /// derivable, or e.g. <c>%TEMP%</c>), the result is <see cref="OtherPath.UnknownUserProfile"/>.
    /// </summary>
    private OtherPath NormalizeOtherEntryPath(InstalledProgram other, string? raw, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(raw))
            return OtherPath.Absent;

        var text = raw;
        if (!IsSessionScoped(other) && text.Contains('%'))
        {
            var profile = ForeignProfile(other);
            if (profile is not null)
            {
                text = text
                    .Replace("%USERPROFILE%", profile, StringComparison.OrdinalIgnoreCase)
                    .Replace("%APPDATA%", Path.Join(profile, "AppData", "Roaming"), StringComparison.OrdinalIgnoreCase)
                    .Replace("%LOCALAPPDATA%", Path.Join(profile, "AppData", "Local"), StringComparison.OrdinalIgnoreCase);
            }

            if (PathNormalizer.ContainsNonMachineVariable(text))
                return OtherPath.UnknownUserProfile;
        }

        return TryNormalizeLocal(text, out path) ? OtherPath.Normalized : OtherPath.Absent;
    }

    /// <summary>
    /// Profile root of the user whose hive the entry came from, read from
    /// <c>ProfileList\&lt;SID&gt;\ProfileImagePath</c>; null if no registry was given or it cannot be read.
    /// </summary>
    private string? ForeignProfile(InstalledProgram entry)
    {
        var sid = HiveSid(entry);
        if (_registry is null || sid is null)
            return null;

        lock (_profiles)
        {
            if (_profiles.TryGetValue(sid, out var cached))
                return cached;

            string? profile = null;
            try
            {
                var key = $@"{ProfileListKey}\{sid}";
                if (_registry.CanRead(key, RegArch.X64)
                    && _registry.GetValues(key, RegArch.X64).TryGetValue("ProfileImagePath", out var value)
                    && value is string text // REG_EXPAND_SZ, e.g. %SystemDrive%\Users\x: machine variables only
                    && !PathNormalizer.ContainsNonMachineVariable(text)
                    && TryNormalizeLocal(text, out var normalized))
                {
                    profile = normalized;
                }
            }
            catch (Exception ex) when (IsPathException(ex))
            {
                profile = null;
            }

            _profiles[sid] = profile;
            return profile;
        }
    }

    /// <summary>
    /// Expands session-user variables, normalizes, and accepts only plain local drive paths (<c>X:\…</c>).
    /// Callers reading paths from an entry use <see cref="TryNormalizeEntryPath"/> instead (R22).
    /// </summary>
    private bool TryNormalizeLocal(string? raw, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var text = raw.Trim();
        foreach (var (variable, value) in _sessionVariables)
            text = text.Replace(variable, value, StringComparison.OrdinalIgnoreCase);

        try
        {
            path = PathNormalizer.Normalize(text);
        }
        catch (Exception ex) when (IsPathException(ex))
        {
            return false;
        }

        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';
    }

    private static string? Unquote(string? value) => value?.Trim().Trim('"');


    private static bool IsSameOrUnder(string path, string parent) =>
        string.Equals(path, parent, PathNormalizer.Comparison) || PathNormalizer.IsUnderNormalized(path, parent);

    private static bool IsPathException(Exception ex) =>
        ex is ArgumentException or IOException or NotSupportedException or SecurityException
            or UnauthorizedAccessException;
}
