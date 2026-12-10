using System.Security;
using BinBack.Core.Inventory;
using BinBack.Core.Model;
using BinBack.Core.Safety;

namespace BinBack.Core.Scan;

/// <summary>A name used for name-based search; <see cref="Exact"/> = the unchanged DisplayName/Publisher.</summary>
internal sealed record NameCandidate(string Name, bool Exact);

/// <summary>
/// Per-scan data derived from a <see cref="ScanContext"/>: install folder, session-user folders, name candidates and
/// path helpers shared by the finders.
/// </summary>
internal sealed class ScanScope
{
    private readonly (string Variable, string Value)[] _sessionVariables;

    public ScanScope(ScanContext ctx, IKnownFolders folders, ProtectionRules rules)
    {
        Context = ctx;
        Program = ctx.Program;
        Folders = folders;
        UserSid = IsValidKeyName(ctx.User.Sid) ? ctx.User.Sid.Trim() : null;
        IsMicrosoft = Program.Publisher?.TrimStart().StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) == true;

        // Session folders only if the session user's profile is known AND the known folders belong to it.
        ProfileKnown = !string.IsNullOrWhiteSpace(ctx.User.ProfilePath)
                       && TryNormalizeLocal(ctx.User.ProfilePath, out var profile)
                       && TryNormalizeLocal(folders.SessionProfile, out var knownProfile)
                       && string.Equals(profile, knownProfile, PathNormalizer.Comparison);
        _sessionVariables = ProfileKnown
            ?
            [
                ("%USERPROFILE%", folders.SessionProfile),
                ("%APPDATA%", folders.SessionRoamingAppData),
                ("%LOCALAPPDATA%", folders.SessionLocalAppData),
                ("%TEMP%", Path.Join(folders.SessionLocalAppData, "Temp")),
                ("%TMP%", Path.Join(folders.SessionLocalAppData, "Temp")),
            ]
            : [];

        // A protected "install folder" (e.g. System32) must never make anything in it "Sicher". R35: Store package
        // folders (WindowsApps) are shared by all users of the package: no folder-based search for Store apps.
        if (Program.Kind != ProgramKind.Store
            && ctx.Folder is { } folder && TryNormalizeLocal(folder.Path, out var folderPath)
            && !rules.IsProtectedPath(folderPath))
        {
            FolderPath = folderPath;
            FolderReliable = folder.IsReliable;
        }

        // Names and publishers of the other programs: a folder/key with such a name may hold their data.
        var otherNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var other in ctx.OtherPrograms)
        {
            if (other is null)
                continue;
            if (!string.IsNullOrWhiteSpace(other.DisplayName))
            {
                otherNames.Add(other.DisplayName.Trim());
                otherNames.Add(InstallFolderResolver.DisplayNameCore(other.DisplayName));
            }
            if (!string.IsNullOrWhiteSpace(other.Publisher))
            {
                otherNames.Add(other.Publisher.Trim());
                otherNames.Add(InstallFolderResolver.NormalizeCompanyName(other.Publisher));
            }
        }

        // Name candidates shared with another installed program would hit its data as well: not used at all.
        var displayName = Program.DisplayName?.Trim() ?? "";
        Names = Candidates(displayName, InstallFolderResolver.DisplayNameCore(displayName))
            .Where(c => !otherNames.Contains(c.Name))
            .ToList();

        var publisher = Program.Publisher?.Trim() ?? "";
        Publishers = Candidates(publisher, InstallFolderResolver.NormalizeCompanyName(publisher)).ToList();
    }

    public ScanContext Context { get; }

    public InstalledProgram Program { get; }

    public IKnownFolders Folders { get; }

    /// <summary>SID of the session user's hive (<c>HKU\&lt;sid&gt;</c>), or null if unusable.</summary>
    public string? UserSid { get; }

    /// <summary>Publisher starts with "Microsoft": only "Sicher" findings are returned.</summary>
    public bool IsMicrosoft { get; }

    /// <summary>The session user's profile folders may be searched.</summary>
    public bool ProfileKnown { get; }

    /// <summary>Normalized install folder, or null (none, invalid or protected).</summary>
    public string? FolderPath { get; }

    public bool FolderReliable { get; }

    /// <summary>Confidence of a finding in or pointing into the install folder; null without folder.</summary>
    public Confidence? InFolderConfidence =>
        FolderPath is null ? null : FolderReliable ? Confidence.Safe : Confidence.Unsafe;

    /// <summary>DisplayName (exact) and its core without version/architecture (similar), minus names of other programs.</summary>
    public IReadOnlyList<NameCandidate> Names { get; }

    /// <summary>Publisher (exact) and without company suffix (e.g. "Inc."), in this order.</summary>
    public IReadOnlyList<NameCandidate> Publishers { get; }

    /// <summary>
    /// Normalizes a path read from the system: surrounding quotes removed; session-user variables substituted only if
    /// <paramref name="sessionContext"/> (R37: the object belongs to the session user, e.g. <c>HKU\&lt;sid&gt;\…</c>, the
    /// session user's Start menu/Desktop, a task running as the session user) and the profile is known; then only
    /// machine variables expanded. False for remaining user variables, invalid or non-local paths.
    /// </summary>
    public bool TryNormalizePath(string? raw, bool sessionContext, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var text = Substitute(raw.Trim().Trim('"'), sessionContext);
        return !PathNormalizer.ContainsNonMachineVariable(text) && TryNormalizeLocal(text, out path);
    }

    /// <summary>True if the raw path still contains a user-dependent variable after (optional) session substitution.</summary>
    public bool HasUnknownVariable(string raw, bool sessionContext) =>
        PathNormalizer.ContainsNonMachineVariable(Substitute(raw.Trim().Trim('"'), sessionContext));

    public bool IsInFolder(string normalizedPath) =>
        FolderPath is not null && IsSameOrUnder(normalizedPath, FolderPath);

    /// <summary>
    /// Classifies commands (Run values, service images, task actions, COM servers) against the install folder:
    /// null if none points into it or if any command has no checkable executable (R36: cannot be verified);
    /// <see cref="InFolderConfidence"/> if all of them do; "Unsicher" if only some do.
    /// <paramref name="targets"/> = ALL normalized executables of all commands (also those outside the folder); the
    /// scanner drops the finding if any of them is protected, unresolvable or belongs to another program (R36).
    /// </summary>
    public Confidence? ClassifyCommands(IEnumerable<string?> commandLines, bool sessionContext,
        out IReadOnlyList<string> targets)
    {
        var all = new List<string>();
        targets = all;
        int inFolder = 0, total = 0;
        var uncheckable = false;
        foreach (var command in commandLines)
        {
            if (string.IsNullOrWhiteSpace(command))
                continue;
            total++;
            var executables = CommandExecutables(command, sessionContext);
            if (executables.Count == 0)
            {
                uncheckable = true;
                continue;
            }
            all.AddRange(executables);
            if (executables.All(IsInFolder))
                inFolder++;
        }

        if (inFolder == 0 || uncheckable || InFolderConfidence is not { } confidence)
            return null;
        return inFolder == total ? confidence : Confidence.Unsafe;
    }

    /// <summary>
    /// The normalized executable(s) of a command line: a quoted path, otherwise every prefix ending in <c>.exe</c>
    /// (or, without such a prefix, the whole text) that is a valid path. Empty if none is valid.
    /// </summary>
    public IReadOnlyList<string> CommandExecutables(string commandLine, bool sessionContext)
    {
        var text = commandLine.Trim();
        IReadOnlyList<string> candidates = text.StartsWith('"')
            ? RegistryValueParser.ParseCommandExecutable(text) is { } quoted ? [quoted] : []
            : RegistryValueParser.ParseCommandExecutableCandidates(text) is { Count: > 0 } exes ? exes : [text];

        var result = new List<string>();
        foreach (var candidate in candidates)
        {
            if (TryNormalizePath(candidate, sessionContext, out var path))
                result.Add(path);
        }
        return result;
    }

    /// <summary>True if <paramref name="key"/> lies in the session user's hive <c>HKU\&lt;sid&gt;</c> or <c>HKU\&lt;sid&gt;_Classes</c>.</summary>
    public bool IsSessionKey(string key) =>
        UserSid is not null
        && (key.StartsWith($@"HKU\{UserSid}\", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith($@"HKU\{UserSid}_Classes\", StringComparison.OrdinalIgnoreCase));

    private string Substitute(string text, bool sessionContext)
    {
        if (!sessionContext)
            return text;
        foreach (var (variable, value) in _sessionVariables)
            text = text.Replace(variable, value, StringComparison.OrdinalIgnoreCase);
        return text;
    }

    /// <summary>Valid single folder name (no separators, invalid characters, dot names or trailing dot/space).</summary>
    public static bool IsValidFolderName(string? name) =>
        !string.IsNullOrEmpty(name)
        && name == name.Trim()
        && name is not ("." or "..")
        && !name.EndsWith('.')
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    /// <summary>Valid single registry key name.</summary>
    public static bool IsValidKeyName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Contains('\\');

    public static bool IsSameOrUnder(string path, string parent) =>
        string.Equals(path, parent, PathNormalizer.Comparison) || PathNormalizer.IsUnderNormalized(path, parent);

    /// <summary>Normalizes and accepts only plain local drive paths (<c>X:\…</c>) without streams or wildcards.</summary>
    public static bool TryNormalizeLocal(string? input, out string path)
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

    private static IEnumerable<NameCandidate> Candidates(string exact, string similar)
    {
        if (exact.Length > 0)
            yield return new NameCandidate(exact, true);
        if (similar.Length > 0 && !string.Equals(similar, exact, StringComparison.OrdinalIgnoreCase))
            yield return new NameCandidate(similar, false);
    }
}
