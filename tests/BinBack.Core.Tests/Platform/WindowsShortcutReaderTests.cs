using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Platform;

/// <summary>Read-only smoke test: reads the existing shortcuts of the common Start menu, never modifies them.</summary>
public class WindowsShortcutReaderTests
{
    [Fact]
    public void GetTarget_on_this_machine_does_not_throw()
    {
        var reader = new WindowsShortcutReader();
        var startMenu = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint, // e.g. the localized compatibility junction "Programme"
        };
        var links = Directory.Exists(startMenu)
            ? Directory.EnumerateFiles(startMenu, "*.lnk", options).Take(20).ToList()
            : [];

        var targets = links.Select(reader.GetTarget).ToList();

        Assert.Null(reader.GetTarget(Path.Join(Path.GetTempPath(), $"{Guid.NewGuid():N}.lnk")));
        if (links.Count > 0)
            Assert.Contains(targets, t => t is not null);
    }
}
