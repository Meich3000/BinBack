using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.App.Services;

/// <summary>
/// <see cref="IShellLauncher"/> over <c>explorer.exe</c> and <c>regedit.exe</c> from the Windows folder (derived from
/// <see cref="IMachineEnvironment.System32"/>, never from the process environment or PATH). Processes are started with
/// <c>UseShellExecute = false</c> and the path as a single <see cref="ProcessStartInfo.ArgumentList"/> entry — no shell
/// execution of registry-supplied paths.
/// </summary>
public sealed class WindowsShellLauncher(IMachineEnvironment machine, IRegistryView registry) : IShellLauncher
{
    /// <summary>Regedit's own "last opened key" (of the account running Regedit — this elevated process's user).</summary>
    public const string RegeditAppletKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Applets\Regedit";

    public const string LastKeyValueName = "LastKey";

    public string? ResolveOpenableFolder(string? installLocation)
    {
        try
        {
            // R56: explorer.exe parses ',' as an option separator (/select,…, /root,…) even inside one argument — a folder
            // name with a comma could make the elevated tool open a different item, so such folders are not offered.
            if (installLocation is null || installLocation.Contains(',')
                || !LocalPaths.TryNormalizeOnLocalFixedDrive(installLocation, out var folder) || folder.Contains(','))
                return null;
            var attributes = File.GetAttributes(folder);
            return (attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0
                ? folder
                : null;
        }
        catch (Exception)
        {
            return null; // missing, access denied, invalid: no "open" action
        }
    }

    public void OpenFolder(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        Start("explorer.exe", folder);
    }

    public void OpenRegistryKey(string regeditKeyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(regeditKeyPath);
        registry.CreateKey(RegeditAppletKey, RegArch.X64);
        registry.SetValue(RegeditAppletKey, LastKeyValueName, RegistryValueKind.String, regeditKeyPath, RegArch.X64);
        Start("regedit.exe", "/m"); // /m: opens a further instance even if Regedit already runs
    }

    private void Start(string program, string argument)
    {
        var windows = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(machine.System32))
                      ?? throw new InvalidOperationException("The Windows folder cannot be determined.");
        var startInfo = new ProcessStartInfo(Path.Combine(windows, program)) { UseShellExecute = false };
        startInfo.ArgumentList.Add(argument);
        using var _ = Process.Start(startInfo);
    }
}
