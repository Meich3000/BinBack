using System.IO.Abstractions;
using System.Text;
using BinBack.Core.Platform;

namespace BinBack.Core.Settings;

/// <summary>
/// <see cref="ISettingsStore"/> for <c>%ProgramData%\BinBack\settings.json</c> (R5). The elevated app trusts this
/// file, so it is handled like the backups (R38/R41):
/// <list type="bullet">
/// <item>Save: the folder passes <see cref="ISecureFolder.EnsureSecure"/>; the content goes into a new temp file in the
///   same folder created by <see cref="ISecureFolder.CreateFile"/> (owner Administrators, protected DACL), which then
///   replaces the settings file by a rename (an existing file or link is replaced, never written through).</item>
/// <item>Load: only from a safe folder, and only a file that is no reparse point and is owned by Administrators/SYSTEM
///   (<see cref="ISecureFolder.HasTrustedOwner"/>). Untrusted, unreadable or malformed → <see cref="AppSettings.Default"/>
///   and a log line. A missing file → defaults without a log line.</item>
/// </list>
/// Neither method throws.
/// </summary>
public sealed class SettingsStore(IFileSystem fs, ISecureFolder secureFolder, string filePath, ActionLog log) : ISettingsStore
{
    public const string FileName = "settings.json";

    /// <summary>Larger files are not settings written by this tool.</summary>
    private const long MaxBytes = 64 * 1024;

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public string FilePath { get; } = filePath;

    public AppSettings Load()
    {
        try
        {
            secureFolder.EnsureSecure(Folder());
            if (!fs.File.Exists(FilePath))
                return AppSettings.Default;

            if ((fs.File.GetAttributes(FilePath) & FileAttributes.ReparsePoint) != 0 || !secureFolder.HasTrustedOwner(FilePath))
            {
                log.Write("Einstellungen nicht vertrauenswürdig",
                    $"{FilePath}: Verknüpfung oder nicht im Besitz von Administratoren/SYSTEM – Standardwerte");
                return AppSettings.Default;
            }

            if (fs.FileInfo.New(FilePath).Length <= MaxBytes
                && AppSettings.Deserialize(fs.File.ReadAllText(FilePath, Encoding.UTF8)) is { } settings)
                return settings;

            log.Write("Einstellungen ungültig", $"{FilePath} – Standardwerte");
            return AppSettings.Default;
        }
        catch (Exception ex)
        {
            log.Write("Einstellungen nicht lesbar", $"{FilePath}: {ex.Message} – Standardwerte");
            return AppSettings.Default;
        }
    }

    public bool Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string? temp = null;
        try
        {
            var folder = Folder();
            secureFolder.EnsureSecure(folder);
            temp = fs.Path.Combine(folder, $"{FileName}.{Guid.NewGuid():N}.tmp");
            using (var stream = secureFolder.CreateFile(temp))
                stream.Write(Utf8NoBom.GetBytes(settings.Serialize()));
            fs.File.Move(temp, FilePath, overwrite: true); // rename: replaces the entry itself, never follows it
            temp = null;
            log.Write("Einstellungen gespeichert",
                $"Wiederherstellungspunkt={settings.CreateRestorePoint}, Still={settings.SilentByDefault}");
            return true;
        }
        catch (Exception ex)
        {
            log.Write("Einstellungen nicht gespeichert", $"{FilePath}: {ex.Message}");
            return false;
        }
        finally
        {
            if (temp is not null)
                TryDelete(temp);
        }
    }

    private string Folder() =>
        fs.Path.GetDirectoryName(fs.Path.GetFullPath(FilePath))
        ?? throw new IOException($"'{FilePath}' has no parent folder.");

    private void TryDelete(string path)
    {
        try
        {
            if (fs.File.Exists(path))
                fs.File.Delete(path);
        }
        catch (Exception)
        {
            // best effort: a leftover temp file is never read
        }
    }
}
