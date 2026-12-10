using System.IO;
using BinBack.Core.Inventory;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Safety;

namespace BinBack.App.Services;

/// <summary>
/// The tool runs elevated, so the uninstaller of a machine-scope program runs elevated as well. If that executable — or
/// any folder on its path — can be changed by non-administrators (<see cref="INativeFileOps.IsWritableByNonAdmins"/>,
/// which also answers true when it cannot check), a standard user could have replaced it: the user must confirm first.
/// </summary>
/// <remarks>
/// Checked: every existing executable candidate of <c>UninstallString</c> and <c>QuietUninstallString</c> that is a
/// fully qualified path with machine variables only. Not checked: per-user programs (their EXE uninstaller runs
/// de-elevated, R48), Store apps, and commands such as <c>MsiExec.exe /X{…}</c> without a full path (msiexec is started
/// from System32). Blocking (ACL reads): never on the UI thread.
/// </remarks>
public static class UninstallerLocationCheck
{
    /// <summary>The first uninstaller path that is writable by non-administrators, or null.</summary>
    public static string? FindWritableUninstaller(InstalledProgram program, INativeFileOps files, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(fileExists);
        if (program.Scope != ProgramScope.Machine || program.Kind == ProgramKind.Store)
            return null;

        foreach (var command in new[] { program.UninstallString, program.QuietUninstallString })
        {
            foreach (var candidate in RegistryValueParser.ParseCommandExecutableCandidates(command))
            {
                if (PathNormalizer.ContainsNonMachineVariable(candidate))
                    continue;
                string path;
                try
                {
                    path = PathNormalizer.Normalize(candidate);
                }
                catch (ArgumentException)
                {
                    continue;
                }
                if (fileExists(path) && IsWritableChain(path, files))
                    return path;
            }
        }
        return null;
    }

    /// <summary>The file itself or any folder above it up to the volume root.</summary>
    private static bool IsWritableChain(string path, INativeFileOps files)
    {
        for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (files.IsWritableByNonAdmins(current))
                return true;
        }
        return false;
    }
}
