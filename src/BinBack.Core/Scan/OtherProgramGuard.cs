using System.Security;
using BinBack.Core.Inventory;
using BinBack.Core.Safety;

namespace BinBack.Core.Scan;

/// <summary>
/// Spec §7.3 "Alles, was im InstallLocation eines anderen noch installierten Programms liegt oder auf dessen Dateien
/// zeigt": rejects findings related to the folders of <see cref="ScanContext.OtherPrograms"/>.
/// </summary>
/// <remarks>
/// Folders of another program: its <c>InstallLocation</c> and the folders of its <c>DisplayIcon</c>,
/// <c>UninstallString</c> and <c>QuietUninstallString</c> files (drive roots ignored: they say nothing about the
/// program's files). Each is taken lexically and link-resolved (unresolvable: lexical only).
/// <list type="bullet">
/// <item>A file-system finding conflicts if any of its forms (lexical, link-resolved) is the same as, below or above
///   (an ancestor of) such a folder. A finding whose link resolution fails always conflicts (fail-closed).</item>
/// <item>A pointer finding conflicts if its target (lexical or link-resolved) is the same as or below such a folder,
///   or cannot be resolved.</item>
/// <item>User variables are substituted with the session user's folders only for entries of the session user's hive
///   (<c>HKU\&lt;sid&gt;\…</c>, R37). If a path of another program still contains a user variable (HKLM entry, profile
///   unknown, or a variable other than the session ones), every finding below UsersRoot conflicts.</item>
/// </list>
/// </remarks>
internal sealed class OtherProgramGuard
{
    private readonly IPathResolver _links;
    private readonly List<string> _folders = [];
    private readonly string? _usersRoot;
    private readonly bool _unknownUserPaths;
    private readonly Dictionary<string, string?> _resolved = new(StringComparer.OrdinalIgnoreCase);

    public OtherProgramGuard(ScanScope scope, IPathResolver links)
    {
        _links = links;
        _usersRoot = ScanScope.TryNormalizeLocal(scope.Folders.UsersRoot, out var usersRoot) ? usersRoot : null;

        foreach (var other in scope.Context.OtherPrograms)
        {
            if (other is null)
                continue;

            var raw = new (string? Path, bool IsFile)[]
            {
                (other.InstallLocation?.Trim().Trim('"'), false),
                (RegistryValueParser.ParseIconPath(other.DisplayIcon), true),
                (RegistryValueParser.ParseCommandExecutable(other.UninstallString), true),
                (RegistryValueParser.ParseCommandExecutable(other.QuietUninstallString), true),
            };
            var session = scope.IsSessionKey(other.RegistryKeyPath ?? "");
            foreach (var (path, isFile) in raw)
            {
                if (string.IsNullOrWhiteSpace(path))
                    continue;
                if (scope.HasUnknownVariable(path, session))
                {
                    _unknownUserPaths = true;
                    continue;
                }
                if (!scope.TryNormalizePath(path, session, out var normalized))
                    continue;

                var folder = isFile ? Path.GetDirectoryName(normalized) : normalized;
                if (folder is null || folder.Length <= 3)
                    continue; // drive root

                _folders.Add(folder);
                if (Resolve(folder) is { } resolved && !string.Equals(resolved, folder, PathNormalizer.Comparison))
                    _folders.Add(resolved);
            }
        }
    }

    /// <summary>True if the file-system finding at <paramref name="path"/> touches another program's folder.</summary>
    public bool ConflictsWithPath(string path) =>
        Forms(path) is not { } forms
        || forms.Any(f => IsUnderUnknownProfile(f)
                          || _folders.Any(o => ScanScope.IsSameOrUnder(f, o) || ScanScope.IsSameOrUnder(o, f)));

    /// <summary>True if a finding pointing to <paramref name="target"/> points into another program's folder.</summary>
    public bool ConflictsWithTarget(string target) =>
        Forms(target) is not { } forms
        || forms.Any(f => IsUnderUnknownProfile(f) || _folders.Any(o => ScanScope.IsSameOrUnder(f, o)));

    private bool IsUnderUnknownProfile(string path) =>
        _unknownUserPaths && _usersRoot is not null && PathNormalizer.IsUnderNormalized(path, _usersRoot);

    /// <summary>Lexical and link-resolved form; null if resolution fails (fail-closed).</summary>
    private string[]? Forms(string path)
    {
        if (!ScanScope.TryNormalizeLocal(path, out var lexical) || Resolve(lexical) is not { } resolved)
            return null;
        return string.Equals(lexical, resolved, PathNormalizer.Comparison) ? [lexical] : [lexical, resolved];
    }

    private string? Resolve(string normalized)
    {
        if (_resolved.TryGetValue(normalized, out var cached))
            return cached;

        string? result;
        try
        {
            result = ScanScope.TryNormalizeLocal(_links.Resolve(normalized), out var resolved) ? resolved : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or SecurityException
                                       or UnauthorizedAccessException or NotSupportedException)
        {
            result = null;
        }
        _resolved[normalized] = result;
        return result;
    }
}
