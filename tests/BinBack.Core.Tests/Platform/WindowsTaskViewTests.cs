using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Platform;

/// <summary>Read-only smoke test against the local Task Scheduler.</summary>
public class WindowsTaskViewTests
{
    [Fact]
    public void List_on_this_machine_does_not_throw()
    {
        var tasks = new WindowsTaskView().List();

        Assert.NotEmpty(tasks); // every Windows installation has tasks below \Microsoft\Windows
        Assert.All(tasks, t => Assert.StartsWith(@"\", t.Path));
    }

    [Fact]
    public void ExportXml_returns_task_xml_and_null_for_missing_task()
    {
        var view = new WindowsTaskView();
        var task = view.List().First();

        Assert.Contains("<Task", view.ExportXml(task.Path));
        Assert.Null(view.ExportXml($@"\BinBack.Tests\{Guid.NewGuid():N}"));
    }

    [Fact]
    public void Delete_of_a_missing_task_has_nothing_to_do()
    {
        // only a task that does not exist: no real task is ever deleted by a test
        Assert.True(new WindowsTaskView().Delete($@"\BinBack.Tests\{Guid.NewGuid():N}"));
        Assert.False(new WindowsTaskView().Delete("not a task path"));
    }
}
