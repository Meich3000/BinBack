using Microsoft.Win32;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.Core.Backup;

/// <summary>Result of reading a registry finding: the keys to export and whether they are complete.</summary>
internal sealed record RegistrySnapshot(IReadOnlyList<RegFileKey> Keys, string? FailureReason)
{
    public bool Complete => FailureReason is null;
}

/// <summary>
/// Reads registry findings for the <c>.reg</c> backup and writes them back on restore, always in the 64-bit view
/// (findings carry explicit <c>WOW6432Node</c> paths). <see cref="LeftoverKind.RegistryValue"/> = only that value;
/// key findings (<see cref="LeftoverKind.RegistryKey"/>, <see cref="LeftoverKind.MsiRegistration"/>,
/// <see cref="LeftoverKind.Service"/>) = the whole key tree.
/// </summary>
internal sealed class RegistryBackup(IRegistryView reg)
{
    private const RegArch View = RegArch.X64;

    public RegistrySnapshot Snapshot(Leftover item)
    {
        if (!reg.KeyExists(item.Path, View))
            return new RegistrySnapshot([], BackupFailureReasons.NotFound);
        if (!reg.CanRead(item.Path, View))
            return new RegistrySnapshot([], BackupFailureReasons.AccessDenied);

        if (item.Kind == LeftoverKind.RegistryValue)
        {
            var name = item.ValueName ?? "";
            if (!reg.GetTypedValues(item.Path, View).TryGetValue(name, out var data))
                return new RegistrySnapshot([], BackupFailureReasons.NotFound);
            var value = ToFileValue(name, data);
            return value is null
                ? new RegistrySnapshot([], BackupFailureReasons.UnsupportedValue)
                : new RegistrySnapshot([new RegFileKey(item.Path, [value])], null);
        }

        var keys = new List<RegFileKey>();
        string? failure = null;
        CollectTree(item.Path, keys, ref failure);
        return new RegistrySnapshot(keys, failure);
    }

    /// <summary>Pre-order walk (parent before children); unreadable keys are kept as empty headers.</summary>
    private void CollectTree(string path, List<RegFileKey> keys, ref string? failure)
    {
        if (!RegFileWriter.IsSupportedKeyPath(path))
        {
            failure ??= BackupFailureReasons.UnsupportedValue;
            return;
        }
        if (!reg.CanRead(path, View))
        {
            failure ??= BackupFailureReasons.AccessDenied;
            keys.Add(new RegFileKey(path, []));
            return;
        }

        IReadOnlyDictionary<string, RegistryValueData> read;
        try
        {
            read = reg.GetTypedValues(path, View);
        }
        catch (Exception ex)
        {
            // M2: values unreadable after a successful CanRead: never counted as complete
            failure ??= Classify(ex);
            read = new Dictionary<string, RegistryValueData>();
        }

        var values = new List<RegFileValue>();
        foreach (var (name, data) in read.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase))
        {
            var value = ToFileValue(name, data);
            if (value is null)
                failure ??= BackupFailureReasons.UnsupportedValue;
            else
                values.Add(value);
        }
        keys.Add(new RegFileKey(path, values));

        IReadOnlyList<string> subKeys;
        try
        {
            subKeys = reg.GetSubKeyNamesOrThrow(path, View);
        }
        catch (Exception ex)
        {
            // like M2: subkeys unreadable after a successful CanRead: never counted as complete
            failure ??= Classify(ex);
            return;
        }
        foreach (var sub in subKeys.Order(StringComparer.OrdinalIgnoreCase))
            CollectTree(path + "\\" + sub, keys, ref failure);
    }

    private static string Classify(Exception ex) =>
        ex is UnauthorizedAccessException or System.Security.SecurityException
            ? BackupFailureReasons.AccessDenied
            : BackupFailureReasons.ReadError;

    private static RegFileValue? ToFileValue(string name, RegistryValueData data)
    {
        if (data.Data is null)
            return null;
        var value = new RegFileValue(name, data.Kind, data.Data);
        return RegFileWriter.IsSupported(value) ? value : null;
    }

    /// <summary>
    /// Writes the keys back without overwriting: missing keys are created, existing values are reported as conflicts.
    /// Every key must lie within the finding (<paramref name="item"/>); for a value finding only that value is accepted.
    /// <paramref name="handled"/> holds the keys and values already handled in this restore (overlapping findings are
    /// reported once, not as conflicts with themselves).
    /// </summary>
    public void Restore(IReadOnlyList<RegFileKey> keys, BackupItem item, RestoreLog log, HashSet<string> handled)
    {
        foreach (var key in keys)
        {
            if (!IsWithin(key, item))
            {
                log.Error(key.Path, "outside of the finding");
                continue;
            }

            try
            {
                if (!reg.KeyExists(key.Path, View))
                {
                    reg.CreateKey(key.Path, View);
                    if (handled.Add(key.Path))
                        log.Restored(key.Path);
                }
                else if (!reg.CanRead(key.Path, View))
                {
                    log.Error(key.Path, "access denied");
                    continue;
                }

                var existing = reg.GetTypedValues(key.Path, View);
                foreach (var value in key.Values)
                {
                    var label = $"{key.Path} [{(value.Name.Length == 0 ? "@" : value.Name)}]";
                    if (!handled.Add(label))
                        continue;
                    if (existing.ContainsKey(value.Name))
                    {
                        log.Conflict(label);
                        continue;
                    }

                    try
                    {
                        reg.SetValue(key.Path, value.Name, value.Kind, value.Data, View);
                        log.Restored(label);
                    }
                    catch (Exception ex)
                    {
                        log.Error(label, ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                log.Error(key.Path, ex.Message);
            }
        }
    }

    private static bool IsWithin(RegFileKey key, BackupItem item)
    {
        var root = item.Path.Trim('\\');
        var path = key.Path.Trim('\\');
        if (item.Kind == LeftoverKind.RegistryValue)
        {
            return path.Equals(root, StringComparison.OrdinalIgnoreCase)
                   && key.Values.All(v => v.Name.Equals(item.ValueName ?? "", StringComparison.OrdinalIgnoreCase));
        }
        return path.Equals(root, StringComparison.OrdinalIgnoreCase)
               || path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
