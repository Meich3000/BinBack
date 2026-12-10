using BinBack.App.Services;

namespace BinBack.App.Tests;

public class ShellIconProviderTests
{
    [Theory]
    [InlineData(@"C:\Apps\x.exe", @"C:\Apps\x.exe", 0)]
    [InlineData(@"C:\Apps\x.exe,2", @"C:\Apps\x.exe", 2)]
    [InlineData(@"C:\Apps\x.exe, -101", @"C:\Apps\x.exe", -101)]
    [InlineData(@"""C:\Program Files\A, B\x.exe"",3", @"C:\Program Files\A, B\x.exe", 3)]
    [InlineData(@"""C:\Program Files\x.ico""", @"C:\Program Files\x.ico", 0)]
    [InlineData(@"C:\A,B\x.ico", @"C:\A,B\x.ico", 0)]
    public void Parses_path_and_index(string displayIcon, string expectedPath, int expectedIndex)
    {
        Assert.True(ShellIconProvider.TryParse(displayIcon, out var path, out var index));
        Assert.Equal(expectedPath, path);
        Assert.Equal(expectedIndex, index);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"""C:\unterminated.exe")]
    [InlineData(@"""C:\x.exe"",abc")]
    public void Rejects_unparseable_values(string? displayIcon)
    {
        Assert.False(ShellIconProvider.TryParse(displayIcon, out _, out _));
    }

    [Theory]
    [InlineData(@"\\server\share\app.exe")] // UNC: would touch the network / leak NTLM
    [InlineData(@"//server/share/app.exe")]
    [InlineData(@"\\?\UNC\server\share\app.exe")]
    [InlineData(@"\\?\C:\Windows\explorer.exe")]
    [InlineData(@"%APPDATA%\app\app.exe")] // user variable: not this process's account
    [InlineData(@"%LOCALAPPDATA%\app.exe")]
    [InlineData(@"app.exe")]
    [InlineData(@"C:app.exe")]
    public void Never_touches_network_user_or_relative_paths(string rawPath)
    {
        Assert.False(ShellIconProvider.TryGetLocalPath(rawPath, out _));
    }

    [Fact]
    public void Accepts_existing_file_on_local_fixed_drive_with_machine_variable()
    {
        Assert.True(ShellIconProvider.TryGetLocalPath(@"%SystemRoot%\explorer.exe", out var path));
        Assert.EndsWith(@"\explorer.exe", path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Missing_file_yields_no_path()
    {
        Assert.False(ShellIconProvider.TryGetLocalPath($@"C:\BinBack.Tests\{Guid.NewGuid():N}\missing.exe", out _));
    }
}
