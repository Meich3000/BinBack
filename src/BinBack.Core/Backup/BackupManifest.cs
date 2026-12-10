using System.Text.Json;
using System.Text.Json.Serialization;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.Core.Backup;

/// <summary>
/// Resource keys for <see cref="BackupItem.FailureReason"/> / <see cref="BackupFileEntry.FailureReason"/> (why a
/// finding or file is not, or not completely, in the backup — spec 7.5 "ohne Sicherung").
/// </summary>
public static class BackupFailureReasons
{
    /// <summary>The key, value, file or task does not exist (nothing to back up).</summary>
    public const string NotFound = "backup.notFound";

    /// <summary>A key, folder or file could not be read (access denied).</summary>
    public const string AccessDenied = "backup.accessDenied";

    /// <summary>A file is locked by another process (sharing violation) — typical for files in use.</summary>
    public const string Locked = "backup.locked";

    /// <summary>Any other read error.</summary>
    public const string ReadError = "backup.readError";

    /// <summary>A registry value whose type or data cannot be saved and restored exactly (REG_LINK, unreadable, …).</summary>
    public const string UnsupportedValue = "backup.unsupportedValue";

    /// <summary>A junction/symbolic link (or other reparse point) whose target cannot be read; it cannot be recreated.</summary>
    public const string ReparseTargetUnknown = "backup.reparseTargetUnknown";

    /// <summary>The scheduled task's XML could not be exported.</summary>
    public const string TaskExportFailed = "backup.taskExportFailed";

    /// <summary>
    /// I2: a junction/symbolic link on the way to the finding differs from what the scan recorded (e.g. a folder was
    /// swapped for a junction after the search). Nothing is read; the finding is never deleted.
    /// </summary>
    public const string ChangedSinceScan = "backup.changedSinceScan";
}

/// <summary>
/// <c>manifest.json</c> of one backup folder (UTF-8, enums as names). It is written last, so a folder without a
/// valid manifest is an incomplete backup and ignored by <see cref="BackupService.List"/>.
/// </summary>
public sealed record BackupManifest
{
    public const int CurrentFormatVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public int FormatVersion { get; init; } = CurrentFormatVersion;

    /// <summary>The program name as given (unsanitized).</summary>
    public string ProgramName { get; init; } = "";

    public DateTime CreatedUtc { get; init; }

    /// <summary>One entry per backed-up finding (InfoOnly findings are never deleted and therefore not listed).</summary>
    public IReadOnlyList<BackupItem> Items { get; init; } = [];

    public string Serialize() => JsonSerializer.Serialize(this, Options);

    /// <summary>Null if the text is not a manifest of a supported format version.</summary>
    public static BackupManifest? Deserialize(string json)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<BackupManifest>(json, Options);
            return manifest is { FormatVersion: CurrentFormatVersion, ProgramName: not null, Items: not null }
                   && manifest.Items.All(i => i is { Path: not null, ReasonKey: not null })
                ? manifest
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// One finding in the backup. <see cref="BackedUp"/> = false means the finding is not (completely) restorable — the
/// deletion step must not delete it without the user's separate confirmation; <see cref="FailureReason"/> says why
/// (<see cref="BackupFailureReasons"/>). Exactly one of <see cref="RegFile"/>, <see cref="TaskFile"/>,
/// <see cref="ZipEntry"/> is set when something was saved (paths relative to the backup folder, <c>/</c>-separated).
/// </summary>
public sealed record BackupItem
{
    public LeftoverKind Kind { get; init; }

    /// <summary>Original absolute path (registry key with hive prefix, task path or file system path).</summary>
    public string Path { get; init; } = "";

    public string? ValueName { get; init; }

    public Confidence Confidence { get; init; }

    public string ReasonKey { get; init; } = "";

    public bool BackedUp { get; init; }

    public string? FailureReason { get; init; }

    /// <summary>The finding itself is a junction/symbolic link (not followed; only the link is recorded).</summary>
    public bool ReparsePoint { get; init; }

    public string? LinkTarget { get; init; }

    /// <summary>Registry findings: <c>reg/0001.reg</c>.</summary>
    public string? RegFile { get; init; }

    /// <summary>Scheduled tasks: <c>tasks/0001.xml</c> (UTF-16 with BOM, as exported).</summary>
    public string? TaskFile { get; init; }

    /// <summary>File system findings: entry name in <c>files.zip</c> (a folder ends with <c>/</c>).</summary>
    public string? ZipEntry { get; init; }

    /// <summary>File system findings: the finding and everything below it, in walk order (folders before contents).</summary>
    public IReadOnlyList<BackupFileEntry>? Files { get; init; }

    /// <summary>Service findings: the configuration from the service key (spec 7.5).</summary>
    public ServiceConfig? Service { get; init; }

    /// <summary>
    /// File system findings: junctions/symbolic links on the way to the finding's folder at backup time (R40). Restore
    /// follows a link only if it is listed here with the same target; null = none.
    /// </summary>
    public IReadOnlyList<ReparseAncestor>? ReparseAncestors { get; init; }
}

/// <summary>One file, folder or reparse point of a file system finding.</summary>
public sealed record BackupFileEntry
{
    public string Path { get; init; } = "";

    public bool IsDirectory { get; init; }

    public FileAttributes Attributes { get; init; }

    public DateTime? LastWriteTimeUtc { get; init; }

    public long? Length { get; init; }

    /// <summary>Files: content is in the ZIP. Folders: listed completely. Reparse points: target known.</summary>
    public bool BackedUp { get; init; }

    public string? FailureReason { get; init; }

    /// <summary>Files only, and only if <see cref="BackedUp"/>.</summary>
    public string? ZipEntry { get; init; }

    public bool ReparsePoint { get; init; }

    public string? LinkTarget { get; init; }
}

/// <summary>Service configuration read from <c>HKLM\SYSTEM\CurrentControlSet\Services\&lt;Name&gt;</c>.</summary>
public sealed record ServiceConfig(string Name, string? ImagePath, int? StartType, IReadOnlyList<string>? DependOnService);
