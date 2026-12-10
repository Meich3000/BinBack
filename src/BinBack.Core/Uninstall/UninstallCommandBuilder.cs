using BinBack.Core.Inventory;
using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Platform;
using BinBack.Core.Safety;

namespace BinBack.Core.Uninstall;

/// <summary>Options of one uninstall run. <see cref="Silent"/> = "Still deinstallieren" (spec §7.2 step 3).</summary>
public sealed record UninstallOptions(bool Silent);

/// <summary>The uninstall command cannot be resolved to an existing executable; <see cref="Exception.Message"/> is German.</summary>
public sealed class UninstallCommandException(string message) : Exception(message);

/// <summary>
/// Turns an uninstall entry into the process to start (spec §7.2 step 3). Nothing is ever run through <c>cmd.exe</c> or
/// the shell, and executables are never looked up through the search path.
/// <list type="bullet">
/// <item><b>MSI</b> (<see cref="ProgramKind.Msi"/> with a valid <see cref="InstalledProgram.ProductCode"/>):
/// <c>&lt;GetSystemDirectory&gt;\msiexec.exe</c> (R49: never derived from <c>%SystemRoot%</c>) with <c>/x {GUID}</c>;
/// silent: <c>/x {GUID} /qn /norestart /l*v "&lt;log&gt;"</c>. <see cref="InstalledProgram.QuietUninstallString"/> is
/// not used for MSI (the spec assigns it to EXE entries; msiexec gives the log). R14: an MSI entry without a valid
/// product code runs its <see cref="InstalledProgram.UninstallString"/> like an EXE entry.</item>
/// <item><b>EXE</b>: silent → <see cref="InstalledProgram.QuietUninstallString"/> if present; otherwise the
/// <see cref="InstalledProgram.UninstallString"/> runs visibly and <see cref="ProcessCommand.Note"/> says so (the spec
/// names no installer-type switches, so none are guessed).</item>
/// </list>
/// <b>Command line splitting</b>: environment variables are expanded first (<see cref="PathNormalizer.ExpandVariables"/>)
/// — machine variables always and only from the system environment block (R49, <see cref="IMachineEnvironment"/>); other
/// variables from this process only with <c>expandUserVariables</c>, i.e. for user-scope entries of the same user, which
/// run de-elevated (R48); unknown or not allowed references stay literal. A command starting with a quote: the quoted
/// part is the executable, the rest the arguments. Otherwise the <c>.exe</c>-boundary prefixes of
/// <see cref="RegistryValueParser.ParseCommandExecutableCandidates"/> are tried <b>shortest first</b> (the order in
/// which <c>CreateProcess</c> itself resolves an unquoted path with spaces); the first that exists as a file is the
/// executable, the trimmed rest the arguments. A bare file name (e.g. <c>rundll32.exe</c>, <c>MsiExec.exe</c>) is
/// resolved to <c>&lt;GetSystemDirectory&gt;\&lt;name&gt;</c> only if that file exists; other relative paths are
/// refused. R50: the executable must have the extension <c>.exe</c> (<c>.cmd</c>/<c>.bat</c> would be run by
/// <c>cmd.exe</c> with its own argument parsing).
/// </summary>
public static class UninstallCommandBuilder
{
    public const string NoQuietCommandNote =
        "Kein stiller Deinstallationsbefehl hinterlegt – der Deinstaller läuft sichtbar.";

    public const string NoCommandMessage = "Kein Deinstallationsbefehl eingetragen.";

    public const string NotFoundMessage = "Deinstaller nicht gefunden";

    /// <summary>Builds the command with the real file system and system environment, machine variables only.</summary>
    /// <exception cref="UninstallCommandException">No existing executable could be determined.</exception>
    public static ProcessCommand Build(InstalledProgram p, UninstallOptions o, string msiLogPath) =>
        Build(p, o, msiLogPath, expandUserVariables: false);

    /// <param name="expandUserVariables">
    /// True only for a <see cref="ProgramScope.User"/> entry of the user this process runs as (not in the foreign-admin
    /// case; such commands run de-elevated, R48): then this process's user variables (<c>%LOCALAPPDATA%</c> …) are
    /// expanded too.
    /// </param>
    /// <exception cref="UninstallCommandException">No existing executable could be determined.</exception>
    public static ProcessCommand Build(InstalledProgram p, UninstallOptions o, string msiLogPath, bool expandUserVariables) =>
        Build(p, o, msiLogPath, expandUserVariables, File.Exists, WindowsMachineEnvironment.Instance,
            Environment.GetEnvironmentVariable);

    /// <summary>Test seam: file existence, the system environment and the process (user) variables are injected.</summary>
    internal static ProcessCommand Build(
        InstalledProgram p, UninstallOptions o, string msiLogPath, bool expandUserVariables,
        Func<string, bool> fileExists, IMachineEnvironment machine, Func<string, string?> userVariable)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(machine);

        var system32 = machine.System32;
        if (MsiProductCode(p) is { } code)
        {
            var msiexec = Path.Combine(system32, "msiexec.exe");
            if (!o.Silent)
                return new ProcessCommand(msiexec, $"/x {code}");
            if (p.Scope == ProgramScope.User) // R65: runs de-elevated – the user cannot write our admin-owned log folder
                return new ProcessCommand(msiexec, $"/x {code} /qn /norestart");

            ArgumentException.ThrowIfNullOrWhiteSpace(msiLogPath);
            return new ProcessCommand(msiexec, $"/x {code} /qn /norestart /l*v \"{msiLogPath}\"");
        }

        string? note = null;
        var command = p.UninstallString;
        if (o.Silent)
        {
            if (!string.IsNullOrWhiteSpace(p.QuietUninstallString))
                command = p.QuietUninstallString;
            else
                note = NoQuietCommandNote;
        }

        if (string.IsNullOrWhiteSpace(command))
            throw new UninstallCommandException(NoCommandMessage);

        var userVariables = expandUserVariables && p.Scope == ProgramScope.User ? userVariable : null;
        var text = PathNormalizer.ExpandVariables(command.Trim(), machine, userVariables).Trim();
        return Split(text, system32, fileExists) is { } split
            ? split with { Note = note }
            : throw new UninstallCommandException($"{NotFoundMessage}: {command.Trim()}");
    }

    /// <summary>Normalized <c>{GUID}</c> of an MSI entry, or null (not MSI, no or invalid product code → R14).</summary>
    public static string? MsiProductCode(InstalledProgram p) =>
        p.Kind == ProgramKind.Msi && MsiGuid.TryNormalize(p.ProductCode, out var code) ? code : null;

    /// <summary>
    /// True if <see cref="Build(InstalledProgram, UninstallOptions, string)"/> needs a log path (silent machine MSI; a
    /// per-user MSI runs de-elevated without our log, R65).
    /// </summary>
    public static bool NeedsMsiLog(InstalledProgram p, UninstallOptions o) =>
        o.Silent && p.Scope != ProgramScope.User && MsiProductCode(p) is not null;

    private static ProcessCommand? Split(string text, string system32, Func<string, bool> fileExists)
    {
        if (text.StartsWith('"'))
        {
            var close = text.IndexOf('"', 1);
            var file = (close < 0 ? text[1..] : text[1..close]).Trim();
            var args = close < 0 ? "" : text[(close + 1)..].Trim();
            return Resolve(file, system32, fileExists) is { } exe ? new ProcessCommand(exe, args) : null;
        }

        foreach (var candidate in RegistryValueParser.ParseCommandExecutableCandidates(text)) // shortest first
        {
            if (Resolve(candidate, system32, fileExists) is { } exe)
                return new ProcessCommand(exe, text[candidate.Length..].Trim());
        }
        return null;
    }

    private static string? Resolve(string file, string system32, Func<string, bool> fileExists)
    {
        if (file.Length == 0 || !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) // R50
            return null;

        if (file.IndexOfAny(['\\', '/', ':']) < 0) // bare name: System32 only, never the search path
        {
            var systemFile = Path.Combine(system32, file);
            return fileExists(systemFile) ? systemFile : null;
        }

        return Path.IsPathFullyQualified(file) && fileExists(file) ? file : null;
    }
}
