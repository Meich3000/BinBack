using BinBack.App.Services;

namespace BinBack.App.Tests;

public class LicenseTextsTests
{
    [Fact]
    public void Exe_carries_the_gpl_and_every_third_party_notice()
    {
        var text = LicenseTexts.Load();

        Assert.Contains("GNU GENERAL PUBLIC LICENSE", text, StringComparison.Ordinal);
        Assert.Contains("Copyright (C) 2026 Meich3000", text, StringComparison.Ordinal);
        foreach (var holder in new[]
                 {
                     "Leszek Pomianowski", ".NET Foundation and Contributors", "Microsoft Corporation", "Tatham Oddie",
                     "Testably", "David Hall", "VirtualizingWrapPanel",
                 })
            Assert.Contains(holder, text, StringComparison.Ordinal);
        foreach (var name in LicenseTexts.ResourceNames)
            Assert.Contains($"===== {name["Licenses/".Length..]} =====", text, StringComparison.Ordinal);
    }
}
