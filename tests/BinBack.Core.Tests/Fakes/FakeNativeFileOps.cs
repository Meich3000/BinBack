using System.IO.Abstractions;
using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Fakes;

/// <summary>
/// <see cref="INativeFileOps"/> over an <see cref="IFileSystem"/> (MockFileSystem). <see cref="Delete"/> walks with the
/// production <see cref="SafePathWalker.WalkExisting"/> over the R42 component model of <see cref="FakeRestoreTarget"/>
/// (a ReparsePoint attribute marks a link, an open by name follows links in all ancestors) and deletes at the walker's
/// resolved path, like the Windows implementation relative to the pinned parent. A link is deleted as the link itself.
/// <para>
/// <see cref="Locked"/> paths are reported as in use (nothing deleted). <see cref="WritableByNonAdmins"/> lists paths
/// (exact, case-insensitive) that <see cref="IsWritableByNonAdmins"/> reports as writable for standard users.
/// <see cref="MoveFileExDelayed"/> only records. Deletions and reboot schedules are written to <see cref="Log"/>
/// (<c>delete &lt;path&gt;</c>, <c>reboot &lt;path&gt;</c>).
/// </para>
/// </summary>
public sealed class FakeNativeFileOps(IFileSystem fs) : INativeFileOps
{
    private readonly FakeRestoreTarget _layout = new(fs);

    public List<string>? Log { get; set; }

    public HashSet<string> Locked { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> WritableByNonAdmins { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Paths whose ACL denies the administrator to open them for deletion (R46 <c>AccessDenied</c>).</summary>
    public HashSet<string> Denied { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Scheduled { get; } = [];

    public bool FailSchedule { get; set; }

    /// <summary>Runs after every inspection of a path component (e.g. to swap a pinned folder for a link).</summary>
    public Action<string, PathComponent>? AfterInspect
    {
        get => _layout.AfterInspect;
        set => _layout.AfterInspect = value;
    }

    public NativeDeleteResult Delete(string path, DeleteEntryKind kind, IReadOnlyList<ReparseAncestor> allowed)
    {
        var full = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(path));
        var parent = fs.Path.GetDirectoryName(full);
        var name = fs.Path.GetFileName(full);
        if (parent is null || name.Length == 0)
            return new NativeDeleteResult(NativeDeleteStatus.Refused, Detail: "volume root");

        var components = new FakeRestoreTarget.Components(fs, _layout);
        var walk = SafePathWalker.WalkExisting(parent, allowed, components);
        if (walk.Missing || walk.Failure?.Status == RestoreTargetStatus.Conflict)
            return new NativeDeleteResult(NativeDeleteStatus.NotFound);
        if (walk.Failure is { } failure)
            return new NativeDeleteResult(NativeDeleteStatus.Refused, Detail: failure.Detail);

        var target = fs.Path.Join(walk.Path, name);
        if (!components.InsidePinnedParent(target))
            return new NativeDeleteResult(NativeDeleteStatus.Refused, Detail: $"{SafePathWalker.LinkRefusal}: {target}");
        if (!fs.File.Exists(target) && !fs.Directory.Exists(target))
            return new NativeDeleteResult(NativeDeleteStatus.NotFound);

        var attributes = fs.File.GetAttributes(target);
        var actual = (attributes & FileAttributes.ReparsePoint) != 0 ? DeleteEntryKind.Link
            : (attributes & FileAttributes.Directory) != 0 ? DeleteEntryKind.Directory
            : DeleteEntryKind.File;
        if (actual != kind)
            return new NativeDeleteResult(NativeDeleteStatus.Refused, Detail: $"fake: {actual} statt {kind}");
        if (Locked.Contains(target))
            return new NativeDeleteResult(NativeDeleteStatus.Locked, target);
        if (Denied.Contains(target))
            return new NativeDeleteResult(NativeDeleteStatus.AccessDenied, Detail: target);
        if (kind == DeleteEntryKind.Directory && fs.Directory.EnumerateFileSystemEntries(target).Any())
            return new NativeDeleteResult(NativeDeleteStatus.NotEmpty, target);

        Log?.Add($"delete {target}");
        if ((attributes & FileAttributes.Directory) != 0)
        {
            fs.Directory.Delete(target); // a directory link: only the link (its target's entries live elsewhere)
        }
        else
        {
            fs.File.SetAttributes(target, FileAttributes.Normal); // the Windows implementation ignores read-only
            fs.File.Delete(target);
        }
        return new NativeDeleteResult(NativeDeleteStatus.Deleted);
    }

    public bool IsWritableByNonAdmins(string path) => WritableByNonAdmins.Contains(fs.Path.TrimEndingDirectorySeparator(path))
                                                      || WritableByNonAdmins.Contains(path);

    public bool IsReparsePoint(string path)
    {
        if (!fs.File.Exists(path) && !fs.Directory.Exists(path))
            return true; // like Windows: unknown counts as a reparse point (fail closed)
        return (fs.File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    public bool MoveFileExDelayed(string path)
    {
        if (FailSchedule)
            return false;
        Log?.Add($"reboot {path}");
        Scheduled.Add(path);
        return true;
    }
}
