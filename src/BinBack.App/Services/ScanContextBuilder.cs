using BinBack.Core.Inventory;
using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Platform;
using BinBack.Core.Safety;
using BinBack.Core.Scan;

namespace BinBack.App.Services;

/// <summary>
/// Builds the <see cref="ScanContext"/> of a program from the program list snapshot BEFORE the uninstall (spec §7.3:
/// the identifiers are collected first because the Uninstall entry is gone afterwards). Blocking: never on the UI thread.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The program and the population are the snapshot's objects; the registry is not read again for them.</item>
/// <item>Install folder: <c>resolveFolder(program, population.Programs)</c> — one list instance per scan (the resolver
///   caches link resolutions per instance).</item>
/// <item>Other programs = the full population minus only the program itself (R58): a bundle's chained MSIs stay
///   protected during the bundle's scan; they are scanned only in their own forced removal, if the user picks them.</item>
/// <item>Cached MSI: <c>LocalPackage</c> of an MSI program (not queryable after the uninstall); for a per-user entry
///   only from the session user's per-user contexts (C1: never the machine product's package).</item>
/// <item>Services: names of the services whose every executable candidate lies in a RELIABLE install folder.</item>
/// </list>
/// </remarks>
public static class ScanContextBuilder
{
    public static ScanContext Build(InstalledProgram program, ProgramSnapshot population,
        Func<InstalledProgram, IReadOnlyList<InstalledProgram>, InstallFolder?> resolveFolder, IMsiApi msi,
        IServiceView services)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(population);
        ArgumentNullException.ThrowIfNull(resolveFolder);
        ArgumentNullException.ThrowIfNull(msi);
        ArgumentNullException.ThrowIfNull(services);

        var all = population.Programs;
        var folder = resolveFolder(program, all);
        var others = all
            .Where(e => e is not null && !string.Equals(e.Id, program.Id, StringComparison.Ordinal))
            .ToList();

        return new ScanContext(program, folder, population.User, others, ServicesIn(folder, services),
            CachedPackage(program, population.User, msi));
    }

    /// <summary>C1: a per-user entry gets only the cached package of a product registered for the session user.</summary>
    private static string? CachedPackage(InstalledProgram program, SessionUser user, IMsiApi msi)
    {
        if (program.Kind != ProgramKind.Msi || !MsiGuid.TryNormalize(program.ProductCode, out var code))
            return null;
        try
        {
            return program.Scope == ProgramScope.User
                ? msi.GetUserLocalPackage(code, user.Sid)
                : msi.GetLocalPackage(code);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static List<string> ServicesIn(InstallFolder? folder, IServiceView services)
    {
        if (folder is not { IsReliable: true } || !TryNormalize(folder.Path, out var folderPath))
            return [];

        IReadOnlyList<ServiceInfo> list;
        try
        {
            list = services.List();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }

        var names = new List<string>();
        foreach (var service in list)
        {
            if (string.IsNullOrWhiteSpace(service.Name) || string.IsNullOrWhiteSpace(service.ImagePath))
                continue;
            var text = service.ImagePath.Trim();
            IReadOnlyList<string> candidates = text.StartsWith('"')
                ? RegistryValueParser.ParseCommandExecutable(text) is { } quoted ? [quoted] : []
                : RegistryValueParser.ParseCommandExecutableCandidates(text) is { Count: > 0 } exes ? exes : [text];
            if (candidates.Count > 0 && candidates.All(c => IsIn(c, folderPath)))
                names.Add(service.Name.Trim());
        }
        return names;
    }

    private static bool IsIn(string path, string folder) =>
        !PathNormalizer.ContainsNonMachineVariable(path) && TryNormalize(path, out var normalized)
        && (string.Equals(normalized, folder, PathNormalizer.Comparison)
            || normalized.StartsWith(folder.TrimEnd('\\') + @"\", PathNormalizer.Comparison));

    private static bool TryNormalize(string path, out string normalized)
    {
        try
        {
            normalized = PathNormalizer.Normalize(path);
            return true;
        }
        catch (ArgumentException)
        {
            normalized = "";
            return false;
        }
    }
}
