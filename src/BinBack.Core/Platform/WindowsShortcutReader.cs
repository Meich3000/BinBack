using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace BinBack.Core.Platform;

/// <summary>
/// <see cref="IShortcutReader"/> over the shell's <c>ShellLink</c> COM object (<c>IShellLinkW</c> + <c>IPersistFile</c>).
/// </summary>
/// <remarks>
/// The link is loaded read-only (<c>STGM_READ</c>) and never resolved (<c>IShellLinkW::Resolve</c> could search for
/// a moved target and rewrite the link). <c>GetPath</c> is called with <c>SLGP_RAWPATH</c>, so environment variables
/// stay unexpanded and are resolved by the caller for the session user. Works in STA and MTA (ShellLink is
/// free-threaded/both); the COM object is released after every call. Every exception yields null.
/// </remarks>
public sealed class WindowsShortcutReader : IShortcutReader
{
    private const int StgmRead = 0;
    private const uint SlgpRawPath = 0x4;
    private const int MaxPath = 32768;

    public string? GetTarget(string lnkPath)
    {
        if (string.IsNullOrWhiteSpace(lnkPath) || !File.Exists(lnkPath))
            return null;

        object? link = null;
        try
        {
            link = new ShellLink();
            ((IPersistFile)link).Load(lnkPath, StgmRead);

            var buffer = new StringBuilder(MaxPath);
            var hr = ((IShellLinkW)link).GetPath(buffer, buffer.Capacity, IntPtr.Zero, SlgpRawPath);
            var target = buffer.ToString();
            return hr == 0 && !string.IsNullOrWhiteSpace(target) ? target : null; // S_FALSE: no file-system target
        }
        catch (Exception)
        {
            return null; // M1: one corrupt or exotic link must never abort the scan
        }
        finally
        {
            if (link is not null && Marshal.IsComObject(link))
                Marshal.FinalReleaseComObject(link);
        }
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        [PreserveSig]
        int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int maxPath, IntPtr findData, uint flags);

        // The remaining IShellLinkW methods are never called; they are declared only to keep the vtable layout.
        void GetIDList(out IntPtr idList);
        void SetIDList(IntPtr idList);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int maxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int maxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int maxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder iconPath, int maxIconPath, out int icon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int icon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string relativePath, int reserved);
        void Resolve(IntPtr hwnd, int flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
