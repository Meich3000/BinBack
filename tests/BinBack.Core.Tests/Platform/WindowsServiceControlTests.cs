using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Platform;

/// <summary>
/// Against the real Service Control Manager with a service name that does not exist only: no real service is stopped
/// or deleted.
/// </summary>
public class WindowsServiceControlTests
{
    private readonly string _missing = $"BinBack.Tests.{Guid.NewGuid():N}";
    private readonly WindowsServiceControl _control = new();

    [Fact]
    public void A_missing_service_needs_no_stop_and_reports_not_found_on_delete()
    {
        _control.Stop(_missing);

        Assert.Equal(ServiceDeleteStatus.NotFound, _control.Delete(_missing));
    }

    [Fact]
    public void Invalid_service_names_are_rejected_before_any_call()
    {
        Assert.Throws<ArgumentException>(() => _control.Stop(""));
        Assert.Throws<ArgumentException>(() => _control.Delete(@"Foo\Bar"));
    }
}
