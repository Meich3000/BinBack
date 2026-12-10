using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Fakes;

/// <summary>In-memory <see cref="IServiceView"/>; <see cref="Throw"/> simulates a failing location.</summary>
public sealed class FakeServiceView : IServiceView
{
    private readonly List<ServiceInfo> _services = [];

    public Exception? Throw { get; set; }

    public FakeServiceView Add(string name, string imagePath, bool isDriver = false)
    {
        _services.Add(new ServiceInfo(name, imagePath, isDriver));
        return this;
    }

    public IReadOnlyList<ServiceInfo> List() => Throw is null ? _services : throw Throw;
}
