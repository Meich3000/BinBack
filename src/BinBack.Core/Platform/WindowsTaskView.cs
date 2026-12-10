using System.Security.Principal;
using Microsoft.Win32.TaskScheduler;

namespace BinBack.Core.Platform;

/// <summary>
/// <see cref="ITaskView"/> over the local Task Scheduler (NuGet <c>TaskScheduler</c>,
/// <see cref="TaskService"/>): every folder recursively, the <see cref="ExecAction.Path"/> of every exec action and the
/// principal's <c>UserId</c> translated to a SID (<see cref="TaskInfo.UserId"/>).
/// </summary>
/// <remarks>
/// <see cref="List"/> and <see cref="ExportXml"/> are read-only; <see cref="ImportXml"/> only creates new tasks;
/// <see cref="Delete"/> deletes one task. The Task Scheduler COM API throws a variety of exception types for corrupt or inaccessible tasks
/// (COMException, FileNotFoundException, UnauthorizedAccessException, …); a failing task or folder is skipped and a
/// failing connection yields an empty list.
/// </remarks>
public sealed class WindowsTaskView : ITaskView
{
    public IReadOnlyList<TaskInfo> List()
    {
        var result = new List<TaskInfo>();
        var sids = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase); // account lookups can be slow
        try
        {
            using var service = new TaskService();
            var pending = new Stack<TaskFolder>();
            pending.Push(service.RootFolder);
            while (pending.Count > 0)
            {
                using var folder = pending.Pop();
                AddTasks(folder, result, sids);
                try
                {
                    foreach (var sub in folder.SubFolders)
                        pending.Push(sub);
                }
                catch (Exception)
                {
                    // folder not enumerable: skip its subfolders
                }
            }
        }
        catch (Exception)
        {
            return []; // service unavailable
        }
        return result;
    }

    public string? ExportXml(string path)
    {
        try
        {
            using var service = new TaskService();
            using var task = service.GetTask(path);
            return task?.Xml;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Registers with <see cref="TaskCreation.Create"/> (fails if the task exists) under the principal stored in the
    /// XML. Tasks that need a stored password (<see cref="TaskLogonType.Password"/>) cannot be re-registered and
    /// yield false.
    /// </summary>
    public bool ImportXml(string path, string xml)
    {
        try
        {
            using var service = new TaskService();
            using (var existing = service.GetTask(path))
            {
                if (existing is not null)
                    return false;
            }

            using var definition = service.NewTask();
            definition.XmlText = xml;
            var principal = definition.Principal;
            var account = principal.LogonType == TaskLogonType.Group ? principal.GroupId : principal.UserId;
            using var registered = service.RootFolder.RegisterTaskDefinition(
                path, definition, TaskCreation.Create, string.IsNullOrWhiteSpace(account) ? null : account, null,
                principal.LogonType);
            return registered is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes through the task's folder (<see cref="TaskFolder.DeleteTask"/>) and checks that it is gone. A missing task
    /// or task folder counts as deleted.
    /// </summary>
    public bool Delete(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('\\') || path.EndsWith('\\'))
            return false;
        try
        {
            using var service = new TaskService();
            using (var task = Find(service, path))
            {
                if (task is null)
                    return true;
                using var folder = task.Folder;
                folder.DeleteTask(task.Name, exceptionOnNotExists: false);
            }
            using var remaining = Find(service, path);
            return remaining is null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The task, or null if it or its folder does not exist (other errors propagate).</summary>
    private static Microsoft.Win32.TaskScheduler.Task? Find(TaskService service, string path)
    {
        try
        {
            return service.GetTask(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The account as SID string; the raw value if it cannot be translated; null if empty.</summary>
    private static string? ToSid(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return null;

        var account = userId.Trim();
        try
        {
            return account.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)
                ? new SecurityIdentifier(account).Value
                : new NTAccount(account).Translate(typeof(SecurityIdentifier)).Value;
        }
        catch (Exception)
        {
            return account; // not translatable: never equal to the session SID
        }
    }

    private static void AddTasks(TaskFolder folder, List<TaskInfo> result, Dictionary<string, string?> sids)
    {
        try
        {
            foreach (var task in folder.Tasks)
            {
                using (task)
                {
                    try
                    {
                        var executables = task.Definition.Actions
                            .OfType<ExecAction>()
                            .Select(a => a.Path)
                            .Where(p => !string.IsNullOrWhiteSpace(p))
                            .ToList();
                        var userId = task.Definition.Principal.UserId?.Trim() ?? "";
                        if (!sids.TryGetValue(userId, out var sid))
                            sids[userId] = sid = ToSid(userId);
                        result.Add(new TaskInfo(task.Path, executables, sid));
                    }
                    catch (Exception)
                    {
                        // corrupt or inaccessible task: skip
                    }
                }
            }
        }
        catch (Exception)
        {
            // folder's tasks not enumerable: skip
        }
    }
}
