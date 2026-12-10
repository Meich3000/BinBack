using BinBack.Core.Uninstall;

namespace BinBack.Core.Tests.Uninstall;

public class ExitCodeInterpreterTests
{
    [Theory]
    [InlineData(0, true, false, false)]
    [InlineData(3010, true, true, false)]
    [InlineData(1641, true, true, false)]
    [InlineData(1602, false, false, true)]
    [InlineData(1605, false, false, false)]
    [InlineData(1, false, false, false)]
    [InlineData(null, false, false, false)]
    public void ExitCodes(int? code, bool success, bool reboot, bool cancelled)
    {
        Assert.Equal(success, ExitCodeInterpreter.IsSuccess(code));
        Assert.Equal(reboot, ExitCodeInterpreter.RequiresReboot(code));
        Assert.Equal(cancelled, ExitCodeInterpreter.IsCancelled(code));
    }
}
