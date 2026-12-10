using System.Globalization;
using System.Reflection;
using BinBack.App.Resources;
using BinBack.App.Services;
using BinBack.Core.Backup;
using BinBack.Core.Msi;
using BinBack.Core.Scan;
using BinBack.Core.Uninstall;

namespace BinBack.App.Tests;

public class ReasonTextsTests
{
    public static TheoryData<string> AllReasonKeys()
    {
        var data = new TheoryData<string>();
        foreach (var key in Constants(typeof(ScanReasonKeys)).Concat(Constants(typeof(MsiReasonKeys)))
                     .Concat(Constants(typeof(BackupFailureReasons))).Append(ForcedRemovalPlanner.UninstallKeyReason))
            data.Add(key);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllReasonKeys))]
    public void Every_reason_key_has_english_and_german_text(string reasonKey)
    {
        var resourceKey = ReasonTexts.ResourceKey(reasonKey);
        var english = Strings.ResourceManager.GetResourceSet(CultureInfo.InvariantCulture, true, false)!.GetString(resourceKey);
        var german = Strings.ResourceManager.GetResourceSet(CultureInfo.GetCultureInfo("de"), true, false)!.GetString(resourceKey);

        Assert.False(string.IsNullOrWhiteSpace(english), $"EN missing: {resourceKey}");
        Assert.False(string.IsNullOrWhiteSpace(german), $"DE missing: {resourceKey}");
        Assert.NotEqual(english, german);
    }

    [Fact]
    public void Unknown_reason_key_falls_back_to_the_key()
    {
        Assert.Equal("scan.somethingNew", ReasonTexts.For("scan.somethingNew"));
        Assert.Equal(Strings.Reason_scan_inInstallFolder, ReasonTexts.For(ScanReasonKeys.InInstallFolder));
    }

    private static IEnumerable<string> Constants(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!);
}
