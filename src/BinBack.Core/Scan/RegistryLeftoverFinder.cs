using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Platform;

namespace BinBack.Core.Scan;

/// <summary>
/// Raw registry findings (spec §7.3 "Suchorte – Registry"). Everything is read in the 64-bit view; 32-bit locations
/// are addressed explicitly through <c>WOW6432Node</c>, so every <see cref="Leftover.Path"/> is a path of the 64-bit
/// view (like <see cref="MsiRegistrationFinder"/>).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>HKLM\SOFTWARE[\WOW6432Node]</c>, <c>HKU\&lt;sid&gt;\Software</c>: <c>&lt;Publisher&gt;\&lt;Name&gt;</c> →
///   "Sicher" if both are exact, "Wahrscheinlich" with the publisher without company suffix; <c>&lt;Name&gt;</c> →
///   "Wahrscheinlich"; the DisplayName without version suffix only "Unsicher". <c>&lt;Publisher&gt;</c> is a container
///   candidate (R9). Existing but unreadable keys are reported as <see cref="Leftover.Locked"/>.</item>
/// <item>Run/RunOnce values and App Paths keys whose command points into the install folder.</item>
/// <item>COM classes (<c>CLSID\{…}</c> with <c>InprocServer32</c>/<c>LocalServer32</c> in the install folder) under
///   <c>HKLM\SOFTWARE\Classes</c> and <c>HKU\&lt;sid&gt;_Classes</c>, native and <c>WOW6432Node</c>.</item>
/// <item>MSI registration of MSI programs via <see cref="MsiRegistrationFinder"/> (chained MSIs are not scanned).</item>
/// <item>Info only (never deleted, spec: a value would be changed instead of deleted): PATH entries, SharedDLLs
///   counters and file associations (ProgIDs with a <c>shell\*\command</c> into the install folder).</item>
/// </list>
/// Pointer findings classify via <see cref="ScanScope.ClassifyCommands"/> ("Unsicher" in an unreliable folder).
/// R37: user variables (<c>%LOCALAPPDATA%</c> …) in values are resolved for the session user only below
/// <c>HKU\&lt;sid&gt;</c>/<c>HKU\&lt;sid&gt;_Classes</c>; in HKLM they stay unknown (no match). M2: name matches below
/// <c>SOFTWARE[\WOW6432Node]\Microsoft</c> are at most "Unsicher".
/// </remarks>
internal sealed class RegistryLeftoverFinder(IRegistryView reg)
{
    private const RegArch View = RegArch.X64;
    private const string CurrentVersion = @"Microsoft\Windows\CurrentVersion";
    private const string MachineEnvironment = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    /// <summary>Classes-root subkeys that are containers, not ProgIDs (skipped by the file-association search).</summary>
    private static readonly HashSet<string> ClassesContainers = new(StringComparer.OrdinalIgnoreCase)
    {
        "CLSID", "Interface", "TypeLib", "AppID", "Installer", "WOW6432Node", "Local Settings", "*", "AllFilesystemObjects",
        "Directory", "Drive", "Folder",
    };

    public void Find(ScanScope scope, FindingCollector collector)
    {
        var softwareRoots = new List<string> { @"HKLM\SOFTWARE", @"HKLM\SOFTWARE\WOW6432Node" };
        var classesRoots = new List<string> { @"HKLM\SOFTWARE\Classes", @"HKLM\SOFTWARE\Classes\WOW6432Node" };
        if (scope.UserSid is { } sid)
        {
            softwareRoots.Add($@"HKU\{sid}\Software");
            classesRoots.Add($@"HKU\{sid}_Classes");
            classesRoots.Add($@"HKU\{sid}_Classes\WOW6432Node");
        }

        if (scope.Program.Kind != ProgramKind.Store)
        {
            foreach (var root in softwareRoots)
                FindingCollector.Try(() => FindByName(scope, collector, root));
        }

        FindingCollector.Try(() => FindMsiRegistration(scope, collector));

        if (scope.FolderPath is null)
            return; // everything below needs the install folder

        foreach (var root in softwareRoots)
        {
            var currentVersion = $@"{root}\{CurrentVersion}";
            FindingCollector.Try(() => FindRunValues(scope, collector, $@"{currentVersion}\Run"));
            FindingCollector.Try(() => FindRunValues(scope, collector, $@"{currentVersion}\RunOnce"));
            FindingCollector.Try(() => FindAppPaths(scope, collector, $@"{currentVersion}\App Paths"));
            FindingCollector.Try(() => FindSharedDlls(scope, collector, $@"{currentVersion}\SharedDLLs"));
        }

        foreach (var root in classesRoots)
        {
            FindingCollector.Try(() => FindComServers(scope, collector, $@"{root}\CLSID"));
            if (!root.EndsWith("WOW6432Node", StringComparison.OrdinalIgnoreCase))
                FindingCollector.Try(() => FindFileAssociations(scope, collector, root));
        }

        FindingCollector.Try(() => FindPathEntries(scope, collector, MachineEnvironment));
        if (scope.UserSid is { } userSid)
            FindingCollector.Try(() => FindPathEntries(scope, collector, $@"HKU\{userSid}\Environment"));
    }

    private void FindByName(ScanScope scope, FindingCollector collector, string root)
    {
        foreach (var name in scope.Names.Where(n => ScanScope.IsValidKeyName(n.Name)))
        {
            AddKeyIfExists(collector, $@"{root}\{name.Name}",
                name.Exact ? Confidence.Likely : Confidence.Unsafe,
                name.Exact ? ScanReasonKeys.ExactNameKey : ScanReasonKeys.NameSimilar);

            foreach (var publisher in scope.Publishers.Where(p => ScanScope.IsValidKeyName(p.Name)))
            {
                var container = $@"{root}\{publisher.Name}";
                // M2: below SOFTWARE[\WOW6432Node]\Microsoft a name match is never more than "Unsicher".
                var confidence = !name.Exact || IsMicrosoftContainer(publisher.Name) ? Confidence.Unsafe
                    : publisher.Exact ? Confidence.Safe
                    : Confidence.Likely;
                AddKeyIfExists(collector, $@"{container}\{name.Name}", confidence,
                    name.Exact ? ScanReasonKeys.PublisherProductKey : ScanReasonKeys.NameSimilar);
                collector.AddContainer(true, container, ScanReasonKeys.PublisherOnly);
            }
        }
    }

    private static bool IsMicrosoftContainer(string publisher) =>
        publisher.Trim().Equals("Microsoft", StringComparison.OrdinalIgnoreCase);

    private void AddKeyIfExists(FindingCollector collector, string path, Confidence confidence, string reason)
    {
        if (reg.KeyExists(path, View))
        {
            collector.Add(new Leftover(LeftoverKind.RegistryKey, path, null, confidence, reason,
                Locked: !reg.CanRead(path, View)));
        }
    }

    private void FindMsiRegistration(ScanScope scope, FindingCollector collector)
    {
        if (scope.Program.Kind != ProgramKind.Msi || !MsiGuid.TryNormalize(scope.Program.ProductCode, out var code))
            return;

        // C1: a per-user entry's code is user-controlled — only the session user's registration locations
        foreach (var leftover in new MsiRegistrationFinder(reg).Find(code, scope.UserSid, scope.Program.Scope))
            collector.Add(leftover);
    }

    private void FindRunValues(ScanScope scope, FindingCollector collector, string key)
    {
        foreach (var (name, value) in reg.GetValues(key, View))
        {
            if (value is string command
                && scope.ClassifyCommands([command], scope.IsSessionKey(key), out var targets) is { } confidence)
            {
                collector.Add(new Leftover(LeftoverKind.RegistryValue, key, name, confidence, ScanReasonKeys.RunValue),
                    targets);
            }
        }
    }

    private void FindAppPaths(ScanScope scope, FindingCollector collector, string container)
    {
        foreach (var exe in reg.GetSubKeyNames(container, View))
        {
            var key = $@"{container}\{exe}";
            var values = reg.GetValues(key, View);
            var command = values.GetValueOrDefault("") as string;
            if (string.IsNullOrWhiteSpace(command))
                continue;

            if (scope.ClassifyCommands([command], scope.IsSessionKey(key), out var targets) is { } confidence)
                collector.Add(new Leftover(LeftoverKind.RegistryKey, key, null, confidence, ScanReasonKeys.AppPath), targets);
        }
    }

    private void FindComServers(ScanScope scope, FindingCollector collector, string clsidContainer)
    {
        foreach (var clsid in reg.GetSubKeyNames(clsidContainer, View))
        {
            var key = $@"{clsidContainer}\{clsid}";
            var servers = new[] { "InprocServer32", "LocalServer32" }
                .Select(server => reg.GetValues($@"{key}\{server}", View).GetValueOrDefault("") as string)
                .ToList();

            if (scope.ClassifyCommands(servers, scope.IsSessionKey(key), out var targets) is { } confidence)
                collector.Add(new Leftover(LeftoverKind.RegistryKey, key, null, confidence, ScanReasonKeys.ComServer), targets);
        }
    }

    private void FindSharedDlls(ScanScope scope, FindingCollector collector, string key)
    {
        foreach (var name in reg.GetValues(key, View).Keys)
        {
            if (scope.TryNormalizePath(name, scope.IsSessionKey(key), out var path) && scope.IsInFolder(path))
                collector.Add(Info(key, name, ScanReasonKeys.InfoSharedDlls), [path]);
        }
    }

    private void FindPathEntries(ScanScope scope, FindingCollector collector, string key)
    {
        var values = reg.GetValues(key, View);
        if (values.GetValueOrDefault("Path") is not string path)
            return;

        foreach (var entry in path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (scope.TryNormalizePath(entry, scope.IsSessionKey(key), out var normalized) && scope.IsInFolder(normalized))
            {
                collector.Add(Info(key, "Path", ScanReasonKeys.InfoPath), [normalized]);
                return; // one hint per PATH variable
            }
        }
    }

    private void FindFileAssociations(ScanScope scope, FindingCollector collector, string classesRoot)
    {
        foreach (var progId in reg.GetSubKeyNames(classesRoot, View))
        {
            if (ClassesContainers.Contains(progId))
                continue;

            var shell = $@"{classesRoot}\{progId}\shell";
            var commands = reg.GetSubKeyNames(shell, View)
                .Select(verb => reg.GetValues($@"{shell}\{verb}\command", View).GetValueOrDefault("") as string)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .ToList();
            var session = scope.IsSessionKey(shell);
            if (commands.Count > 0 && scope.ClassifyCommands(commands, session, out var targets) is not null)
            {
                // Info only: other verbs (e.g. a System32 editor) must not suppress the hint; the in-folder targets
                // are still checked against the other programs.
                collector.Add(Info($@"{classesRoot}\{progId}", null, ScanReasonKeys.InfoFileAssoc),
                    targets.Where(scope.IsInFolder).ToList());
            }
        }
    }

    private static Leftover Info(string key, string? valueName, string reason) =>
        new(LeftoverKind.InfoOnly, key, valueName, Confidence.Unsafe, reason);
}
