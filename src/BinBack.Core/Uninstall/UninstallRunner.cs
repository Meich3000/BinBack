using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using BinBack.Core.Inventory;
using BinBack.Core.Model;
using BinBack.Core.Msi;
using BinBack.Core.Platform;

namespace BinBack.Core.Uninstall;

public enum UninstallOutcome { Removed, Cancelled, Incomplete, Blocked }

/// <summary>
/// Result of one uninstall run. <see cref="ExitCode"/> = exit code of the started process (null for Store apps, if it
/// was not started or had not ended). <see cref="Detail"/> = German hint(s) for the user, separated by <c>"; "</c>.
/// </summary>
public sealed record UninstallResult(UninstallOutcome Outcome, int? ExitCode, bool RebootRequired, string? Detail = null)
{
    /// <summary>
    /// Processes of the uninstaller's job were still active when the result was decided (entry already gone, or waiting
    /// stopped). The UI should wait for them before the leftover scan.
    /// </summary>
    public bool StillRunning { get; init; }
}

/// <summary>
/// Runs a program's own uninstaller (spec §7.2 steps 3–6). The outcome depends only on whether the program is still
/// present afterwards — never on the exit code:
/// <list type="bullet">
/// <item><b>Blocked</b>: foreign-admin case (<see cref="SessionUser.IsForeignAdmin"/>) and a
/// <see cref="ProgramScope.User"/> program (Store apps included) — nothing is started.</item>
/// <item><b>MSI/EXE</b>: command from <see cref="UninstallCommandBuilder"/> (silent MSI: a new admin-owned log file
/// <c>msi-&lt;yyyyMMdd-HHmmss&gt;-&lt;program&gt;.log</c> in the logs folder via <see cref="ISecureFolder"/>; if that
/// fails, nothing is started). Started through <see cref="IProcessRunner"/>; afterwards — unless the user stopped
/// waiting or the exit code is 1602 — the presence is polled every <see cref="PollInterval"/> for up to
/// <see cref="GracePeriod"/> (uninstallers that hand over to COM servers or services outside the job). Present =
/// <see cref="InstalledProgram.RegistryKeyPath"/> exists (in the entry's view) or, for MSI, the product state is
/// installed/advertised. R48: the EXE path of a <see cref="ProgramScope.User"/> entry (incl. R14 MSI without product
/// code) runs de-elevated as the session user (<see cref="ProcessCommand.RunAsSessionUserSid"/>); if that fails
/// (<see cref="DeElevationException"/>), nothing runs → <see cref="DeElevationFailedMessage"/>. msiexec (System32) runs
/// elevated for machine products only; R65: a confirmed per-user MSI runs <c>msiexec /x</c> de-elevated as well (silent:
/// without our log file, which the user could not write). Gone → <see cref="UninstallOutcome.Removed"/>; present and exit 1602 →
/// <see cref="UninstallOutcome.Cancelled"/>; otherwise <see cref="UninstallOutcome.Incomplete"/>.</item>
/// <item><b>C1 (per-user entries)</b>: a <see cref="ProgramScope.User"/> MSI entry keeps its product code only if Windows
/// Installer has the product registered for the session user (<see cref="MsiUserContext"/>); otherwise it is run like an
/// EXE entry (de-elevated, R48), and if its own command line is msiexec the run is
/// <see cref="UninstallOutcome.Blocked"/> (<see cref="UserMsiNotRegisteredMessage"/>). The presence check of a per-user
/// product uses the user context only.</item>
/// <item><b>Store</b>: <see cref="IStoreAppSource.RemoveAsync"/>, waited for at most <see cref="StoreTimeout"/> or until
/// stop is requested; then present = the package is still listed for the session user (an empty listing counts as
/// failed enumeration: present unless the removal reported success).</item>
/// <item><b>Already stopped</b> (<c>stopWaiting</c> cancelled before the start): nothing is started →
/// <see cref="UninstallOutcome.Cancelled"/> with <see cref="NotStartedNote"/>. A presence check that throws counts as
/// "still installed".</item>
/// <item><b>Reboot</b>: exit code 3010/1641, or <c>PendingFileRenameOperations</c> has more entries after the run.</item>
/// </list>
/// </summary>
public sealed class UninstallRunner(
    IRegistryView registry, IMsiApi msi, IStoreAppSource store, IProcessRunner processRunner,
    ISecureFolder secureFolder, string logsFolder)
{
    public const string ForeignAdminMessage =
        "Pro-Benutzer-Programm eines anderen Kontos – Deinstallation im Fremd-Admin-Fall gesperrt.";
    public const string NoEntryMessage = "Kein Uninstall-Eintrag bekannt – Ergebnis nicht prüfbar.";
    public const string NoPackageMessage = "Kein Paketname bekannt.";
    public const string LogFailedMessage = "Protokolldatei konnte nicht angelegt werden";
    public const string StartFailedMessage = "Deinstaller konnte nicht gestartet werden";
    public const string DeElevationFailedMessage =
        "Deinstallationsprogramm liegt im Benutzerprofil und kann nicht ohne Adminrechte gestartet werden – nicht ausgeführt.";
    public const string StoppedWaitingNote = "Warten abgebrochen – Ergebnis vorläufig.";
    public const string StoreTimeoutNote = "Zeitlimit beim Entfernen der Store-App überschritten – Ergebnis vorläufig.";
    public const string NotStartedNote = "Abgebrochen vor dem Start – nichts ausgeführt.";
    public const string UnknownProductNote = "Produkt in diesem Benutzerkontext unbekannt (Exit-Code 1605).";
    public const string UserMsiNoProductCodeMessage =
        "Pro-Benutzer-MSI-Eintrag ohne gültigen Produktcode – nicht ausgeführt. Bitte über die Windows-Einstellungen (Apps) entfernen.";
    public const string UserMsiDeElevationFailedMessage =
        "Pro-Benutzer-MSI wird nur ohne Adminrechte deinstalliert, das ist hier nicht möglich (z. B. Explorer läuft mit Adminrechten) – nicht ausgeführt.";
    public const string UserMsiNotRegisteredMessage =
        "Pro-Benutzer-Eintrag verweist auf ein MSI-Produkt, das für diesen Benutzer nicht registriert ist – nicht ausgeführt.";

    private const string SessionManagerKey = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager";
    private const string PendingRenamesValue = "PendingFileRenameOperations";
    private const int MaxLogNameLength = 60;

    internal Func<string, bool> FileExists { get; init; } = File.Exists;

    /// <summary>R49: machine variables and System32 (never from this process's environment).</summary>
    internal IMachineEnvironment MachineEnvironment { get; init; } = WindowsMachineEnvironment.Instance;

    /// <summary>Process variables, used only for user-scope commands of the same user (they run de-elevated, R48).</summary>
    internal Func<string, string?> UserVariable { get; init; } = Environment.GetEnvironmentVariable;

    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    internal TimeSpan GracePeriod { get; init; } = TimeSpan.FromSeconds(10);

    internal TimeSpan StoreTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Uninstalls <paramref name="p"/>; never throws for expected failures (they become results).</summary>
    /// <param name="stopWaiting">"Nicht mehr warten": ends every wait at once; the result is then provisional.</param>
    public async Task<UninstallResult> RunAsync(
        InstalledProgram p, UninstallOptions o, SessionUser u, CancellationToken stopWaiting,
        IProgress<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(u);

        if (u.IsForeignAdmin && (p.Scope == ProgramScope.User || p.Kind == ProgramKind.Store))
            return new UninstallResult(UninstallOutcome.Blocked, null, false, ForeignAdminMessage);
        if (stopWaiting.IsCancellationRequested) // before a log file is created; checked again right before the start
            return new UninstallResult(UninstallOutcome.Cancelled, null, false, NotStartedNote);

        return p.Kind == ProgramKind.Store
            ? await RunStoreAsync(p, u, stopWaiting, progress)
            : await RunProcessAsync(p, o, u, stopWaiting, progress);
    }

    private async Task<UninstallResult> RunProcessAsync(
        InstalledProgram p, UninstallOptions o, SessionUser u, CancellationToken stopWaiting, IProgress<string>? progress)
    {
        if (string.IsNullOrWhiteSpace(p.RegistryKeyPath))
            return Incomplete(NoEntryMessage);

        if (p.Scope == ProgramScope.User)
        {
            var hadProductCode = UninstallCommandBuilder.MsiProductCode(p) is not null;

            // C1: the product code of a per-user entry is user-controlled — only a product registered for this user
            // is uninstalled through msiexec; otherwise the entry is non-MSI (its own uninstaller, de-elevated, R48) …
            if (UninstallCommandBuilder.MsiProductCode(p) is not null
                && MsiUserContext.TrustedProductCode(msi, p, u.Sid) is null)
                p = p with { Kind = ProgramKind.Exe, ProductCode = null };

            // … and never an msiexec command line of its own (it would act on whatever product it names).
            var own = o.Silent && !string.IsNullOrWhiteSpace(p.QuietUninstallString) ? p.QuietUninstallString : p.UninstallString;
            if (UninstallCommandBuilder.MsiProductCode(p) is null && UninstallEntryReader.IsMsiExecCommand(own))
                return new UninstallResult(UninstallOutcome.Blocked, null, false,
                    hadProductCode ? UserMsiNotRegisteredMessage : UserMsiNoProductCodeMessage);
        }

        var logPath = "";
        if (UninstallCommandBuilder.NeedsMsiLog(p, o))
        {
            try
            {
                logPath = CreateMsiLog(p);
            }
            catch (Exception ex) when (ex is UnsafeBackupFolderException or IOException or UnauthorizedAccessException)
            {
                return Incomplete($"{LogFailedMessage}: {ex.Message}");
            }
        }

        ProcessCommand command;
        try
        {
            command = UninstallCommandBuilder.Build(p, o, logPath, !u.IsForeignAdmin, FileExists, MachineEnvironment, UserVariable);
        }
        catch (UninstallCommandException ex)
        {
            return Incomplete(ex.Message);
        }

        var productCode = UninstallCommandBuilder.MsiProductCode(p);
        // R48: a per-user uninstaller never runs elevated; R65: a per-user MSI neither (its cached package and custom
        // actions are user-controlled) – msiexec /x runs with the session user's shell token.
        if (p.Scope == ProgramScope.User)
            command = command with { RunAsSessionUserSid = u.Sid };

        bool StillInstalled()
        {
            try
            {
                return registry.KeyExists(p.RegistryKeyPath, p.Arch)
                       || (productCode is not null
                           && (p.Scope == ProgramScope.User
                               ? msi.QueryUserProductState(productCode, u.Sid) // C1: never the machine context
                               : msi.QueryProductState(productCode)) is MsiProductState.Installed or MsiProductState.Advertised);
            }
            catch (Exception)
            {
                return true; // a failed check never counts as "removed"
            }
        }

        if (stopWaiting.IsCancellationRequested) // stopped before anything ran: nothing is started
            return new UninstallResult(UninstallOutcome.Cancelled, null, false, NotStartedNote);

        var pendingBefore = CountPendingRenames();
        int? exitCode;
        bool stillRunning;
        try
        {
            (exitCode, stillRunning) = await processRunner.RunAndWaitForJobAsync(command, StillInstalled, progress, stopWaiting);
        }
        catch (Win32Exception ex)
        {
            return Incomplete($"{StartFailedMessage}: {ex.Message}");
        }
        catch (DeElevationException ex)
        {
            var message = productCode is null ? DeElevationFailedMessage : UserMsiDeElevationFailedMessage; // R65: msiexec
            return Incomplete($"{message} ({ex.Message})");
        }

        var still = StillInstalled();
        if (still && !stopWaiting.IsCancellationRequested && !ExitCodeInterpreter.IsCancelled(exitCode))
            still = await WaitForRemovalAsync(StillInstalled, stopWaiting, progress);

        var reboot = ExitCodeInterpreter.RequiresReboot(exitCode) || CountPendingRenames() > pendingBefore;
        var outcome = !still ? UninstallOutcome.Removed
            : ExitCodeInterpreter.IsCancelled(exitCode) ? UninstallOutcome.Cancelled
            : UninstallOutcome.Incomplete;

        var notes = new List<string>();
        if (command.Note is { } note)
            notes.Add(note);
        if (stopWaiting.IsCancellationRequested && still)
            notes.Add(StoppedWaitingNote);
        if (still && ExitCodeInterpreter.IsUnknownProduct(exitCode))
            notes.Add(UnknownProductNote);
        return new UninstallResult(outcome, exitCode, reboot, notes.Count == 0 ? null : string.Join("; ", notes))
        {
            StillRunning = stillRunning,
        };
    }

    /// <summary>Grace period after the job ended: true = still present when it ran out or waiting was stopped.</summary>
    private async Task<bool> WaitForRemovalAsync(Func<bool> stillInstalled, CancellationToken stopWaiting, IProgress<string>? progress)
    {
        progress?.Report("Deinstaller beendet – prüfe, ob der Eintrag verschwindet …");
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < GracePeriod)
        {
            try
            {
                await Task.Delay(PollInterval, stopWaiting);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!stillInstalled())
                return false;
        }
        return stillInstalled();
    }

    private async Task<UninstallResult> RunStoreAsync(
        InstalledProgram p, SessionUser u, CancellationToken stopWaiting, IProgress<string>? progress)
    {
        if (string.IsNullOrWhiteSpace(p.PackageFullName))
            return Incomplete(NoPackageMessage);
        if (stopWaiting.IsCancellationRequested)
            return new UninstallResult(UninstallOutcome.Cancelled, null, false, NotStartedNote);

        progress?.Report("Store-App wird entfernt …");
        var reportedSuccess = false;
        string? note = null;
        try
        {
            reportedSuccess = await store.RemoveAsync(p.PackageFullName).WaitAsync(StoreTimeout, stopWaiting);
        }
        catch (TimeoutException)
        {
            note = StoreTimeoutNote; // the removal itself continues in the background
        }
        catch (OperationCanceledException) when (stopWaiting.IsCancellationRequested)
        {
            note = StoppedWaitingNote;
        }

        var packages = store.List(u.Sid);
        var still = packages.Count == 0
            ? !reportedSuccess // listing failed: trust only a reported success
            : packages.Any(x => string.Equals(x.PackageFullName, p.PackageFullName, StringComparison.OrdinalIgnoreCase));
        return new UninstallResult(still ? UninstallOutcome.Incomplete : UninstallOutcome.Removed, null, false,
            still ? note : null);
    }

    /// <summary>Creates the empty, admin-owned MSI log file and returns its path.</summary>
    private string CreateMsiLog(InstalledProgram p)
    {
        secureFolder.EnsureSecure(logsFolder);
        var stem = $"msi-{DateTime.Now:yyyyMMdd-HHmmss}-{SanitizeFileName(p.DisplayName)}";
        for (var attempt = 0; ; attempt++)
        {
            var path = Path.Combine(logsFolder, attempt == 0 ? $"{stem}.log" : $"{stem}-{attempt}.log");
            try
            {
                secureFolder.CreateFile(path).Dispose();
                return path;
            }
            catch (IOException) when (attempt < 9)
            {
                // most likely the same program in the same second (the file exists): next suffix
            }
        }
    }

    internal static string SanitizeFileName(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name.Trim())
            builder.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        var text = builder.ToString().Trim('.', '_');
        if (text.Length > MaxLogNameLength)
            text = text[..MaxLogNameLength].TrimEnd('.', '_');
        return text.Length == 0 ? "Programm" : text;
    }

    private int CountPendingRenames() =>
        registry.GetValues(SessionManagerKey, RegArch.X64).GetValueOrDefault(PendingRenamesValue) is string[] entries
            ? entries.Length
            : 0;

    private static UninstallResult Incomplete(string detail) => new(UninstallOutcome.Incomplete, null, false, detail);
}
