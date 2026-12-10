using Microsoft.Win32;
using BinBack.Core.Model;

namespace BinBack.Core.Platform;

/// <summary>
/// Registry access. Paths are always fully qualified with a hive prefix (case-insensitive):
/// "HKLM\SOFTWARE\...", "HKCU\...", "HKU\S-1-5-21-...\Software\...", "HKCR\...".
/// Missing keys yield empty results; deleting missing keys or values is a no-op.
/// Unknown hive prefixes and deleting a bare hive root throw <see cref="ArgumentException"/>.
/// <para>
/// Access denied: an existing key that cannot be opened for reading reports <see cref="KeyExists"/> = true,
/// <see cref="CanRead"/> = false, and empty <see cref="GetValues"/>/<see cref="GetSubKeyNames"/>.
/// Callers must check <see cref="CanRead"/> before treating a key as empty.
/// </para>
/// </summary>
public interface IRegistryView
{
    bool KeyExists(string path, RegArch view);

    /// <summary>True = key exists and can be opened for reading; false = key missing or access denied.</summary>
    bool CanRead(string path, RegArch view);

    IReadOnlyList<string> GetSubKeyNames(string path, RegArch view);

    /// <summary>Name → string|int|long|byte[]|string[] (null if unreadable). The default value is under "".</summary>
    IReadOnlyDictionary<string, object?> GetValues(string path, RegArch view);

    /// <summary>
    /// Deletes the key and everything below it. R44: registry symbolic links are never followed — not the key itself
    /// (a link is deleted as the link) and not inside the tree (a link below it is deleted as the link, its target stays).
    /// Throws if a key cannot be deleted (e.g. access denied); keys already deleted stay deleted.
    /// </summary>
    void DeleteKeyTree(string path, RegArch view);

    /// <summary>
    /// Deletes the key itself (with its values) only if it has no subkeys — never recursively. A key with subkeys →
    /// <see cref="IOException"/>; missing → no-op. The key is not followed if it is a registry symbolic link.
    /// </summary>
    void DeleteKey(string path, RegArch view);

    /// <summary>Deletes one value. A key that is a registry symbolic link is refused (<see cref="IOException"/>).</summary>
    void DeleteValue(string path, string name, RegArch view);

    /// <summary>
    /// True if the key at <paramref name="path"/> itself is a registry symbolic link (it is opened without following
    /// it; the keys above it are opened normally). False if it is no link, is missing, or is a hive root. Throws
    /// (<see cref="UnauthorizedAccessException"/>, <see cref="System.Security.SecurityException"/>,
    /// <see cref="IOException"/>) if this cannot be determined.
    /// </summary>
    bool IsLink(string path, RegArch view);

    /// <summary>
    /// Like <see cref="GetValues"/>, but with the registry type of each value (used for backups). A value whose type
    /// or data cannot be read is returned as (<see cref="RegistryValueKind.Unknown"/>, null). A missing key yields an
    /// empty result; unlike <see cref="GetValues"/>, an existing key that cannot be opened or whose value names cannot
    /// be read throws (<see cref="UnauthorizedAccessException"/>, <see cref="System.Security.SecurityException"/>,
    /// <see cref="IOException"/>) so that a backup never mistakes it for an empty key.
    /// </summary>
    IReadOnlyDictionary<string, RegistryValueData> GetTypedValues(string path, RegArch view);

    /// <summary>
    /// Like <see cref="GetSubKeyNames"/> (used for backups): a missing key yields an empty list, but an existing key
    /// that cannot be opened or whose subkeys cannot be enumerated throws (<see cref="UnauthorizedAccessException"/>,
    /// <see cref="System.Security.SecurityException"/>, <see cref="IOException"/>) instead of looking like a key without
    /// subkeys.
    /// </summary>
    IReadOnlyList<string> GetSubKeyNamesOrThrow(string path, RegArch view);

    /// <summary>Creates the key and all missing parent keys; an existing key is left unchanged.</summary>
    void CreateKey(string path, RegArch view);

    /// <summary>
    /// Writes one value into an existing key (throws <see cref="IOException"/> if the key is missing). Overwrites an
    /// existing value — callers that must not overwrite check <see cref="GetTypedValues"/> first.
    /// <paramref name="kind"/> must be a concrete type (not <see cref="RegistryValueKind.Unknown"/>) and
    /// <paramref name="data"/> its .NET form (see <see cref="RegistryValueData"/>).
    /// </summary>
    void SetValue(string path, string name, RegistryValueKind kind, object data, RegArch view);
}

/// <summary>
/// A registry value with its type. Data: string (String, ExpandString), int (DWord), long (QWord),
/// byte[] (Binary, None), string[] (MultiString). <see cref="RegistryValueKind.Unknown"/> = a type .NET cannot
/// represent (REG_LINK, REG_RESOURCE_LIST, …) or an unreadable value; Data is then not usable for a restore.
/// </summary>
public sealed record RegistryValueData(RegistryValueKind Kind, object? Data);
