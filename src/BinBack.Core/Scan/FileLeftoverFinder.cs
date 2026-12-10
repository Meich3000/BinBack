using System.IO.Abstractions;
using BinBack.Core.Model;

namespace BinBack.Core.Scan;

/// <summary>
/// Raw file-system findings (spec §7.3 "Suchorte – Dateisystem"): the install folder, folders named after the program
/// (and publisher containers) in Program Files, Program Files (x86), ProgramData and the session user's AppData,
/// the Store package folder and the cached MSI. Filtering (protection, other programs, Microsoft rule) is done by
/// <see cref="LeftoverScanner"/>.
/// </summary>
/// <remarks>
/// Name-based matches: <c>&lt;root&gt;\&lt;Name&gt;</c> and <c>&lt;root&gt;\&lt;Publisher&gt;\&lt;Name&gt;</c>, directories only.
/// The exact DisplayName yields "Wahrscheinlich" in ProgramData and AppData (spec), but only "Unsicher" in Program
/// Files / Program Files (x86) (R34: without a reliable install folder no preselected Program Files folder, e.g. a
/// sibling product may live below it); the DisplayName without version/architecture suffix is always only
/// "Unsicher" (Namensähnlichkeit). Every <c>&lt;root&gt;\&lt;Publisher&gt;</c> becomes a container candidate (R9).
/// Store apps are only searched in <c>Packages\&lt;PackageFamilyName&gt;</c> (they are sandboxed).
/// The session user's folders are skipped if the profile is unknown.
/// </remarks>
internal sealed class FileLeftoverFinder(IFileSystem fs)
{
    public void Find(ScanScope scope, FindingCollector collector)
    {
        FindingCollector.Try(() => FindInstallFolder(scope, collector));
        FindingCollector.Try(() => FindCachedMsi(scope, collector));

        if (scope.Program.Kind == ProgramKind.Store)
        {
            FindingCollector.Try(() => FindStorePackage(scope, collector));
            return;
        }

        var kf = scope.Folders;
        foreach (var root in new[] { kf.ProgramFiles, kf.ProgramFilesX86 })
        {
            FindingCollector.Try(() =>
                FindByName(scope, collector, root, Confidence.Unsafe, ScanReasonKeys.ProgramFilesName));
        }
        FindingCollector.Try(() =>
            FindByName(scope, collector, kf.ProgramData, Confidence.Likely, ScanReasonKeys.ExactNameFolder));

        if (!scope.ProfileKnown)
            return;
        foreach (var root in new[] { kf.SessionRoamingAppData, kf.SessionLocalAppData, kf.SessionLocalLow })
            FindingCollector.Try(() =>
                FindByName(scope, collector, root, Confidence.Likely, ScanReasonKeys.AppDataExactName));
    }

    private void FindInstallFolder(ScanScope scope, FindingCollector collector)
    {
        if (scope.FolderPath is not { } folder || !fs.Directory.Exists(folder))
            return;

        if (scope.FolderReliable)
            collector.Add(new Leftover(LeftoverKind.Directory, folder, null, Confidence.Safe, ScanReasonKeys.InInstallFolder));
        else
            collector.AddContainer(false, folder, ScanReasonKeys.InstallFolderUnreliable); // only if empty afterwards
    }

    private void FindCachedMsi(ScanScope scope, FindingCollector collector)
    {
        if (ScanScope.TryNormalizeLocal(scope.Context.CachedMsiPath, out var path) && fs.File.Exists(path))
            collector.Add(new Leftover(LeftoverKind.CachedMsi, path, null, Confidence.Safe, ScanReasonKeys.CachedMsi));
    }

    private void FindStorePackage(ScanScope scope, FindingCollector collector)
    {
        var family = scope.Program.PackageFamilyName?.Trim();
        if (!scope.ProfileKnown || !ScanScope.IsValidFolderName(family))
            return;

        if (ScanScope.TryNormalizeLocal(Path.Join(scope.Folders.SessionLocalAppData, "Packages", family), out var path)
            && fs.Directory.Exists(path))
        {
            collector.Add(new Leftover(LeftoverKind.Directory, path, null, Confidence.Safe,
                ScanReasonKeys.StorePackageFolder));
        }
    }

    private void FindByName(
        ScanScope scope, FindingCollector collector, string root, Confidence exactConfidence, string exactReason)
    {
        foreach (var name in scope.Names.Where(n => ScanScope.IsValidFolderName(n.Name)))
        {
            AddDirectoryIfExists(collector, Path.Join(root, name.Name), name.Exact, exactConfidence, exactReason);

            foreach (var publisher in scope.Publishers.Where(p => ScanScope.IsValidFolderName(p.Name)))
            {
                var container = Path.Join(root, publisher.Name);
                AddDirectoryIfExists(collector, Path.Join(container, name.Name), name.Exact, exactConfidence,
                    exactReason);
                if (ScanScope.TryNormalizeLocal(container, out var normalized))
                    collector.AddContainer(false, normalized, ScanReasonKeys.PublisherOnly);
            }
        }
    }

    private void AddDirectoryIfExists(
        FindingCollector collector, string path, bool exactName, Confidence exactConfidence, string exactReason)
    {
        if (!ScanScope.TryNormalizeLocal(path, out var normalized) || !fs.Directory.Exists(normalized))
            return;

        collector.Add(exactName
            ? new Leftover(LeftoverKind.Directory, normalized, null, exactConfidence, exactReason)
            : new Leftover(LeftoverKind.Directory, normalized, null, Confidence.Unsafe, ScanReasonKeys.NameSimilar));
    }
}
