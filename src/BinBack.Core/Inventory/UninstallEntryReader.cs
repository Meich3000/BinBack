using System.Text.RegularExpressions;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.Core.Inventory;

/// <summary>
/// Reads the Windows "Uninstall" registry entries into <see cref="InstalledProgram"/>s:
/// machine-wide from HKLM in the 64-bit and 32-bit (WOW6432Node) view, per-user from <c>HKU\&lt;SID&gt;</c> of the
/// interactively logged-on user (never HKCU, which may belong to a different elevated admin account).
/// Entries without <c>DisplayName</c> are skipped; system components and patches stay in the list (flagged).
/// Unreadable keys are skipped; malformed values become null.
/// </summary>
public sealed partial class UninstallEntryReader(IRegistryView reg)
{
    private const string UninstallSubPath = @"Microsoft\Windows\CurrentVersion\Uninstall";
    private const string MachineUninstallPath = @"HKLM\SOFTWARE\" + UninstallSubPath;

    public IReadOnlyList<InstalledProgram> ReadAll(string sessionUserSid)
    {
        var programs = new List<InstalledProgram>();
        ReadUninstallKey(MachineUninstallPath, ProgramScope.Machine, RegArch.X64, programs);
        ReadUninstallKey(MachineUninstallPath, ProgramScope.Machine, RegArch.X86, programs);

        // HKCU\Software is not redirected under WOW64, so the per-user key is read in the 64-bit view only.
        if (!string.IsNullOrWhiteSpace(sessionUserSid))
            ReadUninstallKey($@"HKU\{sessionUserSid.Trim()}\Software\{UninstallSubPath}", ProgramScope.User, RegArch.X64, programs);

        return programs;
    }

    private void ReadUninstallKey(string uninstallPath, ProgramScope scope, RegArch arch, List<InstalledProgram> programs)
    {
        if (!reg.CanRead(uninstallPath, arch))
            return;

        foreach (var keyName in reg.GetSubKeyNames(uninstallPath, arch))
        {
            var entryPath = $@"{uninstallPath}\{keyName}";
            if (!reg.CanRead(entryPath, arch))
                continue;

            var program = ReadEntry(entryPath, keyName, scope, arch);
            if (program is not null)
                programs.Add(program);
        }
    }

    private InstalledProgram? ReadEntry(string entryPath, string keyName, ProgramScope scope, RegArch arch)
    {
        var values = reg.GetValues(entryPath, arch);
        string? Str(string name) => RegistryValueParser.ParseString(values.GetValueOrDefault(name));
        long? Int(string name) => RegistryValueParser.ParseInteger(values.GetValueOrDefault(name));

        var displayName = Str("DisplayName");
        if (displayName is null)
            return null;

        var uninstallString = Str("UninstallString");
        var isMsi = Int("WindowsInstaller") == 1
                    || IsMsiExecCommand(uninstallString)
                    || IsMsiExecCommand(Str("ModifyPath"));

        return new InstalledProgram(
            Id: $"{scope}|{arch}|{keyName}",
            DisplayName: displayName,
            Publisher: Str("Publisher"),
            Version: Str("DisplayVersion"),
            Kind: isMsi ? ProgramKind.Msi : ProgramKind.Exe,
            Scope: scope,
            Arch: arch,
            InstallLocation: Str("InstallLocation"),
            UninstallString: uninstallString,
            QuietUninstallString: Str("QuietUninstallString"),
            DisplayIcon: Str("DisplayIcon"),
            EstimatedSizeKb: RegistryValueParser.ParseSizeKb(values.GetValueOrDefault("EstimatedSize")),
            InstallDate: RegistryValueParser.ParseInstallDate(values.GetValueOrDefault("InstallDate")),
            ProductCode: GuidKeyName().IsMatch(keyName) ? keyName : null,
            RegistryKeyPath: entryPath,
            IsSystemComponent: Int("SystemComponent") == 1,
            HasParent: Str("ParentKeyName") is not null,
            BundleProviderKey: Str("BundleProviderKey"),
            PackageFullName: null,
            PackageFamilyName: null);
    }

    /// <summary>
    /// "MsiExec.exe /X{...}", "MsiExec /I..." or a full path such as "C:\Windows\System32\MsiExec.exe /X{...}": the
    /// executable's file name (quoted part, else the first <c>.exe</c> prefix, else the first token) is exactly
    /// <c>msiexec</c> or <c>msiexec.exe</c> — "MsiExecWrapper.exe" or "MsiExecHelper.exe" are not msiexec.
    /// </summary>
    internal static bool IsMsiExecCommand(string? command)
    {
        var text = command?.Trim();
        if (string.IsNullOrEmpty(text))
            return false;

        string executable;
        if (text.StartsWith('"'))
        {
            var close = text.IndexOf('"', 1);
            executable = close < 0 ? text[1..] : text[1..close];
        }
        else if (RegistryValueParser.ParseCommandExecutableCandidates(text) is [var shortest, ..])
        {
            executable = shortest;
        }
        else
        {
            var space = text.IndexOfAny([' ', '\t']);
            executable = space < 0 ? text : text[..space];
        }

        var name = Path.GetFileName(executable.Trim());
        return name.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase)
               || name.Equals("msiexec", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$")]
    private static partial Regex GuidKeyName();
}
