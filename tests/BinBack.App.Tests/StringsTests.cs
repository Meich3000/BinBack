using System.Collections;
using System.Globalization;
using BinBack.App.Resources;

namespace BinBack.App.Tests;

public class StringsTests
{
    [Fact]
    public void German_resources_cover_exactly_the_english_keys()
    {
        var english = Keys(CultureInfo.InvariantCulture);
        var german = Keys(CultureInfo.GetCultureInfo("de"));

        Assert.NotEmpty(english);
        Assert.Equal(english, german);
    }

    [Fact]
    public void German_and_english_texts_are_selected_by_ui_culture()
    {
        Assert.Equal("Systemeinträge anzeigen", Strings.ResourceManager.GetString("ShowSystemEntries", CultureInfo.GetCultureInfo("de-DE")));
        Assert.Equal("Show system entries", Strings.ResourceManager.GetString("ShowSystemEntries", CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("Show system entries", Strings.ResourceManager.GetString("ShowSystemEntries", CultureInfo.GetCultureInfo("fr-FR")));
    }

    private static SortedSet<string> Keys(CultureInfo culture)
    {
        var set = Strings.ResourceManager.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
        Assert.NotNull(set);
        return new SortedSet<string>(set.Cast<DictionaryEntry>().Select(e => (string)e.Key), StringComparer.Ordinal);
    }
}
