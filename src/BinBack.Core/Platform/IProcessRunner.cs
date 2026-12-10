namespace BinBack.Core.Platform;

/// <summary>
/// A process to start: <see cref="FileName"/> is an absolute path to an existing executable (never resolved through
/// the search path, never run through <c>cmd.exe</c> or the shell); <see cref="Arguments"/> is the raw rest of the
/// command line. <see cref="Note"/> is an optional German hint for the user about how the command was chosen
/// (e.g. silent mode requested but not available).
/// </summary>
public sealed record ProcessCommand(string FileName, string Arguments)
{
    public string? Note { get; init; }

    /// <summary>
    /// R48: null = start with this (elevated) process's token. Otherwise the SID of the session user: the process must be
    /// started de-elevated with that user's own shell token (user-scope uninstallers live in user-writable places and
    /// must never run elevated); if that is not possible, nothing is started (<see cref="DeElevationException"/>).
    /// </summary>
    public string? RunAsSessionUserSid { get; init; }
}

/// <summary>Starts an uninstaller and waits for it and everything it spawns (spec §7.2 step 4).</summary>
public interface IProcessRunner
{
    /// <summary>
    /// Starts <paramref name="cmd"/> and waits until all processes started by it have ended, or
    /// <paramref name="stillInstalled"/> returns false (polled periodically), or <paramref name="stopWaiting"/> is
    /// cancelled ("Nicht mehr warten" — returns normally, never throws <see cref="OperationCanceledException"/>).
    /// Processes are never killed. German status texts go to <paramref name="p"/>. An exception thrown by
    /// <paramref name="stillInstalled"/> counts as "still installed".
    /// </summary>
    /// <returns>
    /// <see cref="ProcessRunResult.ExitCode"/> of the started process (null if it has not ended yet or cannot be read);
    /// <see cref="ProcessRunResult.StillRunning"/> = processes of the job (or, without job, the started process) were
    /// still active when the wait ended.
    /// </returns>
    /// <exception cref="ArgumentException"><see cref="ProcessCommand.FileName"/> is not an absolute path.</exception>
    /// <exception cref="System.ComponentModel.Win32Exception">The process could not be started.</exception>
    /// <exception cref="DeElevationException">
    /// <see cref="ProcessCommand.RunAsSessionUserSid"/> is set and the de-elevated start failed; nothing was started.
    /// </exception>
    Task<ProcessRunResult> RunAndWaitForJobAsync(
        ProcessCommand cmd, Func<bool> stillInstalled, IProgress<string>? p, CancellationToken stopWaiting);
}

/// <summary>Outcome of <see cref="IProcessRunner.RunAndWaitForJobAsync"/>.</summary>
public sealed record ProcessRunResult(int? ExitCode, bool StillRunning);
