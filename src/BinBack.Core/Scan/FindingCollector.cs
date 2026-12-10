using System.Security;
using BinBack.Core.Model;

namespace BinBack.Core.Scan;

/// <summary>A raw finding before filtering: the leftover and, for pointer findings, every normalized path it points to.</summary>
/// <param name="Leftover">The finding.</param>
/// <param name="Targets">
/// ALL normalized files the finding points to (every service image candidate, every task action, every COM server,
/// the shortcut target, …); empty for findings that are themselves the object (folders, keys found by name).
/// R36: the finding is dropped if any target is protected, unresolvable or belongs to another installed program.
/// </param>
internal sealed record RawFinding(Leftover Leftover, IReadOnlyList<string> Targets);

/// <summary>
/// A publisher folder/key (or unreliable install folder) that may only be reported if it is readable and would be
/// empty after deleting the other findings (R9). Decided by <see cref="LeftoverScanner"/> after filtering.
/// </summary>
internal sealed record ContainerCandidate(bool IsRegistry, string Path, string ReasonKey);

/// <summary>Collects raw findings of all finders; every search location runs isolated via <see cref="Try"/>.</summary>
internal sealed class FindingCollector
{
    public List<RawFinding> Findings { get; } = [];

    public List<ContainerCandidate> Containers { get; } = [];

    public void Add(Leftover leftover, IReadOnlyList<string>? targets = null) =>
        Findings.Add(new RawFinding(leftover, targets ?? []));

    public void AddContainer(bool isRegistry, string path, string reasonKey) =>
        Containers.Add(new ContainerCandidate(isRegistry, path, reasonKey));

    /// <summary>Runs one search location; I/O, access and argument errors skip only this location.</summary>
    public static void Try(Action location)
    {
        try
        {
            location();
        }
        catch (Exception ex) when (IsLocationError(ex))
        {
            // One unreadable location must not abort the scan.
        }
    }

    public static bool IsLocationError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException;
}
