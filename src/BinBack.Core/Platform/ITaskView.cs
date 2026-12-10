namespace BinBack.Core.Platform;

/// <summary>One scheduled task.</summary>
/// <param name="Path">Full task path, e.g. <c>\Vendor\Updater</c>.</param>
/// <param name="ActionExecutables">The <c>Path</c> of every exec action (raw: may be quoted or contain variables).</param>
/// <param name="UserId">
/// The account the task runs as (principal <c>UserId</c>), translated to a SID string where possible (e.g.
/// <c>S-1-5-21-…-1001</c>, <c>S-1-5-18</c>); the raw value if it cannot be translated; null if the task has none.
/// R37: user variables in the actions are resolved for the session user only if this equals the session SID.
/// </param>
public sealed record TaskInfo(string Path, IReadOnlyList<string> ActionExecutables, string? UserId = null);

/// <summary>The scheduled tasks of all folders, plus XML export/import for backup and restore.</summary>
public interface ITaskView
{
    /// <summary>All tasks visible to this process. Never throws; failures yield fewer entries.</summary>
    IReadOnlyList<TaskInfo> List();

    /// <summary>The registration XML of the task at <paramref name="path"/>; null if missing or unreadable. Never throws.</summary>
    string? ExportXml(string path);

    /// <summary>
    /// Registers a new task at <paramref name="path"/> from <paramref name="xml"/>. Never replaces an existing task:
    /// returns false if one exists or registration fails. Never throws.
    /// </summary>
    bool ImportXml(string path, string xml);

    /// <summary>
    /// Deletes the task at <paramref name="path"/> (full path, e.g. <c>\Vendor\Updater</c>). True if it does not exist
    /// afterwards (deleted, or there was none); false if it could not be deleted or the path is invalid. Never throws.
    /// </summary>
    bool Delete(string path);
}
