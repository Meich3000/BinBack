using System.IO.Abstractions;
using System.Text;
using BinBack.Core.Backup;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Safety;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Platform;

/// <summary>
/// R40 against the real file system, inside a fresh temp folder that is removed afterwards (junctions are removed as
/// links, never followed). No elevation needed; nothing outside the temp folder is touched.
/// </summary>
public sealed class WindowsRestoreTargetTests : IDisposable
{
    // long-name form: final paths are compared with it (an 8.3 temp root such as RUNNER~1 would be refused by R42)
    private readonly string _temp = Path.Combine(PathNormalizer.Normalize(Path.GetTempPath()), $"BinBack.Tests.{Guid.NewGuid():N}");
    private readonly WindowsRestoreTarget _target = new();

    public WindowsRestoreTargetTests() => Directory.CreateDirectory(_temp);

    public void Dispose() => Remove(new DirectoryInfo(_temp));

    /// <summary>Deletes without following links (a junction is removed with RemoveDirectory, not unmounted).</summary>
    internal static void Remove(DirectoryInfo folder)
    {
        foreach (var entry in folder.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }))
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 && entry is DirectoryInfo)
                Directory.Delete(entry.FullName); // the link only
            else if (entry is DirectoryInfo sub)
                Remove(sub);
            else
            {
                File.SetAttributes(entry.FullName, FileAttributes.Normal);
                File.Delete(entry.FullName);
            }
        }
        folder.Delete();
    }

    private static MemoryStream Content(string text) => new(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void Restore_refuses_a_real_junction_ancestor_and_leaves_its_target_empty()
    {
        var work = Path.Combine(_temp, "work");
        var privileged = Path.Combine(_temp, "privileged");
        Directory.CreateDirectory(Path.Combine(work, "Foo"));
        File.WriteAllText(Path.Combine(work, "Foo", "x.txt"), "x");
        Directory.CreateDirectory(privileged);
        var fs = new FileSystem();
        var service = new BackupService(fs, new FakeRegistryView(), new FakeTaskView(), Path.Combine(_temp, "backups"),
            new FakeSecureFolder(fs), _target);
        var set = service.Create("Foo", [new Leftover(LeftoverKind.Directory, Path.Combine(work, "Foo"), null, Confidence.Safe, "scan.test")]);
        Assert.True(set.Manifest.Items[0].BackedUp);
        Assert.Null(set.Manifest.Items[0].ReparseAncestors);

        Directory.Delete(work, recursive: true);
        TestJunction.Create(work, privileged); // planted after the backup

        var report = service.Restore(set);

        Assert.Empty(report.Restored);
        Assert.NotEmpty(report.Errors);
        Assert.All(report.Errors, e => Assert.Contains(SafePathWalker.LinkRefusal, e));
        Assert.Empty(Directory.EnumerateFileSystemEntries(privileged));
    }

    [Fact]
    public void Follows_a_recorded_junction_and_sets_attributes_and_time_through_the_handle()
    {
        var link = Path.Combine(_temp, "link");
        var real = Path.Combine(_temp, "real");
        Directory.CreateDirectory(real);
        TestJunction.Create(link, real);
        var file = Path.Combine(link, "Foo", "a.txt");
        var time = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        var recorded = _target.RecordAncestors(Path.Combine(link, "Foo"));

        var ancestor = Assert.Single(recorded);
        Assert.True(SafePathWalker.SamePath(link, ancestor.Path));
        Assert.True(SafePathWalker.SamePath(real, SafePathWalker.Resolve(_temp, ancestor.Target)!));

        var refused = _target.CreateFile(file, Content("a"), FileAttributes.ReadOnly | FileAttributes.Hidden, time, []);
        Assert.Equal(RestoreTargetStatus.Refused, refused.Status);
        Assert.Empty(Directory.EnumerateFileSystemEntries(real));

        var created = _target.CreateFile(file, Content("a"), FileAttributes.ReadOnly | FileAttributes.Hidden, time, recorded);
        Assert.Equal(RestoreTargetStatus.Created, created.Status);
        var written = Path.Combine(real, "Foo", "a.txt");
        Assert.Equal("a", File.ReadAllText(written));
        Assert.Equal(FileAttributes.ReadOnly | FileAttributes.Hidden, File.GetAttributes(written));
        Assert.Equal(time, File.GetLastWriteTimeUtc(written));

        var again = _target.CreateFile(file, Content("b"), FileAttributes.None, null, recorded);
        Assert.Equal(RestoreTargetStatus.AlreadyExists, again.Status);
        Assert.Equal("a", File.ReadAllText(written));
    }

    [Fact]
    public void Creates_plain_folders_and_links_and_reports_what_is_in_the_way()
    {
        var folder = Path.Combine(_temp, "plain", "a", "b");

        Assert.Equal(RestoreTargetStatus.Created, _target.CreateDirectory(folder, FileAttributes.Hidden, []).Status);
        Assert.Equal(FileAttributes.Hidden | FileAttributes.Directory, File.GetAttributes(folder));
        Assert.Equal(RestoreTargetStatus.AlreadyExists, _target.CreateDirectory(folder, FileAttributes.None, []).Status);

        var blocker = Path.Combine(_temp, "blocker");
        File.WriteAllText(blocker, "");
        var blocked = _target.CreateFile(Path.Combine(blocker, "c.txt"), Content("c"), FileAttributes.None, null, []);
        Assert.Equal((RestoreTargetStatus.Conflict, blocker), (blocked.Status, blocked.Detail));

        var linkInJunction = Path.Combine(_temp, "work", "x");
        TestJunction.Create(Path.Combine(_temp, "work"), folder);
        Assert.Equal(RestoreTargetStatus.Refused,
            _target.CreateSymbolicLink(linkInJunction, folder, isDirectory: true, []).Status);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    [Fact]
    public void Files_and_folders_are_created_inside_their_pinned_parent_and_never_overwrite()
    {
        var file = Path.Combine(_temp, "new", "deep", "a.txt");

        Assert.Equal(RestoreTargetStatus.Created, _target.CreateFile(file, Content("a"), FileAttributes.None, null, []).Status);
        Assert.Equal(RestoreTargetStatus.AlreadyExists, _target.CreateFile(file, Content("b"), FileAttributes.None, null, []).Status);
        Assert.Equal("a", File.ReadAllText(file));
        var folderInTheWay = Path.Combine(_temp, "new", "deep");
        Assert.Equal(RestoreTargetStatus.AlreadyExists,
            _target.CreateFile(folderInTheWay, Content("c"), FileAttributes.None, null, []).Status);
        Assert.True(Directory.Exists(folderInTheWay));
    }

    [Fact]
    public void A_junction_at_the_new_file_name_is_not_followed()
    {
        var parent = Path.Combine(_temp, "parent");
        var outside = Path.Combine(_temp, "outside");
        Directory.CreateDirectory(parent);
        Directory.CreateDirectory(outside);
        TestJunction.Create(Path.Combine(parent, "x.dll"), Path.Combine(outside, "new.dll")); // planted at the final name

        var result = _target.CreateFile(Path.Combine(parent, "x.dll"), Content("x"), FileAttributes.None, null, []);

        Assert.Equal(RestoreTargetStatus.AlreadyExists, result.Status); // R43: the name is taken, nothing is created
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    [Fact]
    public void A_junction_planted_at_a_new_folder_name_right_before_the_create_is_not_followed()
    {
        var parent = Path.Combine(_temp, "parent");
        var outside = Path.Combine(_temp, "outside");
        Directory.CreateDirectory(parent);
        Directory.CreateDirectory(outside);
        var planted = Path.Combine(parent, "new");
        // the junction target's parent is missing: a followed create would fail instead of reporting the taken name
        var target = new WindowsRestoreTarget
        {
            BeforeCreate = path =>
            {
                if (path.Equals(planted, StringComparison.OrdinalIgnoreCase) && !Directory.Exists(path))
                    TestJunction.Create(path, Path.Combine(outside, "missing", "created"));
            },
        };

        var result = target.CreateDirectory(Path.Combine(planted, "sub"), FileAttributes.None, []);

        Assert.Equal(RestoreTargetStatus.Refused, result.Status); // name taken → re-inspected → unrecorded link
        Assert.Contains(SafePathWalker.LinkRefusal, result.Detail);
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    [Fact]
    public void A_new_link_is_checked_after_creation_and_a_foreign_one_is_left_alone()
    {
        var parent = Path.Combine(_temp, "links");
        var real = Path.Combine(_temp, "real");
        var other = Path.Combine(_temp, "other");
        Directory.CreateDirectory(parent);
        Directory.CreateDirectory(real);
        Directory.CreateDirectory(other);
        WindowsRestoreTarget With(Action<string, string, bool> create) => new() { CreateLink = create };

        var created = With((path, target, _) => TestJunction.Create(path, target))
            .CreateSymbolicLink(Path.Combine(parent, "ok"), real, isDirectory: true, []);
        var vanished = With((_, _, _) => { }) // our link is gone (or never appeared) when it is reopened
            .CreateSymbolicLink(Path.Combine(parent, "gone"), real, isDirectory: true, []);
        var replaced = With((path, _, _) => TestJunction.Create(path, other)) // a different link is there
            .CreateSymbolicLink(Path.Combine(parent, "foreign"), real, isDirectory: true, []);

        Assert.Equal(RestoreTargetStatus.Created, created.Status);
        Assert.True(SafePathWalker.SamePath(real, new DirectoryInfo(Path.Combine(parent, "ok")).LinkTarget!));
        Assert.Equal(RestoreTargetStatus.Refused, vanished.Status);
        Assert.Contains($"kann an {Path.Combine(parent, "gone")} verblieben sein", vanished.Detail);
        Assert.Equal(RestoreTargetStatus.Refused, replaced.Status);
        Assert.Contains($"kann an {Path.Combine(parent, "foreign")} verblieben sein", replaced.Detail);
        Assert.True(Directory.Exists(Path.Combine(parent, "foreign"))); // not ours: not deleted
    }

    [Fact]
    public void Paths_that_are_not_on_a_local_drive_letter_are_refused_before_any_access()
    {
        // both forms point into this test's temp folder, so even a broken check could only write there
        var viaShare = $@"\\localhost\{_temp[0]}$\{_temp[3..]}\share";
        var viaDevice = $@"\\?\{_temp}\device";

        foreach (var path in new[] { viaShare, viaDevice })
        {
            var result = _target.CreateDirectory(path, FileAttributes.None, []);
            Assert.Equal(RestoreTargetStatus.Refused, result.Status);
            Assert.Contains(SafePathWalker.NotLocalDriveRefusal, result.Detail);
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(_temp));
    }
}
