using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Fakes;

/// <summary>
/// <see cref="IProcessRunner"/> that starts nothing: records each command (optionally into a shared log as
/// <c>run &lt;sid|elevated&gt; &lt;file&gt; &lt;arguments&gt;</c>) and runs <see cref="OnRun"/> (e.g. to change fake state).
/// </summary>
public sealed class RecordingProcessRunner : IProcessRunner
{
    public List<ProcessCommand> Commands { get; } = [];

    public List<string>? Log { get; set; }

    public int? ExitCode { get; set; } = 0;

    /// <summary>De-elevated start not possible (no shell token, elevated shell …): throws, nothing started.</summary>
    public bool DeElevationFails { get; set; }

    public Action? OnRun { get; set; }

    public Task<ProcessRunResult> RunAndWaitForJobAsync(
        ProcessCommand cmd, Func<bool> stillInstalled, IProgress<string>? p, CancellationToken stopWaiting)
    {
        if (DeElevationFails && cmd.RunAsSessionUserSid is not null)
            throw new DeElevationException("fake: Shell läuft mit Adminrechten");
        Commands.Add(cmd);
        Log?.Add($"run {cmd.RunAsSessionUserSid ?? "elevated"} {cmd.FileName} {cmd.Arguments}");
        OnRun?.Invoke();
        return Task.FromResult(new ProcessRunResult(ExitCode, false));
    }
}
