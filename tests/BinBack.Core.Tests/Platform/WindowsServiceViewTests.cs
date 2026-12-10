using BinBack.Core.Platform;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Platform;

public class WindowsServiceViewTests
{
    private const string Services = @"HKLM\SYSTEM\CurrentControlSet\Services";

    [Theory]
    [InlineData(@"\SystemRoot\System32\drivers\foo.sys", @"%SystemRoot%\System32\drivers\foo.sys")]
    [InlineData(@"System32\drivers\foo.sys", @"%SystemRoot%\System32\drivers\foo.sys")]
    [InlineData(@"\??\C:\Program Files\Foo\foo.sys", @"C:\Program Files\Foo\foo.sys")]
    [InlineData("\"\\??\\C:\\Program Files\\Foo\\svc.exe\" -run", "\"C:\\Program Files\\Foo\\svc.exe\" -run")]
    [InlineData(@"C:\Program Files\Foo\svc.exe -run", @"C:\Program Files\Foo\svc.exe -run")]
    [InlineData(@"%SystemRoot%\System32\svchost.exe -k netsvcs", @"%SystemRoot%\System32\svchost.exe -k netsvcs")]
    public void ExpandImagePath_resolves_kernel_prefixes(string imagePath, string expected)
    {
        Assert.Equal(expected, WindowsServiceView.ExpandImagePath(imagePath));
    }

    [Fact]
    public void List_reads_image_and_driver_type_fail_safe()
    {
        var reg = new FakeRegistryView()
            .SetValue($@"{Services}\FooSvc", "ImagePath", @"C:\Program Files\Foo\svc.exe")
            .SetValue($@"{Services}\FooSvc", "Type", 0x10)
            .SetValue($@"{Services}\FooDrv", "ImagePath", @"\SystemRoot\System32\drivers\foo.sys")
            .SetValue($@"{Services}\FooDrv", "Type", 1)
            .SetValue($@"{Services}\NoType", "ImagePath", @"C:\Program Files\Foo\x.exe")
            .AddKey($@"{Services}\NoImage");

        var list = new WindowsServiceView(reg).List();

        Assert.Equal(3, list.Count);
        Assert.Contains(new ServiceInfo("FooSvc", @"C:\Program Files\Foo\svc.exe", false), list);
        Assert.Contains(new ServiceInfo("FooDrv", @"%SystemRoot%\System32\drivers\foo.sys", true), list);
        Assert.Contains(new ServiceInfo("NoType", @"C:\Program Files\Foo\x.exe", true), list);
    }

    [Fact]
    public void List_on_this_machine_does_not_throw()
    {
        var list = new WindowsServiceView(new WindowsRegistryView()).List();

        Assert.NotEmpty(list);
        Assert.Contains(list, s => s.IsDriver);
        Assert.Contains(list, s => !s.IsDriver);
    }
}
