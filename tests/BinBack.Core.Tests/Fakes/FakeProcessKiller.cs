using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Fakes;

/// <summary>
/// In-memory <see cref="IProcessKiller"/> (never kills anything). <see cref="Kill"/> is written to <see cref="Log"/>
/// (<c>kill &lt;id&gt;</c>) and fails for ids in <see cref="FailKill"/>.
/// </summary>
public sealed class FakeProcessKiller : IProcessKiller
{
    private readonly List<ProcessImage> _processes = [];

    public List<string>? Log { get; set; }

    public List<int> Killed { get; } = [];

    public HashSet<int> FailKill { get; } = [];

    public FakeProcessKiller Add(int id, string? imagePath, bool isCritical = false)
    {
        _processes.Add(new ProcessImage(id, imagePath, isCritical));
        return this;
    }

    public IReadOnlyList<ProcessImage> List() => _processes;

    public ProcessKillResult Kill(ProcessImage process, TimeSpan timeout)
    {
        Log?.Add($"kill {process.Id}");
        if (FailKill.Contains(process.Id))
            return new ProcessKillResult(ProcessKillStatus.Failed, "fake: Zugriff verweigert");
        Killed.Add(process.Id);
        return new ProcessKillResult(ProcessKillStatus.Killed);
    }
}
