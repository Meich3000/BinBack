using System.Windows.Media;

namespace BinBack.App.Services;

/// <summary>Program icons from the <c>DisplayIcon</c> registry value.</summary>
public interface IIconProvider
{
    /// <summary>
    /// The icon for a <c>DisplayIcon</c> value (<c>path[,index]</c>, optionally quoted) as a FROZEN image (usable on any
    /// thread), or null (caller shows the default glyph). Blocking file I/O: call off the UI thread. Never throws.
    /// </summary>
    ImageSource? Load(string? displayIcon);
}
