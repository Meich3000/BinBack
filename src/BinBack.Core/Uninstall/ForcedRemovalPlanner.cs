using System.Security;
using BinBack.Core.Inventory;
using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Platform;
using BinBack.Core.Safety;
using BinBack.Core.Scan;

namespace BinBack.Core.Uninstall;

/// <summary>
/// Result of <see cref="ForcedRemovalPlanner.PrepareAsync"/>: the findings to offer for the normal backup → delete path.
/// </summary>
/// <param name="Items">Leftover findings incl. the Uninstall key and (if the MSI API did not remove the product) the MSI
/// registration and the cached package, all "Sicher".</param>
/// <param name="MsiApiRemoved">True if the Windows Installer removal succeeded and the product is no longer installed
/// afterwards: machine products via <c>MsiConfigureProductEx(INSTALLSTATE_ABSENT)</c> (0/3010/1641), per-user products
/// via de-elevated <c>msiexec /x</c> (R65).</param>
/// <param name="ChainedProductCodes">Bundles: chained MSI packages that only this bundle depends on (offered as separate
/// forced removals; shared ones are left out).</param>
public sealed record ForcedPlan(IReadOnlyList<Leftover> Items, bool MsiApiRemoved, IReadOnlyList<string> ChainedProductCodes)
{
    /// <summary>Terminated processes: <c>&lt;image&gt; (PID &lt;id&gt;)</c>.</summary>
    public IReadOnlyList<string> StoppedProcesses { get; init; } = [];

    /// <summary>Names of the stopped services (they are deleted later as <see cref="LeftoverKind.Service"/> findings).</summary>
    public IReadOnlyList<string> StoppedServices { get; init; } = [];

    /// <summary>Single failures (process/service not stopped, MSI API error, scan error) as user-facing texts.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    /// <summary>The MSI API returned 3010/1641.</summary>
    public bool RebootRequired { get; init; }
}

/// <summary>
/// Forced removal is not allowed for this program: per-user program while the tool runs under another administrator
/// account (spec §7.1 "Fremd-Admin-Fall"). Thrown before anything was stopped or changed.
/// </summary>
public sealed class ForcedRemovalBlockedException(string message) : InvalidOperationException(message);

/// <summary>
/// Prepares the forced removal of a program whose own uninstaller is missing or failed (spec §7.4 steps 1–4). Changes
/// the system only by stopping services, terminating processes and calling the MSI API; everything else is returned as
/// findings for the normal backup → delete path.
/// </summary>
/// <remarks>
/// <list type="number">
/// <item>Refusal (Fremd-Admin-Fall): <see cref="SessionUser.IsForeignAdmin"/> and <see cref="ProgramScope.User"/> →
///   <see cref="ForcedRemovalBlockedException"/>, nothing stopped, nothing called.</item>
/// <item>Services, then processes — only from a RELIABLE install folder (<see cref="InstallFolder.IsReliable"/>) that is
///   not protected (<see cref="ProtectionRules.IsProtectedPath"/>) and whose link target can be resolved. Services first,
///   so the Service Control Manager does not restart a terminated service process. A service is stopped if it is no
///   driver and every executable of its ImagePath (machine-only variable expansion; user variables → skipped) lies in the
///   folder (see <see cref="SelectProcesses"/> for the path rule). Services are not deleted here; the scan reports them.</item>
/// <item>MSI (<see cref="ProgramKind.Msi"/> with a valid product code): <c>GetLocalPackage</c> first (not queryable
///   afterwards; becomes <see cref="ScanContext.CachedMsiPath"/> — the scan reports it only if the file still exists),
///   then <c>ConfigureProductAbsent</c>. Success = result 0/3010/1641 AND state afterwards Absent/Unknown; then no MSI
///   registration findings are offered. Otherwise the scan's MSI registration findings stay (all "Sicher"). C1: for a
///   <see cref="ProgramScope.User"/> entry only a product registered for the session user (<see cref="MsiUserContext"/>)
///   is touched, and only through the user context (cached package, state); otherwise nothing is called
///   (<see cref="UserMsiNotRegisteredProblem"/>) and the scan reports only per-user registration. R65: a per-user
///   product is never removed through the elevated MSI API (its cached package and custom actions are user-controlled):
///   <c>msiexec /x {code} /qn /norestart</c> runs de-elevated as the session user (<see cref="IProcessRunner"/>, same
///   rules as per-user uninstallers, R48); if that is not possible the MSI step is skipped
///   (<see cref="UserMsiDeElevationProblem"/>) and the cleanup continues.</item>
/// <item>Scan with the caller's <paramref name="ctx"/> (folder and full population supplied by the caller), stopped
///   services added to <see cref="ScanContext.ServiceNames"/>; plus the Uninstall key itself (64-bit-view path, 32-bit
///   entries via <c>WOW6432Node</c>) as "Sicher" unless missing or protected; Store apps have none.</item>
/// <item>Bundles: chained MSIs from <see cref="BundleResolver"/> whose dependency providers have no dependents other
///   than this bundle (R25); the MSI API is NOT run on them here. Machine-scope bundles only (C1).</item>
/// </list>
/// Single failures never throw (every stage has a catch-all); they are collected in <see cref="ForcedPlan.Problems"/>. Blocking work runs on the
/// thread pool.
/// </remarks>
public sealed class ForcedRemovalPlanner
{
    /// <summary><see cref="Leftover.ReasonKey"/> of the program's own Uninstall key.</summary>
    public const string UninstallKeyReason = "forced.uninstallKey";

    /// <summary><see cref="ForcedPlan.Problems"/> text: per-user entry whose product code is not registered for the user (C1).</summary>
    public const string UserMsiNotRegisteredProblem =
        "MSI-Produkt ist für diesen Benutzer nicht registriert – Windows-Installer-Entfernung übersprungen.";

    /// <summary><see cref="ForcedPlan.Problems"/> text: per-user MSI, de-elevated msiexec could not be started (R65).</summary>
    public const string UserMsiDeElevationProblem =
        "MSI-Schritt übersprungen: Pro-Benutzer-MSI wird nur ohne Adminrechte entfernt, das ist hier nicht möglich";

    /// <summary><see cref="ForcedPlan.Problems"/> text: per-user folder no longer inside the session profile at stop time (I1).</summary>
    public const string FolderChangedProblem = "Ordner hat sich seit der Suche geändert – nichts gestoppt.";

    /// <summary>Longest wait for the de-elevated <c>msiexec /x … /qn</c> of a per-user MSI (R65).</summary>
    public static readonly TimeSpan UserMsiTimeout = TimeSpan.FromMinutes(10);

    /// <summary>How long to wait for each terminated process to end.</summary>
    public static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(5);

    private const RegArch View = RegArch.X64;
    private const string Dependencies = @"HKLM\SOFTWARE\Classes\Installer\Dependencies";
    private const string MachineSoftware = @"HKLM\SOFTWARE\";

    private static readonly HashSet<string> MsiReasons = new(StringComparer.Ordinal)
    {
        MsiReasonKeys.Product, MsiReasonKeys.Features, MsiReasonKeys.UserData, MsiReasonKeys.UpgradeCode,
        MsiReasonKeys.Component, MsiReasonKeys.Managed, MsiReasonKeys.Dependency,
    };

    private readonly IMsiApi _msi;
    private readonly LeftoverScanner _scanner;
    private readonly IRegistryView _registry;
    private readonly IServiceView _services;
    private readonly IServiceControl _serviceControl;
    private readonly IProcessKiller _processes;
    private readonly ProtectionRules _rules;
    private readonly IPathResolver _links;
    private readonly IMachineEnvironment _machine;
    private readonly IProcessRunner _processRunner;

    public ForcedRemovalPlanner(IMsiApi msi, LeftoverScanner scanner, IRegistryView registry, IServiceView services,
        IServiceControl serviceControl, IProcessKiller processes, ProtectionRules rules, IPathResolver links,
        IMachineEnvironment machine, IProcessRunner processRunner)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(msi);
        ArgumentNullException.ThrowIfNull(scanner);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(serviceControl);
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(machine);

        _msi = msi;
        _scanner = scanner;
        _registry = registry;
        _services = services;
        _serviceControl = serviceControl;
        _processes = processes;
        _rules = rules;
        _links = links;
        _machine = machine;
        _processRunner = processRunner;
    }

    /// <param name="p">The program to remove.</param>
    /// <param name="ctx">Scan context of <paramref name="p"/> (same <see cref="InstalledProgram.Id"/>).</param>
    /// <exception cref="ForcedRemovalBlockedException">Per-user program in the Fremd-Admin-Fall (thrown synchronously).</exception>
    /// <exception cref="ArgumentException"><paramref name="ctx"/> belongs to another program.</exception>
    public Task<ForcedPlan> PrepareAsync(InstalledProgram p, ScanContext ctx)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(ctx.Program);
        ArgumentNullException.ThrowIfNull(ctx.User);
        if (!string.Equals(ctx.Program.Id, p.Id, StringComparison.Ordinal))
            throw new ArgumentException("The scan context belongs to another program.", nameof(ctx));

        if (ctx.User.IsForeignAdmin && p.Scope == ProgramScope.User)
        {
            throw new ForcedRemovalBlockedException(
                "Pro-Benutzer-Programm eines anderen Kontos – erzwungenes Entfernen ist im Fremd-Admin-Fall gesperrt.");
        }

        return Task.Run(() => PrepareCoreAsync(p, ctx));
    }

    private async Task<ForcedPlan> PrepareCoreAsync(InstalledProgram p, ScanContext ctx)
    {
        var problems = new List<string>();
        var stoppedServices = new List<string>();
        var stoppedProcesses = new List<string>();

        try
        {
            // I1 at stop time: a per-user folder (and everything stopped for it) must still lie in the session profile
            var profile = p.Scope == ProgramScope.User ? SessionProfile(ctx.User.ProfilePath) : null;
            if (StopFolder(ctx.Folder, p.Scope == ProgramScope.User, profile, problems) is { } folder)
            {
                StopServices(folder, profile, stoppedServices, problems);
                KillProcesses(folder, profile, stoppedProcesses, problems);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            problems.Add($"Prozesse/Dienste konnten nicht geprüft werden: {ex.Message}");
        }

        var (msiRemoved, reboot, cachedMsi) = p.Scope == ProgramScope.User
            ? await RemoveUserMsiAsync(p, ctx.User.Sid, problems)
            : RemoveMsi(p, problems);

        var items = new List<Leftover>();
        try
        {
            var scanContext = ctx with
            {
                CachedMsiPath = cachedMsi ?? ctx.CachedMsiPath,
                ServiceNames = [.. (ctx.ServiceNames ?? []).Union(stoppedServices, StringComparer.OrdinalIgnoreCase)],
            };
            items.AddRange(_scanner.Scan(scanContext));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            problems.Add($"Restsuche fehlgeschlagen: {ex.Message}");
        }

        if (msiRemoved)
            items.RemoveAll(l => l.Kind == LeftoverKind.MsiRegistration || MsiReasons.Contains(l.ReasonKey));

        if (UninstallKey(p) is { } key
            && !items.Any(l => l.Kind is LeftoverKind.RegistryKey or LeftoverKind.MsiRegistration
                               && string.Equals(l.Path, key.Path, StringComparison.OrdinalIgnoreCase)))
        {
            items.Add(key);
        }

        return new ForcedPlan(items, msiRemoved, ChainedProductCodes(p, problems))
        {
            StoppedProcesses = stoppedProcesses,
            StoppedServices = stoppedServices,
            Problems = problems,
            RebootRequired = reboot,
        };
    }

    // ---- Folder gate ----

    /// <summary>
    /// The normalized install folder if processes/services may be stopped from it, otherwise null. Per-user program
    /// (<paramref name="user"/>): the folder is resolved again now and both forms must lie strictly inside the session
    /// profile (<paramref name="profile"/>, lexical and resolved) — the user could have swapped it for a junction to a
    /// machine folder since the scan (I1); otherwise nothing is stopped (<see cref="FolderChangedProblem"/>).
    /// </summary>
    private string? StopFolder(InstallFolder? folder, bool user, SessionProfileForms? profile, List<string> problems)
    {
        if (folder is not { IsReliable: true } || !TryNormalize(folder.Path, _machine, out var path)
            || _rules.IsProtectedPath(path))
            return null;

        if (_links.Resolve(path) is not { } resolved)
        {
            problems.Add($"Installationsordner nicht auflösbar – keine Prozesse/Dienste beendet: {path}");
            return null;
        }

        if (user && (profile is null || !profile.Contains(path) || !profile.Contains(resolved)))
        {
            problems.Add(FolderChangedProblem);
            return null;
        }
        return path;
    }

    /// <summary>The session profile, normalized and link-resolved; null if unknown or not resolvable (fail closed).</summary>
    private SessionProfileForms? SessionProfile(string? profilePath)
    {
        if (string.IsNullOrWhiteSpace(profilePath) || !TryNormalize(profilePath, _machine, out var lexical)
            || !TryResolve(lexical, _links, _machine, out var resolved))
            return null;
        return new SessionProfileForms(lexical, resolved);
    }

    /// <summary>Session profile forms; a path counts as inside if strictly below either form.</summary>
    private sealed record SessionProfileForms(string Lexical, string Resolved)
    {
        public bool Contains(string normalizedPath) =>
            PathNormalizer.IsUnderNormalized(normalizedPath, Lexical) || PathNormalizer.IsUnderNormalized(normalizedPath, Resolved);
    }

    /// <summary>Per-user stop: the path, as given and link-resolved, lies strictly inside the session profile (I1).</summary>
    private bool InProfile(string rawPath, SessionProfileForms? profile)
    {
        if (profile is null)
            return true; // machine program: no profile constraint
        return TryNormalize(rawPath, _machine, out var path) && TryResolve(path, _links, _machine, out var resolved)
               && profile.Contains(path) && profile.Contains(resolved);
    }

    // ---- Services ----

    private void StopServices(string folder, SessionProfileForms? profile, List<string> stopped, List<string> problems)
    {
        IReadOnlyList<ServiceInfo> services;
        try
        {
            services = _services.List();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            problems.Add($"Dienste konnten nicht gelesen werden: {ex.Message}");
            return;
        }

        foreach (var service in services)
        {
            if (service.IsDriver || string.IsNullOrWhiteSpace(service.Name) || !ServiceInFolder(service.ImagePath, folder, profile))
                continue;

            var name = service.Name.Trim();
            try
            {
                _serviceControl.Stop(name);
                stopped.Add(name);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                problems.Add($"Dienst {name} konnte nicht gestoppt werden: {ex.Message}");
            }
        }
    }

    /// <summary>True if every executable candidate of the ImagePath lies in the folder (and none under SystemRoot).</summary>
    private bool ServiceInFolder(string? imagePath, string folder, SessionProfileForms? profile)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return false;

        var text = imagePath.Trim();
        IReadOnlyList<string> candidates = text.StartsWith('"')
            ? RegistryValueParser.ParseCommandExecutable(text) is { } quoted ? [quoted] : []
            : RegistryValueParser.ParseCommandExecutableCandidates(text) is { Count: > 0 } exes ? exes : [text];

        return candidates.Count > 0
               && candidates.All(c => !PathNormalizer.ContainsNonMachineVariable(c)
                                      && IsInFolder(c, folder, _links, _machine) && InProfile(c, profile));
    }

    // ---- Processes ----

    private void KillProcesses(string folder, SessionProfileForms? profile, List<string> stopped, List<string> problems)
    {
        IReadOnlyList<ProcessImage> running;
        try
        {
            running = _processes.List();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            problems.Add($"Prozesse konnten nicht gelesen werden: {ex.Message}");
            return;
        }

        foreach (var process in SelectProcesses(running, folder, _links, _machine, Environment.ProcessId))
        {
            if (process.ImagePath is null || !InProfile(process.ImagePath, profile))
                continue;
            var label = $"{process.ImagePath} (PID {process.Id})";
            ProcessKillResult result;
            try
            {
                result = _processes.Kill(process, KillTimeout);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                result = new ProcessKillResult(ProcessKillStatus.Failed, ex.Message);
            }

            switch (result.Status)
            {
                case ProcessKillStatus.Killed:
                    stopped.Add(label);
                    break;
                case ProcessKillStatus.Failed:
                    problems.Add($"Prozess {label} konnte nicht beendet werden: {result.Error}");
                    break;
            }
        }
    }

    /// <summary>
    /// The processes that may be terminated for <paramref name="normalizedFolder"/> (the caller has checked that the folder
    /// is reliable and unprotected). Never: <paramref name="ownProcessId"/>, PID 0/4, an unreadable image, a critical
    /// process, an image (lexical or link-resolved) under <c>%SystemRoot%</c> (machine value). Required: the link-resolved
    /// image lies strictly below the link-resolved folder, and the image as reported lies below the folder or its
    /// resolved form. Anything that cannot be normalized or resolved is skipped (fail closed).
    /// </summary>
    internal static IReadOnlyList<ProcessImage> SelectProcesses(IEnumerable<ProcessImage> running, string normalizedFolder,
        IPathResolver links, IMachineEnvironment machine, int ownProcessId)
    {
        var selected = new List<ProcessImage>();
        foreach (var process in running)
        {
            if (process.Id is 0 or 4 || process.Id == ownProcessId || process.IsCritical
                || string.IsNullOrWhiteSpace(process.ImagePath) || process.ImagePath.Contains('%'))
                continue;

            if (IsInFolder(process.ImagePath, normalizedFolder, links, machine))
                selected.Add(process);
        }
        return selected;
    }

    /// <summary>Path rule shared by processes and services (see <see cref="SelectProcesses"/>).</summary>
    private static bool IsInFolder(string rawPath, string folder, IPathResolver links, IMachineEnvironment machine)
    {
        if (!TryNormalize(rawPath, machine, out var path) || !TryResolve(path, links, machine, out var resolved)
            || !TryNormalize(folder, machine, out var normalizedFolder)
            || !TryResolve(normalizedFolder, links, machine, out var resolvedFolder)
            || SystemRoot(links, machine) is not { } systemRoot
            || IsSameOrUnder(path, systemRoot) || IsSameOrUnder(resolved, systemRoot))
            return false;

        return PathNormalizer.IsUnderNormalized(resolved, resolvedFolder)
               && (PathNormalizer.IsUnderNormalized(path, normalizedFolder)
                   || PathNormalizer.IsUnderNormalized(path, resolvedFolder));
    }

    /// <summary><c>%SystemRoot%</c> from the system environment block (fallback: parent of System32), link-resolved.</summary>
    private static string? SystemRoot(IPathResolver links, IMachineEnvironment machine)
    {
        var raw = machine.GetMachineVariable("SystemRoot") ?? Path.GetDirectoryName(machine.System32);
        return TryNormalize(raw, machine, out var root) && TryResolve(root, links, machine, out var resolved)
            ? resolved
            : null;
    }

    private static bool IsSameOrUnder(string path, string parent) =>
        string.Equals(path, parent, PathNormalizer.Comparison) || PathNormalizer.IsUnderNormalized(path, parent);

    private static bool TryResolve(string normalized, IPathResolver links, IMachineEnvironment machine, out string resolved)
    {
        resolved = "";
        return links.Resolve(normalized) is { } target && TryNormalize(target, machine, out resolved);
    }

    /// <summary>Machine-only expansion (R49/R51) + normalization; only plain local drive paths.</summary>
    private static bool TryNormalize(string? raw, IMachineEnvironment machine, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        try
        {
            path = PathNormalizer.Normalize(raw.Trim().Trim('"'), machine);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or SecurityException)
        {
            return false;
        }
        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
               && path.IndexOfAny(['*', '?']) < 0 && path.IndexOf(':', 2) < 0;
    }

    // ---- MSI ----

    /// <summary>Machine product: elevated <c>MsiConfigureProductEx</c> (never called for a per-user entry, C1/R65).</summary>
    private (bool Removed, bool Reboot, string? CachedMsi) RemoveMsi(InstalledProgram p, List<string> problems)
    {
        if (p.Kind != ProgramKind.Msi || !MsiGuid.TryNormalize(p.ProductCode, out var code))
            return (false, false, null);

        string? cachedMsi = null; // kept when a later step throws (T12)
        try
        {
            // before the removal: not queryable afterwards
            cachedMsi = _msi.GetLocalPackage(code);
            int result;
            try
            {
                result = _msi.ConfigureProductAbsent(code);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                problems.Add($"MSI-Entfernung fehlgeschlagen: {ex.Message}");
                return (false, false, cachedMsi);
            }

            var state = _msi.QueryProductState(code);
            var removed = result is 0 or 3010 or 1641 && state is MsiProductState.Absent or MsiProductState.Unknown;
            if (!removed)
                problems.Add($"MSI-Entfernung nicht erfolgreich (Code {result}) – MSI-Registrierung wird zum Löschen angeboten.");
            return (removed, removed && result is 3010 or 1641, cachedMsi);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            problems.Add($"MSI-Abfrage fehlgeschlagen: {ex.Message}");
            return (false, false, cachedMsi);
        }
    }

    /// <summary>
    /// Per-user product (C1, R65): only if registered for the session user; read-only user-context queries; the removal
    /// itself is a de-elevated <c>msiexec /x</c> — never the elevated MSI API.
    /// </summary>
    private async Task<(bool Removed, bool Reboot, string? CachedMsi)> RemoveUserMsiAsync(
        InstalledProgram p, string userSid, List<string> problems)
    {
        if (p.Kind != ProgramKind.Msi || !MsiGuid.TryNormalize(p.ProductCode, out var code))
            return (false, false, null);

        if (!MsiUserContext.IsRegisteredForUser(_msi, code, userSid))
        {
            problems.Add(UserMsiNotRegisteredProblem);
            return (false, false, null);
        }

        string? cachedMsi = null;
        try
        {
            cachedMsi = _msi.GetUserLocalPackage(code, userSid); // before the removal: not queryable afterwards

            bool StillInstalled() =>
                MsiUserContext.IsRegisteredForUser(_msi, code, userSid);

            var command = new ProcessCommand(Path.Combine(_machine.System32, "msiexec.exe"), $"/x {code} /qn /norestart")
            {
                RunAsSessionUserSid = userSid,
            };
            ProcessRunResult run;
            using (var timeout = new CancellationTokenSource(UserMsiTimeout))
            {
                try
                {
                    run = await _processRunner.RunAndWaitForJobAsync(command, StillInstalled, null, timeout.Token);
                }
                catch (DeElevationException ex)
                {
                    problems.Add($"{UserMsiDeElevationProblem} ({ex.Message}).");
                    return (false, false, cachedMsi);
                }
            }

            var removed = !StillInstalled();
            if (!removed)
            {
                problems.Add($"MSI-Entfernung nicht erfolgreich (Code {run.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unbekannt"}) – MSI-Registrierung wird zum Löschen angeboten.");
            }
            return (removed, removed && run.ExitCode is 3010 or 1641, cachedMsi);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            problems.Add($"MSI-Entfernung fehlgeschlagen: {ex.Message}");
            return (false, false, cachedMsi);
        }
    }

    // ---- Uninstall key ----

    private Leftover? UninstallKey(InstalledProgram p)
    {
        if (p.Kind == ProgramKind.Store || string.IsNullOrWhiteSpace(p.RegistryKeyPath))
            return null;

        var path = p.RegistryKeyPath.Trim();
        if (p.Arch == RegArch.X86 && path.StartsWith(MachineSoftware, StringComparison.OrdinalIgnoreCase)
            && !path.StartsWith(MachineSoftware + @"WOW6432Node\", StringComparison.OrdinalIgnoreCase))
            path = MachineSoftware + @"WOW6432Node\" + path[MachineSoftware.Length..];

        try
        {
            if (_rules.IsProtectedRegistryKey(path) || !_registry.KeyExists(path, View))
                return null;
            return new Leftover(LeftoverKind.RegistryKey, path, null, Confidence.Safe, UninstallKeyReason,
                Locked: !_registry.CanRead(path, View));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) // T12: never abort the plan over the key
        {
            return null;
        }
    }

    // ---- Bundles ----

    private IReadOnlyList<string> ChainedProductCodes(InstalledProgram p, List<string> problems)
    {
        // C1: the dependency providers read here are machine-wide (HKLM); a per-user entry never selects them
        if (p.Scope != ProgramScope.Machine || string.IsNullOrWhiteSpace(p.BundleProviderKey)
            || p.BundleProviderKey.Contains('\\'))
            return [];

        try
        {
            var providerKey = p.BundleProviderKey.Trim();
            var bundleNames = new List<string> { providerKey };
            if (DefaultValue($@"{Dependencies}\{providerKey}") is { } bundleId
                && !string.IsNullOrWhiteSpace(bundleId) && !bundleId.Contains('\\'))
                bundleNames.Add(bundleId.Trim());

            return new BundleResolver(_registry).GetChainedProductCodes(providerKey)
                .Where(code => OnlyThisBundleDepends(code, bundleNames))
                .ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            problems.Add($"Verkettete MSI-Pakete konnten nicht bestimmt werden: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// R25: every provider of <paramref name="code"/> (key name or default value = code) has a readable
    /// <c>Dependents</c> key whose subkeys all denote this bundle. Unreadable providers/dependents → shared (fail closed).
    /// </summary>
    private bool OnlyThisBundleDepends(string code, List<string> bundleNames)
    {
        var any = false;
        foreach (var provider in _registry.GetSubKeyNames(Dependencies, View))
        {
            var path = $@"{Dependencies}\{provider}";
            if (!_registry.CanRead(path, View))
                return false; // could be this code's provider: unknown → shared

            var matches = (MsiGuid.TryNormalize(provider, out var fromName) && fromName == code)
                          || (MsiGuid.TryNormalize(DefaultValue(path), out var fromValue) && fromValue == code);
            if (!matches)
                continue;

            any = true;
            var dependents = $@"{path}\Dependents";
            if (!_registry.CanRead(dependents, View))
                return false;

            var allThisBundle = _registry.GetSubKeyNames(dependents, View).All(d =>
                bundleNames.Any(b => string.Equals(b, d, StringComparison.OrdinalIgnoreCase)));
            if (!allThisBundle)
                return false;
        }
        return any;
    }

    private string? DefaultValue(string path) =>
        _registry.CanRead(path, View) && _registry.GetValues(path, View).TryGetValue("", out var value) ? value as string : null;
}
