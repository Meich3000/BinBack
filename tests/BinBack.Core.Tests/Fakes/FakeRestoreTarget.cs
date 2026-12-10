using System.IO.Abstractions;
using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Fakes;

/// <summary>
/// <see cref="IRestoreTarget"/> over an <see cref="IFileSystem"/> (MockFileSystem) using the production
/// <see cref="SafePathWalker"/>: a ReparsePoint attribute marks a link (target from <c>LinkTarget</c>). Writes happen
/// at the walker's resolved path. Attributes and last write times are applied as the Windows implementation does
/// through the open handle, and recorded in <see cref="AppliedViaHandle"/>.
/// <para>
/// R42 model: an open by name resolves links in all ancestors (like the OS); every pinned component remembers where it
/// really was when it was inspected, and a component, new folder, file or link whose real location is not inside its
/// pinned parent is <see cref="PathComponentKind.Redirected"/>/refused without anything being left behind (Windows:
/// created relative to the pinned parent handle, checked by final path, deleted through its handle).
/// </para>
/// </summary>
public sealed class FakeRestoreTarget(IFileSystem fs) : IRestoreTarget
{
    public List<(string Path, FileAttributes Attributes, DateTime? LastWriteTimeUtc)> AppliedViaHandle { get; } = [];

    /// <summary>Runs after every inspection (e.g. to swap an inspected, pinned folder for a link).</summary>
    public Action<string, PathComponent>? AfterInspect { get; set; }

    /// <summary>Drive roots (<c>Z:\</c>) that are network or substituted drives: their root is Redirected (N6).</summary>
    public HashSet<string> RemoteDrives { get; } = new(StringComparer.OrdinalIgnoreCase);

    private const FileAttributes Restorable = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System
                                              | FileAttributes.Archive | FileAttributes.NotContentIndexed;

    public IReadOnlyList<ReparseAncestor> RecordAncestors(string directory) => SafePathWalker.Record(directory, new Components(fs, this));

    public RestoreTargetResult CreateDirectory(string path, FileAttributes attributes, IReadOnlyList<ReparseAncestor> allowed)
    {
        var walk = SafePathWalker.Walk(path, allowed, new Components(fs, this));
        if (walk.Failure is { } failure)
            return failure;
        if (walk.Created && (attributes & Restorable) != 0)
        {
            fs.File.SetAttributes(walk.Path!, (attributes & Restorable) | FileAttributes.Directory);
            AppliedViaHandle.Add((walk.Path!, attributes & Restorable, null));
        }
        return new RestoreTargetResult(walk.Created ? RestoreTargetStatus.Created : RestoreTargetStatus.AlreadyExists);
    }

    public RestoreTargetResult CreateFile(string path, Stream content, FileAttributes attributes, DateTime? lastWriteTimeUtc,
        IReadOnlyList<ReparseAncestor> allowed)
    {
        var components = new Components(fs, this);
        var walk = SafePathWalker.Walk(fs.Path.GetDirectoryName(path)!, allowed, components);
        if (walk.Failure is { } failure)
            return failure;

        var target = fs.Path.Join(walk.Path, fs.Path.GetFileName(path));
        if (!components.InsidePinnedParent(target))
            return new RestoreTargetResult(RestoreTargetStatus.Refused, $"{SafePathWalker.LinkRefusal}: {target}");
        if (fs.File.Exists(target) || fs.Directory.Exists(target))
            return new RestoreTargetResult(RestoreTargetStatus.AlreadyExists);
        using (var stream = fs.File.Open(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            content.CopyTo(stream);
        if (lastWriteTimeUtc is { } time)
            fs.File.SetLastWriteTimeUtc(target, time);
        if ((attributes & Restorable) != 0)
            fs.File.SetAttributes(target, attributes & Restorable);
        AppliedViaHandle.Add((target, attributes & Restorable, lastWriteTimeUtc));
        return new RestoreTargetResult(RestoreTargetStatus.Created);
    }

    public RestoreTargetResult CreateSymbolicLink(string path, string linkTarget, bool isDirectory, IReadOnlyList<ReparseAncestor> allowed)
    {
        var components = new Components(fs, this);
        var walk = SafePathWalker.Walk(fs.Path.GetDirectoryName(path)!, allowed, components);
        if (walk.Failure is { } failure)
            return failure;

        var link = fs.Path.Join(walk.Path, fs.Path.GetFileName(path));
        if (!components.InsidePinnedParent(link))
            return new RestoreTargetResult(RestoreTargetStatus.Refused, $"{SafePathWalker.LinkRefusal}: {link}");
        if (fs.File.Exists(link) || fs.Directory.Exists(link))
            return new RestoreTargetResult(RestoreTargetStatus.AlreadyExists);
        if (isDirectory)
            fs.Directory.CreateSymbolicLink(link, linkTarget);
        else
            fs.File.CreateSymbolicLink(link, linkTarget);
        return new RestoreTargetResult(RestoreTargetStatus.Created);
    }

    /// <summary>The R42 component model above; also used by <see cref="FakeNativeFileOps"/> (R44).</summary>
    internal sealed class Components(IFileSystem fs, FakeRestoreTarget owner) : IPathComponents
    {
        /// <summary>Pinned path → its real location when it was pinned (a pinned object cannot move).</summary>
        private readonly Dictionary<string, string> _pinned = new(StringComparer.OrdinalIgnoreCase);

        public PathComponent Inspect(string path)
        {
            var state = Look(path);
            owner.AfterInspect?.Invoke(path, state);
            return state;
        }

        public RestoreTargetResult CreateDirectory(string path)
        {
            var real = RealPath(path);
            if (fs.File.Exists(real) || fs.Directory.Exists(real))
                return new RestoreTargetResult(RestoreTargetStatus.AlreadyExists);
            if (!InsidePinnedParent(path, real))
                return new RestoreTargetResult(RestoreTargetStatus.Refused, $"{SafePathWalker.LinkRefusal}: {path}");
            fs.Directory.CreateDirectory(real);
            _pinned[path] = real;
            return new RestoreTargetResult(RestoreTargetStatus.Created);
        }

        /// <summary>R42: where an open of <paramref name="path"/> would land is inside its pinned parent.</summary>
        public bool InsidePinnedParent(string path) => InsidePinnedParent(path, RealPath(path));

        private PathComponent Look(string path)
        {
            if (fs.Path.GetDirectoryName(path) is null && owner.RemoteDrives.Contains(path))
                return new PathComponent(PathComponentKind.Redirected); // like WindowsRestoreTarget's root check
            var real = RealPath(path);
            if (!fs.File.Exists(real) && !fs.Directory.Exists(real))
                return new PathComponent(PathComponentKind.Missing);

            var attributes = fs.File.GetAttributes(real);
            PathComponent state;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                state = new PathComponent(PathComponentKind.Link, Info(real, attributes).LinkTarget);
            else if ((attributes & FileAttributes.Directory) != 0)
                state = new PathComponent(PathComponentKind.Directory);
            else
                return new PathComponent(PathComponentKind.Other);

            if (!InsidePinnedParent(path, real))
                return new PathComponent(PathComponentKind.Redirected);
            _pinned.TryAdd(path, real);
            return state;
        }

        private bool InsidePinnedParent(string path, string real)
        {
            var parent = fs.Path.GetDirectoryName(path);
            if (parent is null)
                return true; // volume root
            if (!_pinned.TryGetValue(parent, out var parentReal))
                throw new InvalidOperationException($"'{parent}' is not pinned.");
            return SafePathWalker.SamePath(real, fs.Path.Join(parentReal, fs.Path.GetFileName(path)));
        }

        /// <summary>Where an open by name lands: links in all ancestors are followed, the last component is not.</summary>
        private string RealPath(string path)
        {
            var full = fs.Path.GetFullPath(path);
            var current = fs.Path.GetPathRoot(full)!;
            var remaining = Segments(full, current);
            var hops = 0;
            while (remaining.Count > 0)
            {
                var next = fs.Path.Join(current, remaining[0]);
                remaining.RemoveAt(0);
                if (remaining.Count > 0 && LinkTargetOf(next) is { } target && hops++ < SafePathWalker.MaxLinkFollows
                    && SafePathWalker.Resolve(current, target) is { } resolved)
                {
                    current = fs.Path.GetPathRoot(resolved)!;
                    remaining.InsertRange(0, Segments(resolved, current));
                    continue;
                }
                current = next;
            }
            return current;
        }

        private static List<string> Segments(string full, string root) =>
            full[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries).ToList();

        private string? LinkTargetOf(string path)
        {
            if (!fs.File.Exists(path) && !fs.Directory.Exists(path))
                return null;
            var attributes = fs.File.GetAttributes(path);
            return (attributes & FileAttributes.ReparsePoint) != 0 ? Info(path, attributes).LinkTarget : null;
        }

        private IFileSystemInfo Info(string path, FileAttributes attributes) =>
            (attributes & FileAttributes.Directory) != 0 ? fs.DirectoryInfo.New(path) : fs.FileInfo.New(path);
    }
}
