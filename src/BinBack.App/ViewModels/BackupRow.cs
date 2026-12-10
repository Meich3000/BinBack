using System.Globalization;
using System.IO;
using BinBack.Core.Backup;

namespace BinBack.App.ViewModels;

/// <summary>One backup in the history list: program, date, number of entries and (if known) the saved file size.</summary>
public sealed class BackupRow
{
    public BackupRow(BackupSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        Set = set;
        var sizes = set.Manifest.Items
            .SelectMany(i => i.Files ?? [])
            .Where(f => f is { IsDirectory: false, ReparsePoint: false, BackedUp: true, Length: not null })
            .Select(f => f.Length!.Value)
            .ToList();
        SizeBytes = sizes.Count > 0 ? sizes.Sum() : null;
    }

    public BackupSet Set { get; }

    public string ProgramName => Set.Manifest.ProgramName;

    /// <summary>When the backup was made (manifest, UTC) in local time.</summary>
    public DateTime CreatedLocal => DateTime.SpecifyKind(Set.Manifest.CreatedUtc, DateTimeKind.Utc).ToLocalTime();

    public string DateText => CreatedLocal.ToString("g", CultureInfo.CurrentCulture);

    /// <summary>Backed-up findings (registry keys/values, files/folders, services, tasks).</summary>
    public int ItemCount => Set.Manifest.Items.Count;

    /// <summary>Sum of the saved file sizes; null if the backup contains no files with a known size.</summary>
    public long? SizeBytes { get; }

    public string SizeText => SizeBytes is { } bytes ? ProgramRow.FormatSize(Math.Max(1, (bytes + 1023) / 1024)) : "–";

    public string FolderName => Path.GetFileName(Set.Folder);

    /// <summary>One line for dialogs: program, date and folder.</summary>
    internal string Describe() => $"{ProgramName} – {DateText} – {Set.Folder}";
}
