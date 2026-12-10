using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Fakes;

/// <summary>
/// In-memory <see cref="ITaskView"/>; <see cref="Throw"/> simulates a failing location.
/// Task XML: <see cref="ExportXml"/> returns the XML stored via <see cref="WithXml"/> or <see cref="ImportXml"/>
/// (null for unknown tasks); <see cref="ImportXml"/> never replaces an existing task and fails while
/// <see cref="FailImport"/> is set. <see cref="Delete"/> removes the task (missing = nothing to do), fails while
/// <see cref="FailDelete"/> is set and writes <c>task &lt;path&gt;</c> to <see cref="Log"/>.
/// </summary>
public sealed class FakeTaskView : ITaskView
{
    private readonly List<TaskInfo> _tasks = [];
    private readonly Dictionary<string, string> _xml = new(StringComparer.OrdinalIgnoreCase);

    public Exception? Throw { get; set; }

    public bool FailImport { get; set; }

    public bool FailDelete { get; set; }

    public List<string>? Log { get; set; }

    public FakeTaskView Add(string path, params string[] actionExecutables)
    {
        _tasks.Add(new TaskInfo(path, actionExecutables));
        return this;
    }

    public FakeTaskView AddAs(string path, string? userId, params string[] actionExecutables)
    {
        _tasks.Add(new TaskInfo(path, actionExecutables, userId));
        return this;
    }

    public FakeTaskView WithXml(string path, string xml)
    {
        _xml[path] = xml;
        return this;
    }

    /// <summary>Removes a task (list entry and XML), as deleting it in Task Scheduler would.</summary>
    public void Remove(string path)
    {
        _tasks.RemoveAll(t => t.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        _xml.Remove(path);
    }

    public IReadOnlyList<TaskInfo> List() => Throw is null ? _tasks : throw Throw;

    public string? ExportXml(string path) => _xml.GetValueOrDefault(path);

    public bool ImportXml(string path, string xml)
    {
        if (FailImport || _xml.ContainsKey(path))
            return false;
        _xml[path] = xml;
        _tasks.Add(new TaskInfo(path, []));
        return true;
    }

    public bool Delete(string path)
    {
        if (FailDelete)
            return false;
        Log?.Add($"task {path}");
        Remove(path);
        return true;
    }
}
