using BinBack.Core;

namespace BinBack.Core.Tests;

public class SmokeTests
{
    [Fact]
    public void Solution_builds()
    {
        Assert.Equal("BinBack.Core", typeof(CoreAssembly).Assembly.GetName().Name);
    }
}
