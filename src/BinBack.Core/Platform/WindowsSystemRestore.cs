using System.Globalization;
using System.Management;

namespace BinBack.Core.Platform;

/// <summary>
/// <see cref="ISystemRestore"/> over WMI (<c>\\.\root\default</c>, classes <c>SystemRestore</c> and
/// <c>SystemRestoreConfig</c>). Needs administrator rights; calls are synchronous and can take a minute.
/// </summary>
public sealed class WindowsSystemRestore : ISystemRestore
{
    private const string Namespace = @"\\.\root\default";

    public bool? IsProtectionEnabled()
    {
        using var searcher = new ManagementObjectSearcher(Namespace, "SELECT RPSessionInterval FROM SystemRestoreConfig");
        using var results = searcher.Get();
        foreach (var item in results)
        {
            using (item)
            {
                if (item["RPSessionInterval"] is { } value)
                    return Convert.ToUInt32(value, CultureInfo.InvariantCulture) != 0;
            }
        }
        return null;
    }

    public uint GetMaxSequenceNumber()
    {
        using var searcher = new ManagementObjectSearcher(Namespace, "SELECT SequenceNumber FROM SystemRestore");
        using var results = searcher.Get();
        uint max = 0;
        foreach (var item in results)
        {
            using (item)
            {
                if (item["SequenceNumber"] is { } value)
                    max = Math.Max(max, Convert.ToUInt32(value, CultureInfo.InvariantCulture));
            }
        }
        return max;
    }

    public uint CreateRestorePoint(string description, uint restorePointType, uint eventType)
    {
        using var restore = new ManagementClass(Namespace, "SystemRestore", null);
        using var input = restore.GetMethodParameters("CreateRestorePoint");
        input["Description"] = description;
        input["RestorePointType"] = restorePointType;
        input["EventType"] = eventType;
        using var output = restore.InvokeMethod("CreateRestorePoint", input, null);
        return Convert.ToUInt32(output["ReturnValue"], CultureInfo.InvariantCulture);
    }
}
