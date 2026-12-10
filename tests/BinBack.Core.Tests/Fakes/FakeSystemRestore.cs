using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Fakes;

/// <summary>
/// <see cref="ISystemRestore"/> in memory: <see cref="SequenceNumbers"/> are the existing points; a successful
/// <see cref="CreateRestorePoint"/> adds max+1 unless <see cref="FrequencyLimited"/> (then it returns 0 and adds
/// nothing, like Windows within the 24 h window). Every member can be made to throw or block.
/// </summary>
public sealed class FakeSystemRestore : ISystemRestore
{
    public bool? ProtectionEnabled { get; set; } = true;

    public List<uint> SequenceNumbers { get; } = [];

    public bool FrequencyLimited { get; set; }

    /// <summary>Return value of <see cref="CreateRestorePoint"/> when not 0 (nothing is added).</summary>
    public uint CreateReturnValue { get; set; }

    public Exception? ConfigError { get; set; }

    public Exception? ListError { get; set; }

    /// <summary>Thrown by the n-th <see cref="GetMaxSequenceNumber"/> call (1-based) only.</summary>
    public int ListErrorOnCall { get; set; }

    public Exception? CreateError { get; set; }

    /// <summary>Blocks <see cref="CreateRestorePoint"/> until set (simulates a hanging WMI call).</summary>
    public ManualResetEventSlim? CreateGate { get; set; }

    public List<(string Description, uint Type, uint EventType)> Created { get; } = [];

    private int _listCalls;

    public bool? IsProtectionEnabled() => ConfigError is null ? ProtectionEnabled : throw ConfigError;

    public uint GetMaxSequenceNumber()
    {
        _listCalls++;
        if (ListError is not null && (ListErrorOnCall == 0 || ListErrorOnCall == _listCalls))
            throw ListError;
        return SequenceNumbers.Count == 0 ? 0 : SequenceNumbers.Max();
    }

    public uint CreateRestorePoint(string description, uint restorePointType, uint eventType)
    {
        CreateGate?.Wait();
        Created.Add((description, restorePointType, eventType));
        if (CreateError is not null)
            throw CreateError;
        if (CreateReturnValue != 0)
            return CreateReturnValue;
        if (!FrequencyLimited)
            SequenceNumbers.Add((SequenceNumbers.Count == 0 ? 0 : SequenceNumbers.Max()) + 1);
        return 0;
    }
}
