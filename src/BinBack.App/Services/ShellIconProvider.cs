using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BinBack.App.Services;

/// <summary>
/// <see cref="IIconProvider"/> over <c>ExtractIconExW</c> (.exe/.dll/.ico). Only local fixed-drive paths are touched:
/// a path with a non-machine variable (this elevated process may run under another account, R51), a UNC/device path
/// or a path on a network/removable/optical drive yields null — such paths could block on the network or leak the
/// account's NTLM credentials to a remote host.
/// </summary>
public sealed class ShellIconProvider : IIconProvider
{
    public ImageSource? Load(string? displayIcon)
    {
        try
        {
            if (!TryParse(displayIcon, out var rawPath, out var index) || !TryGetLocalPath(rawPath, out var path))
                return null;
            return Extract(path, index);
        }
        catch (Exception)
        {
            return null; // icon is cosmetic: any failure shows the default glyph
        }
    }

    /// <summary>Splits <c>"C:\x.exe",2</c>, <c>C:\x.exe,-101</c> or <c>C:\x.ico</c> into path and icon index.</summary>
    internal static bool TryParse(string? displayIcon, out string path, out int index)
    {
        path = "";
        index = 0;
        var text = displayIcon?.Trim();
        if (string.IsNullOrEmpty(text))
            return false;

        string rest;
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            if (end < 0)
                return false;
            path = text[1..end];
            rest = text[(end + 1)..].Trim();
        }
        else
        {
            var comma = text.LastIndexOf(',');
            if (comma >= 0 && int.TryParse(text[(comma + 1)..].Trim(), NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out _))
            {
                path = text[..comma].Trim();
                rest = text[comma..];
            }
            else
            {
                path = text;
                rest = "";
            }
        }

        if (rest.Length > 0)
        {
            if (rest[0] != ',' || !int.TryParse(rest[1..].Trim(), NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out index))
                return false;
        }
        return path.Length > 0;
    }

    /// <summary>Machine variables expanded; true only for a fully qualified path on a local fixed drive.</summary>
    internal static bool TryGetLocalPath(string rawPath, out string path) =>
        LocalPaths.TryNormalizeOnLocalFixedDrive(rawPath, out path) && File.Exists(path);

    private static BitmapSource? Extract(string path, int index)
    {
        var large = new IntPtr[1];
        var small = new IntPtr[1];
        try
        {
            if (ExtractIconExW(path, index, large, small, 1) is 0 or uint.MaxValue)
                return null;

            var handle = large[0] != IntPtr.Zero ? large[0] : small[0];
            if (handle == IntPtr.Zero)
                return null;

            var bitmap = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            if (!bitmap.CanFreeze)
                return null;
            bitmap.Freeze(); // created on a pool thread: frozen so the UI thread may use it
            return bitmap;
        }
        finally
        {
            foreach (var icon in new[] { large[0], small[0] })
            {
                if (icon != IntPtr.Zero)
                    DestroyIcon(icon);
            }
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string file, int iconIndex, IntPtr[] largeIcons, IntPtr[] smallIcons, uint icons);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
