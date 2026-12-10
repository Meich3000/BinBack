namespace BinBack.Core.Platform;

/// <summary>
/// Thin seam over the System Restore WMI provider (<c>root\default</c>) so that <see cref="RestorePointService"/>'s
/// decisions can be tested without creating restore points. Members may block for a long time and may throw.
/// </summary>
public interface ISystemRestore
{
    /// <summary>
    /// <c>SystemRestoreConfig.RPSessionInterval</c> ≠ 0: true = System Restore is on for at least one drive, false = off,
    /// null = not reported.
    /// </summary>
    bool? IsProtectionEnabled();

    /// <summary>Highest <c>SystemRestore.SequenceNumber</c>, 0 if there are no restore points.</summary>
    uint GetMaxSequenceNumber();

    /// <summary><c>SystemRestore.CreateRestorePoint</c>; returns the method's <c>ReturnValue</c> (0 = success).</summary>
    uint CreateRestorePoint(string description, uint restorePointType, uint eventType);
}
