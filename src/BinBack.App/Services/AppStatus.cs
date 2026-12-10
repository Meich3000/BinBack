namespace BinBack.App.Services;

/// <summary>Startup state shared by the pages.</summary>
public sealed class AppStatus
{
    /// <summary>
    /// False if the data folders (<c>%ProgramData%\BinBack\Backups</c>/<c>Logs</c>) failed the safety check at
    /// startup (R38). Every action that needs a backup must then stay disabled (nothing is deleted without a backup).
    /// </summary>
    public bool BackupAvailable { get; init; } = true;

    /// <summary>Why backups are unavailable (message of the startup check); null if <see cref="BackupAvailable"/>.</summary>
    public string? BackupProblem { get; init; }
}
