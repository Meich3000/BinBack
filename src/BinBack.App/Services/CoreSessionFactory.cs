using System.IO;
using System.IO.Abstractions;
using BinBack.Core.Backup;
using BinBack.Core.Msi;
using BinBack.Core.Platform;
using BinBack.Core.Safety;
using BinBack.Core.Scan;
using BinBack.Core.Uninstall;

namespace BinBack.App.Services;

/// <summary>The Core objects that depend on the session user's folders.</summary>
public sealed record CoreSession(IKnownFolders Folders, InstallFolderResolver Resolver, LeftoverScanner Scanner,
    ForcedRemovalPlanner Planner, LeftoverRemover Remover);

/// <summary>
/// Builds the user-dependent Core objects (known folders → protection rules, install folder resolver, scanner, forced
/// removal planner, remover) over the Windows implementations; cached for the last session user.
/// </summary>
/// <remarks>
/// Known folders need a profile path. If the session user's profile is unknown (<c>ProfilePath == ""</c>), this
/// process's own profile is used only to build the machine folders; the scanner then sees that the profile does not
/// match the session user and searches no session-user folders (<c>ScanScope.ProfileKnown</c>). Construction reads
/// known folders: never on the UI thread.
/// </remarks>
public sealed class CoreSessionFactory(
    IFileSystem fs, IRegistryView registry, IMsiApi msi, IServiceView services, ITaskView tasks, IShortcutReader shortcuts,
    IServiceControl serviceControl, IProcessKiller processes, INativeFileOps files, IPathResolver links,
    IMachineEnvironment machine, BackupService backups, IRestoreTarget ancestors, IProcessRunner processRunner)
{
    private readonly object _gate = new();
    private (string Sid, string Profile)? _key;
    private CoreSession? _session;

    public CoreSession For(SessionUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        lock (_gate)
        {
            var key = (user.Sid, user.ProfilePath);
            if (_session is not null && _key == key)
                return _session;

            var folders = KnownFolders(user);
            var rules = new ProtectionRules(folders, links);
            var scanner = new LeftoverScanner(fs, registry, folders, links, services, tasks, shortcuts, ancestors);
            _session = new CoreSession(
                folders,
                new InstallFolderResolver(fs, folders, links, user.Sid, registry),
                scanner,
                new ForcedRemovalPlanner(msi, scanner, registry, services, serviceControl, processes, rules, links, machine, processRunner),
                new LeftoverRemover(backups, rules, registry, tasks, serviceControl, files, fs));
            _key = key;
            return _session;
        }
    }

    private static WindowsKnownFolders KnownFolders(SessionUser user)
    {
        if (!string.IsNullOrWhiteSpace(user.ProfilePath))
        {
            try
            {
                return new WindowsKnownFolders(user.ProfilePath);
            }
            catch (ArgumentException)
            {
                // invalid profile path: treated as unknown
            }
        }
        return new WindowsKnownFolders(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }
}
