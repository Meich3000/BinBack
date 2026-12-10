using System.Diagnostics;
using BinBack.Core.Safety;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Safety;

/// <summary>
/// Integration tests against the real file system. Each test works in its own temp folder containing a directory
/// <c>real</c> and a junction <c>link</c> → <c>real</c> (created with <c>mklink /J</c>, no admin needed);
/// the junction is removed first on cleanup so the recursive delete never traverses it.
/// </summary>
public sealed class WindowsPathResolverTests : IDisposable
{
    private readonly string _root;
    private readonly string _real;
    private readonly string _link;
    private readonly WindowsPathResolver _resolver = new();

    public WindowsPathResolverTests()
    {
        _root = PathNormalizer.Normalize(Path.Join(Path.GetTempPath(), $"BinBack.Tests-{Guid.NewGuid():N}"));
        _real = Path.Join(_root, "real");
        _link = Path.Join(_root, "link");
        Directory.CreateDirectory(Path.Join(_real, "Package Cache"));
        Directory.CreateDirectory(Path.Join(_real, "Vendor"));
        CreateJunction(_link, _real);
    }

    public void Dispose()
    {
        if (Directory.Exists(_link))
            Directory.Delete(_link); // removes only the junction, never the target's contents
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Existing_plain_path_resolves_to_itself()
    {
        Assert.Equal(_real, _resolver.Resolve(_real), ignoreCase: true);
        Assert.Equal(Path.Join(_real, "Vendor"), _resolver.Resolve(Path.Join(_real, "Vendor")), ignoreCase: true);
    }

    [Fact]
    public void Junction_and_paths_below_it_resolve_to_the_target()
    {
        Assert.Equal(_real, _resolver.Resolve(_link), ignoreCase: true);
        Assert.Equal(Path.Join(_real, "Vendor"), _resolver.Resolve(Path.Join(_link, "Vendor")), ignoreCase: true);
    }

    [Fact]
    public void Missing_tail_is_appended_to_the_resolved_existing_prefix()
    {
        Assert.Equal(Path.Join(_real, "missing", "x.dll"), _resolver.Resolve(Path.Join(_link, "missing", "x.dll")),
            ignoreCase: true);
    }

    [Fact]
    public void Path_on_a_missing_drive_is_returned_unchanged()
    {
        var missingDrive = Enumerable.Range('D', 23).Select(c => $@"{(char)c}:\")
            .FirstOrDefault(d => !Directory.Exists(d));
        if (missingDrive is null)
            return;

        var path = $@"{missingDrive}Foo\Bar";
        Assert.Equal(path, _resolver.Resolve(path));
    }

    [Fact]
    public void ProtectionRules_protect_a_root_reached_through_a_real_junction()
    {
        var rules = new ProtectionRules(new FakeKnownFolders { ProgramData = _real }, _resolver);

        Assert.True(rules.IsProtectedPath(_real));
        Assert.True(rules.IsProtectedPath(_link));
        Assert.True(rules.IsProtectedPath(Path.Join(_link, "Package Cache")));
        Assert.False(rules.IsProtectedPath(Path.Join(_link, "Vendor")));
        Assert.False(rules.IsProtectedPath(Path.Join(_link, "Package Cache", "{GUID}")));
    }

    [Fact]
    public void Default_ProtectionRules_constructor_resolves_links()
    {
        var rules = new ProtectionRules(new FakeKnownFolders { ProgramData = _real });

        Assert.True(rules.IsProtectedPath(Path.Join(_link, "Package Cache")));
    }

    private static void CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0 && Directory.Exists(link), $"mklink /J failed: {process.StandardError.ReadToEnd()}");
    }
}
