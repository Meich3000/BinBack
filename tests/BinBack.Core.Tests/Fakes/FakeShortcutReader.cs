using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Fakes;

/// <summary>In-memory <see cref="IShortcutReader"/>: link path → raw target (case-insensitive).</summary>
public sealed class FakeShortcutReader : IShortcutReader
{
    private readonly Dictionary<string, string> _targets = new(StringComparer.OrdinalIgnoreCase);

    public FakeShortcutReader Set(string lnkPath, string target)
    {
        _targets[lnkPath] = target;
        return this;
    }

    public string? GetTarget(string lnkPath) => _targets.GetValueOrDefault(lnkPath);
}
