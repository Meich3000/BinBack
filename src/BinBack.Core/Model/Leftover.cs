using BinBack.Core.Platform;

namespace BinBack.Core.Model;

public enum Confidence { Safe, Likely, Unsafe }

public enum LeftoverKind { RegistryKey, RegistryValue, Directory, File, Service, ScheduledTask, Shortcut, MsiRegistration, CachedMsi, InfoOnly }

/// <summary>One remnant found after uninstalling a program.</summary>
public sealed record Leftover(LeftoverKind Kind, string Path, string? ValueName, Confidence Confidence, string ReasonKey,
    long? SizeBytes = null, bool Locked = false, bool Protected = false)
{
    /// <summary>
    /// I2, file system findings: the junctions/symbolic links on the way to the finding's parent folder as recorded by
    /// the scan (<see cref="IRestoreTarget.RecordAncestors"/>; empty = none). Backup and deletion refuse the finding if
    /// the state differs at their time ("geändert seit der Suche"), so a folder swapped for a junction after the user
    /// reviewed the list never redirects them. Null = not recorded (finding not from the scanner): not compared.
    /// </summary>
    public IReadOnlyList<ReparseAncestor>? ScanAncestors { get; init; }
}
