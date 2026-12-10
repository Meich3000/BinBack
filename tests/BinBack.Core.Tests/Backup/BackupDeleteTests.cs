using System.IO.Abstractions.TestingHelpers;
using BinBack.Core.Backup;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Backup;

/// <summary><see cref="BackupService.Delete"/>: only known files inside a verified backup folder, nothing followed.</summary>
public class BackupDeleteTests
{
    private const string Root = @"C:\ProgramData\BinBack\Backups";
    private const string App = @"C:\Program Files\Foo";
    private const string Run = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
    private const string OtherUser = "S-1-5-21-1000-2000-3000-1002";

    private readonly MockFileSystem _fs = new();
    private readonly FakeRegistryView _reg = new();
    private readonly FakeTaskView _tasks = new();
    private readonly FakeSecureFolder _secure;

    public BackupDeleteTests() => _secure = new FakeSecureFolder(_fs);

    private BackupService Service() => new(_fs, _reg, _tasks, Root, _secure, new FakeRestoreTarget(_fs));

    /// <summary>A backup with manifest.json, files.zip, reg\0002.reg and tasks\0003.xml.</summary>
    private BackupSet FullBackup(BackupService service)
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _reg.SetValue(Run, "Foo", "foo.exe");
        _tasks.WithXml(@"\Foo\Update", "<Task />");
        return service.Create("Foo",
        [
            new Leftover(LeftoverKind.Directory, App, null, Confidence.Safe, "scan.test"),
            new Leftover(LeftoverKind.RegistryValue, Run, "Foo", Confidence.Safe, "scan.test"),
            new Leftover(LeftoverKind.ScheduledTask, @"\Foo\Update", null, Confidence.Safe, "scan.test"),
        ]);
    }

    [Fact]
    public void Delete_removes_the_known_files_and_the_folder()
    {
        var service = Service();
        var set = FullBackup(service);
        Assert.True(_fs.File.Exists($@"{set.Folder}\reg\0002.reg"));
        Assert.True(_fs.File.Exists($@"{set.Folder}\tasks\0003.xml"));

        var report = service.Delete(set);

        Assert.True(report.FolderRemoved);
        Assert.Empty(report.Kept);
        Assert.Equal($@"{set.Folder}\manifest.json", report.Deleted[^1]); // last: a partly failed deletion stays listed
        Assert.Equal(4, report.Deleted.Count);
        Assert.False(_fs.Directory.Exists(set.Folder));
        Assert.True(_fs.Directory.Exists(Root));
        Assert.Empty(service.List());
    }

    [Fact]
    public void Unexpected_extra_file_keeps_the_folder_and_is_reported()
    {
        var service = Service();
        var set = FullBackup(service);
        _fs.AddFile($@"{set.Folder}\notes.txt", new MockFileData("x"));
        _fs.AddFile($@"{set.Folder}\reg\extra.bin", new MockFileData("x"));

        var report = service.Delete(set);

        Assert.False(report.FolderRemoved);
        Assert.True(_fs.File.Exists($@"{set.Folder}\notes.txt"));
        Assert.True(_fs.File.Exists($@"{set.Folder}\reg\extra.bin"));
        Assert.False(_fs.File.Exists($@"{set.Folder}\manifest.json"));
        Assert.False(_fs.File.Exists($@"{set.Folder}\files.zip"));
        Assert.False(_fs.Directory.Exists($@"{set.Folder}\tasks")); // emptied known subfolder is removed
        Assert.Contains(report.Kept, k => k.StartsWith($@"{set.Folder}\notes.txt", StringComparison.Ordinal));
        Assert.Contains(report.Kept, k => k.StartsWith($@"{set.Folder}\reg\extra.bin", StringComparison.Ordinal));
        Assert.Contains(report.Kept, k => k.StartsWith(set.Folder + ":", StringComparison.Ordinal));
    }

    [Fact]
    public void Failed_file_deletion_keeps_the_manifest_so_the_backup_stays_listed()
    {
        var service = Service();
        var set = FullBackup(service);
        var zip = $@"{set.Folder}\files.zip";
        using (_fs.File.Open(zip, FileMode.Open, FileAccess.Read, FileShare.None)) // locked: Delete fails
        {
            var report = service.Delete(set);

            Assert.False(report.FolderRemoved);
            Assert.DoesNotContain($@"{set.Folder}\manifest.json", report.Deleted);
            Assert.Contains(report.Kept, k => k.StartsWith(zip + ":", StringComparison.Ordinal));
            Assert.Contains(report.Kept, k => k.StartsWith($@"{set.Folder}\manifest.json: kept", StringComparison.Ordinal));
        }

        Assert.Equal([set.Folder], service.List().Select(s => s.Folder)); // still offered, can be retried
        Assert.True(service.Delete(set).FolderRemoved);
    }

    [Fact]
    public void Folder_named_like_the_manifest_is_unexpected_and_kept()
    {
        var service = Service();
        var set = FullBackup(service);
        _fs.File.Delete($@"{set.Folder}\manifest.json");
        _fs.AddFile($@"{set.Folder}\manifest.json\inner.txt", new MockFileData("x"));

        var report = service.Delete(set);

        Assert.False(report.FolderRemoved);
        Assert.True(_fs.File.Exists($@"{set.Folder}\manifest.json\inner.txt"));
        Assert.Contains(report.Kept, k => k.StartsWith($@"{set.Folder}\manifest.json: unexpected folder", StringComparison.Ordinal));
        Assert.False(_fs.File.Exists($@"{set.Folder}\files.zip"));
    }

    [Fact]
    public void Dot_dot_paths_are_normalized_and_cannot_leave_the_root()
    {
        var service = Service();
        var good = service.Create("Good", []);
        _fs.AddFile(@"C:\ProgramData\BinBack\Other\manifest.json", new MockFileData("{}"));
        _fs.AddFile($@"{Root}\Victim\manifest.json", new MockFileData("{}"));

        Assert.Throws<UnsafeBackupFolderException>(() => service.Delete(good with { Folder = $@"{Root}\..\Other" }));
        Assert.Throws<UnsafeBackupFolderException>(() => service.Delete(good with { Folder = $@"{good.Folder}\..\.." }));
        Assert.Throws<UnsafeBackupFolderException>(() => service.Delete(good with { Folder = $@"{good.Folder}\..\Victim\.." }));
        Assert.True(_fs.File.Exists(@"C:\ProgramData\BinBack\Other\manifest.json"));
        Assert.True(_fs.File.Exists($@"{Root}\Victim\manifest.json"));
        Assert.True(_fs.Directory.Exists(good.Folder));

        // a ".." that stays a direct child of the root is just that folder
        var name = Path.GetFileName(good.Folder);
        Assert.True(service.Delete(good with { Folder = $@"{Root}\x\..\{name}" }).FolderRemoved);
    }

    [Fact]
    public void Reparse_point_subfolder_refuses_the_deletion_before_anything_is_deleted()
    {
        var service = Service();
        var set = FullBackup(service);
        _fs.File.SetAttributes($@"{set.Folder}\reg", FileAttributes.Directory | FileAttributes.ReparsePoint);

        Assert.Throws<UnsafeBackupFolderException>(() => service.Delete(set));

        Assert.True(_fs.File.Exists($@"{set.Folder}\manifest.json"));
        Assert.True(_fs.File.Exists($@"{set.Folder}\files.zip"));
        Assert.True(_fs.File.Exists($@"{set.Folder}\reg\0002.reg"));
    }

    [Fact]
    public void Reparse_point_file_refuses_the_deletion()
    {
        var service = Service();
        var set = FullBackup(service);
        _fs.File.SetAttributes($@"{set.Folder}\files.zip", FileAttributes.ReparsePoint);

        Assert.Throws<UnsafeBackupFolderException>(() => service.Delete(set));
        Assert.True(_fs.File.Exists($@"{set.Folder}\manifest.json"));
    }

    [Fact]
    public void Delete_refuses_folders_outside_the_root_untrusted_or_linked_ones_and_an_unsafe_root()
    {
        var service = Service();
        var good = service.Create("Good", []);
        var foreign = service.Create("Foreign", []);
        var linked = service.Create("Linked", []);
        _secure.Owners[foreign.Folder] = OtherUser;
        _fs.File.SetAttributes(linked.Folder, FileAttributes.Directory | FileAttributes.ReparsePoint);
        _fs.AddFile(@"C:\Elsewhere\x\manifest.json", new MockFileData("{}"));

        Assert.Throws<UnsafeBackupFolderException>(() => service.Delete(foreign));
        Assert.Throws<UnsafeBackupFolderException>(() => service.Delete(linked));
        Assert.Throws<UnsafeBackupFolderException>(() => service.Delete(good with { Folder = @"C:\Elsewhere\x" }));
        Assert.Throws<UnsafeBackupFolderException>(() => service.Delete(good with { Folder = Root }));
        Assert.Throws<UnsafeBackupFolderException>(() => service.Delete(good with { Folder = $@"{good.Folder}\reg" }));
        Assert.True(_fs.File.Exists(@"C:\Elsewhere\x\manifest.json"));
        Assert.True(_fs.Directory.Exists(foreign.Folder));
        Assert.True(_fs.Directory.Exists(linked.Folder));

        _secure.Unsafe.Add(Root);
        Assert.Throws<UnsafeBackupFolderException>(() => service.Delete(good));
        Assert.True(_fs.Directory.Exists(good.Folder));
    }
}
