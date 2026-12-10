using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Fakes;

/// <summary>
/// Recording <see cref="IServiceControl"/>: every call is written to <see cref="Log"/> (<c>stop &lt;name&gt;</c>,
/// <c>delete-service &lt;name&gt;</c>). <see cref="FailStop"/> makes <see cref="Stop"/> throw; <see cref="Delete"/> reports
/// <see cref="ServiceDeleteStatus.NotFound"/> for <see cref="Missing"/>, <see cref="ServiceDeleteStatus.MarkedForDelete"/>
/// for <see cref="MarkedForDelete"/>, otherwise <see cref="ServiceDeleteStatus.Deleted"/>.
/// </summary>
public sealed class FakeServiceControl : IServiceControl
{
    public List<string>? Log { get; set; }

    public HashSet<string> FailStop { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Missing { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> MarkedForDelete { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Stop(string name)
    {
        Log?.Add($"stop {name}");
        if (FailStop.Contains(name))
            throw new InvalidOperationException("fake: Zeitüberschreitung");
    }

    public ServiceDeleteStatus Delete(string name)
    {
        Log?.Add($"delete-service {name}");
        return Missing.Contains(name) ? ServiceDeleteStatus.NotFound
            : MarkedForDelete.Contains(name) ? ServiceDeleteStatus.MarkedForDelete
            : ServiceDeleteStatus.Deleted;
    }
}
