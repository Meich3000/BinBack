using BinBack.Core.Safety;

namespace BinBack.Core.Tests.Fakes;

/// <summary>
/// In-memory <see cref="IPathResolver"/>: identity by default; <see cref="AddLink"/> maps a link path (and
/// everything below it) onto a target, <see cref="AddUnresolvable"/> makes a path (and everything below it)
/// return <c>null</c>. Comparison is case-insensitive on normalized paths.
/// </summary>
public sealed class FakePathResolver : IPathResolver
{
    private readonly Dictionary<string, string> _links = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unresolvable = new(StringComparer.OrdinalIgnoreCase);

    public FakePathResolver AddLink(string link, string target)
    {
        _links[PathNormalizer.Normalize(link)] = PathNormalizer.Normalize(target);
        return this;
    }

    public FakePathResolver AddUnresolvable(string path)
    {
        _unresolvable.Add(PathNormalizer.Normalize(path));
        return this;
    }

    public string? Resolve(string normalizedPath)
    {
        if (_unresolvable.Any(u => PathNormalizer.IsSameOrUnder(normalizedPath, u)))
            return null;

        foreach (var (link, target) in _links)
        {
            if (PathNormalizer.IsSameOrUnder(normalizedPath, link))
                return target + normalizedPath[link.Length..];
        }
        return normalizedPath;
    }
}
