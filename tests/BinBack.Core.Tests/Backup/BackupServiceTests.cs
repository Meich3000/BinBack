using System.IO.Abstractions.TestingHelpers;
using System.IO.Compression;
using System.Text;
using Microsoft.Win32;
using BinBack.Core.Backup;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Backup;

public class BackupServiceTests
{
    private const string Root = @"C:\ProgramData\BinBack\Backups";
    private const string App = @"C:\Program Files\Foo";
    private const string Run = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Svc = @"HKLM\SYSTEM\CurrentControlSet\Services\FooSvc";
    private const long TwoGb = 2L * 1024 * 1024 * 1024;
    private const string OtherUser = "S-1-5-21-1000-2000-3000-1002"; // a non-admin user

    private readonly MockFileSystem _fs = new();
    private readonly FakeRegistryView _reg = new();
    private readonly FakeTaskView _tasks = new();
    private readonly FakeSecureFolder _secure;
    private readonly FakeRestoreTarget _target;
    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 10, 14, 30, 0, TimeSpan.Zero));

    public BackupServiceTests()
    {
        _secure = new FakeSecureFolder(_fs);
        _target = new FakeRestoreTarget(_fs);
    }

    private BackupService Service(string root = Root) => new(_fs, _reg, _tasks, root, _secure, _target, _clock);

    /// <summary>Replaces the manifest on disk (Restore reads it from there, M1).</summary>
    private BackupSet Tamper(BackupSet set, params BackupItem[] items)
    {
        var path = Path.Combine(set.Folder, BackupService.ManifestFileName);
        _fs.File.WriteAllText(path, (set.Manifest with { Items = items }).Serialize());
        return set;
    }

    private static Leftover Finding(LeftoverKind kind, string path, string? valueName = null,
        Confidence confidence = Confidence.Safe, string reason = "scan.test") =>
        new(kind, path, valueName, confidence, reason);

    private List<string> ZipEntries(BackupSet set)
    {
        var zipPath = Path.Combine(set.Folder, "files.zip");
        if (!_fs.File.Exists(zipPath))
            return [];
        using var archive = new ZipArchive(_fs.File.OpenRead(zipPath), ZipArchiveMode.Read);
        return archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ToList();
    }

    private string ZipText(BackupSet set, string entryName)
    {
        using var archive = new ZipArchive(_fs.File.OpenRead(Path.Combine(set.Folder, "files.zip")), ZipArchiveMode.Read);
        using var reader = new StreamReader(archive.GetEntry(entryName)!.Open());
        return reader.ReadToEnd();
    }

    // ---- Create ----

    [Fact]
    public void Create_zips_files_and_writes_manifest()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _fs.AddFile($@"{App}\sub\data.txt", new MockFileData("data"));
        _fs.AddFile(@"C:\Users\Public\Desktop\Foo.lnk", new MockFileData("lnk"));
        _fs.File.SetAttributes($@"{App}\foo.exe", FileAttributes.ReadOnly | FileAttributes.Hidden);

        var set = Service().Create("Foo App",
        [
            Finding(LeftoverKind.Directory, App, reason: "scan.inInstallFolder"),
            Finding(LeftoverKind.Shortcut, @"C:\Users\Public\Desktop\Foo.lnk", confidence: Confidence.Likely),
            Finding(LeftoverKind.InfoOnly, @"HKLM\SYSTEM\CurrentControlSet\Services\FooDrv", confidence: Confidence.Unsafe),
        ]);

        Assert.Equal($@"{Root}\20261210-143000_Foo App", set.Folder);
        Assert.Equal(
            ["C/Program Files/Foo/foo.exe", "C/Program Files/Foo/sub/data.txt", "C/Users/Public/Desktop/Foo.lnk"],
            ZipEntries(set));
        Assert.Equal("data", ZipText(set, "C/Program Files/Foo/sub/data.txt"));

        var json = _fs.File.ReadAllText(Path.Combine(set.Folder, "manifest.json"), Encoding.UTF8);
        Assert.Contains("\"Kind\": \"Directory\"", json);
        var manifest = BackupManifest.Deserialize(json)!;
        Assert.Equal(BackupManifest.CurrentFormatVersion, manifest.FormatVersion);
        Assert.Equal("Foo App", manifest.ProgramName);
        Assert.Equal(new DateTime(2026, 12, 10, 14, 30, 0, DateTimeKind.Utc), manifest.CreatedUtc);
        Assert.Equal(2, manifest.Items.Count); // InfoOnly is never deleted, so never backed up

        var dir = manifest.Items[0];
        Assert.Equal((LeftoverKind.Directory, App, Confidence.Safe, "scan.inInstallFolder", true),
            (dir.Kind, dir.Path, dir.Confidence, dir.ReasonKey, dir.BackedUp));
        Assert.Equal("C/Program Files/Foo/", dir.ZipEntry);
        var exe = Assert.Single(dir.Files!, f => f.Path == $@"{App}\foo.exe");
        Assert.Equal("C/Program Files/Foo/foo.exe", exe.ZipEntry);
        Assert.True(exe.BackedUp);
        Assert.Equal(FileAttributes.ReadOnly | FileAttributes.Hidden, exe.Attributes);
        Assert.Contains(dir.Files!, f => f.Path == $@"{App}\sub" && f.IsDirectory);

        var lnk = manifest.Items[1];
        Assert.Equal((LeftoverKind.Shortcut, Confidence.Likely, true, "C/Users/Public/Desktop/Foo.lnk"),
            (lnk.Kind, lnk.Confidence, lnk.BackedUp, lnk.ZipEntry));
        Assert.Equal(manifest.Items.Count, set.Manifest.Items.Count);
    }

    [Fact]
    public void Create_exports_registry_tasks_and_service_configuration()
    {
        _reg.SetValue(@"HKLM\SOFTWARE\Foo", "InstallDir", App);
        _reg.SetValue(@"HKLM\SOFTWARE\Foo\Sub", "N", 5);
        _reg.SetValue(Run, "Foo", "foo.exe");
        _reg.SetValue(Run, "Other", "other.exe");
        _reg.AddKey(Svc);
        _reg.SetValue(Svc, "ImagePath", RegistryValueKind.ExpandString, @"%ProgramFiles%\Foo\svc.exe", RegArch.X64);
        _reg.SetValue(Svc, "Start", 2);
        _reg.SetValue(Svc, "DependOnService", new[] { "RpcSs" });
        _tasks.WithXml(@"\Foo\Updater", "<Task>u</Task>");

        var set = Service().Create("Foo",
        [
            Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Foo"),
            Finding(LeftoverKind.RegistryValue, Run, "Foo"),
            Finding(LeftoverKind.Service, Svc),
            Finding(LeftoverKind.ScheduledTask, @"\Foo\Updater"),
        ]);

        var items = set.Manifest.Items;
        Assert.All(items, i => Assert.True(i.BackedUp, i.Path));

        var keyReg = ReadReg(set, items[0].RegFile!);
        Assert.Equal([@"HKLM\SOFTWARE\Foo", @"HKLM\SOFTWARE\Foo\Sub"], keyReg.Select(k => k.Path));
        Assert.Equal(5, keyReg[1].Values.Single().Data);

        var valueReg = Assert.Single(ReadReg(set, items[1].RegFile!));
        Assert.Equal(Run, valueReg.Path);
        Assert.Equal("Foo", Assert.Single(valueReg.Values).Name); // only the finding's value, not "Other"

        var service = items[2].Service!;
        Assert.Equal(("FooSvc", @"%ProgramFiles%\Foo\svc.exe", 2), (service.Name, service.ImagePath, service.StartType));
        Assert.Equal(["RpcSs"], service.DependOnService!);
        Assert.Equal(RegistryValueKind.ExpandString,
            ReadReg(set, items[2].RegFile!)[0].Values.Single(v => v.Name == "ImagePath").Kind);

        var xmlPath = Path.Combine(set.Folder, items[3].TaskFile!.Replace('/', '\\'));
        Assert.Equal("<Task>u</Task>", _fs.File.ReadAllText(xmlPath));
        Assert.Equal([0xFF, 0xFE], _fs.File.ReadAllBytes(xmlPath)[..2]);
    }

    private IReadOnlyList<RegFileKey> ReadReg(BackupSet set, string relative)
    {
        var bytes = _fs.File.ReadAllBytes(Path.Combine(set.Folder, relative.Replace('/', '\\')));
        Assert.Equal([0xFF, 0xFE], bytes[..2]);
        return RegFileReader.Parse(Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2));
    }

    [Fact]
    public void Missing_unreadable_and_unsupported_findings_are_marked_without_backup()
    {
        _reg.AddUnreadableKey(@"HKLM\SOFTWARE\Denied");
        _reg.SetValue(@"HKLM\SOFTWARE\Weird", "Link", null); // value whose kind/data cannot be read
        _reg.SetValue(@"HKLM\SOFTWARE\Partial", "Ok", "x");
        _reg.AddUnreadableKey(@"HKLM\SOFTWARE\Partial\Denied");

        var items = Service().Create("Foo",
        [
            Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Missing"),
            Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Denied"),
            Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Weird"),
            Finding(LeftoverKind.RegistryValue, Run, "Missing"),
            Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Partial"),
            Finding(LeftoverKind.ScheduledTask, @"\Foo\NoXml"),
            Finding(LeftoverKind.File, @"C:\Missing\x.dll"),
        ]).Manifest.Items;

        Assert.All(items, i => Assert.False(i.BackedUp, i.Path));
        Assert.Equal(
            [BackupFailureReasons.NotFound, BackupFailureReasons.AccessDenied, BackupFailureReasons.UnsupportedValue,
             BackupFailureReasons.NotFound, BackupFailureReasons.AccessDenied, BackupFailureReasons.TaskExportFailed,
             BackupFailureReasons.NotFound],
            items.Select(i => i.FailureReason));
        Assert.NotNull(items[4].RegFile); // the readable part is still saved
    }

    [Fact]
    public void Create_sanitizes_program_name_and_adds_suffix()
    {
        var service = Service();

        Assert.Equal($@"{Root}\20261210-143000_Foo_ Bar_Baz_", service.Create(" Foo: Bar/Baz? ", []).Folder);
        Assert.Equal($@"{Root}\20261210-143000_Foo_ Bar_Baz_-2", service.Create("Foo: Bar/Baz?", []).Folder);
        Assert.Equal($@"{Root}\20261210-143000_Foo_ Bar_Baz_-3", service.Create("Foo: Bar/Baz?", []).Folder);
        Assert.Equal($@"{Root}\20261210-143000_Programm", service.Create("  ", []).Folder);
        Assert.Equal($@"{Root}\20261210-143000_{new string('x', 60)}", service.Create(new string('x', 100), []).Folder);
        Assert.Equal($@"{Root}\20261210-143000_Foo Inc", service.Create("Foo Inc. . ", []).Folder); // M6
        Assert.Equal($@"{Root}\20261210-143000_Programm-2", service.Create(" ... ", []).Folder);
        Assert.Equal($@"{Root}\20261210-143000_{new string('y', 58)}",
            service.Create(new string('y', 58) + " ." + new string('z', 10), []).Folder); // cut at 60, then trimmed
    }

    // ---- Estimate ----

    [Theory]
    [InlineData(TwoGb, long.MaxValue, false)]
    [InlineData(TwoGb + 1, long.MaxValue, true)]
    [InlineData(100, 99, true)]
    [InlineData(100, 100, false)]
    public void Estimate_flags_over_2GB(long bytes, long free, bool expected)
    {
        var estimate = BackupEstimate.Evaluate(bytes, free);

        Assert.Equal(new BackupEstimate(bytes, free, expected), estimate);
    }

    [Fact]
    public void Estimate_sums_file_findings_and_checks_free_space()
    {
        _fs.AddDrive("C:", new MockDriveData { AvailableFreeSpace = 10, TotalSize = 100 });
        _fs.AddFile($@"{App}\a.bin", new MockFileData("1234"));
        _fs.AddFile($@"{App}\sub\b.bin", new MockFileData("123"));
        _fs.AddFile(@"C:\Other\c.bin", new MockFileData("12345"));
        var dir = Finding(LeftoverKind.Directory, App);

        Assert.Equal(new BackupEstimate(7, 10, false), Service().Estimate([dir, Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Foo")]));
        Assert.Equal(new BackupEstimate(12, 10, true), Service().Estimate([dir, Finding(LeftoverKind.File, @"C:\Other\c.bin")]));
        Assert.Equal(new BackupEstimate(7, 0, true), Service(@"\\server\share\Backups").Estimate([dir]));
    }

    // ---- I2: ancestor state recorded by the scan ----

    private const string UserData = @"C:\Users\TestUser\AppData\Local\Foo";

    [Fact]
    public void Ancestor_that_became_a_junction_after_the_scan_is_not_backed_up_I2()
    {
        _fs.AddFile($@"{UserData}\Data\a.txt", new MockFileData("mine"));
        var scanned = Finding(LeftoverKind.Directory, $@"{UserData}\Data") with { ScanAncestors = [] };
        // between scan and backup the user swaps the parent folder for a junction into a machine folder
        _fs.Directory.Delete(UserData, recursive: true);
        _fs.AddFile(@"C:\Program Files\Other\Data\b.txt", new MockFileData("not mine"));
        _fs.Directory.CreateSymbolicLink(UserData, @"C:\Program Files\Other");

        var set = Service().Create("Foo", [scanned]);

        var item = Assert.Single(set.Manifest.Items);
        Assert.False(item.BackedUp);
        Assert.Equal(BackupFailureReasons.ChangedSinceScan, item.FailureReason);
        Assert.Empty(ZipEntries(set));
        var recorded = Assert.Single(item.ReparseAncestors!);
        Assert.Equal(UserData, recorded.Path, ignoreCase: true);
    }

    [Fact]
    public void Unchanged_ancestors_are_backed_up_normally_I2()
    {
        _fs.AddFile($@"{UserData}\Data\a.txt", new MockFileData("mine"));
        var scanned = Finding(LeftoverKind.Directory, $@"{UserData}\Data") with
        {
            ScanAncestors = _target.RecordAncestors(UserData),
        };

        var item = Assert.Single(Service().Create("Foo", [scanned]).Manifest.Items);

        Assert.True(item.BackedUp);
        Assert.Null(item.FailureReason);
    }

    // ---- Reparse points (Review Focus 5) ----

    [Fact]
    public void Junction_is_recorded_not_followed()
    {
        _fs.AddDrive("C:", new MockDriveData { AvailableFreeSpace = 1000, TotalSize = 1000 });
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _fs.AddFile($@"{App}\opaque\inner.txt", new MockFileData("must not be read")); // content behind a reparse point
        _fs.File.SetAttributes($@"{App}\opaque", FileAttributes.Directory | FileAttributes.ReparsePoint);
        _fs.AddFile(@"C:\Target\secret.txt", new MockFileData("secret"));
        _fs.Directory.CreateSymbolicLink($@"{App}\junction", @"C:\Target");

        var service = Service();
        var set = service.Create("Foo", [Finding(LeftoverKind.Directory, App)]);

        Assert.Equal(["C/Program Files/Foo/foo.exe"], ZipEntries(set));
        var item = Assert.Single(set.Manifest.Items);
        var junction = Assert.Single(item.Files!, f => f.Path == $@"{App}\junction");
        Assert.Equal((true, true, @"C:\Target", true, (string?)null), (junction.ReparsePoint, junction.IsDirectory, junction.LinkTarget, junction.BackedUp, junction.ZipEntry));
        var opaque = Assert.Single(item.Files!, f => f.Path == $@"{App}\opaque");
        Assert.Equal((true, (string?)null, false), (opaque.ReparsePoint, opaque.LinkTarget, opaque.BackedUp));
        Assert.DoesNotContain(item.Files!, f => f.Path.Contains("inner") || f.Path.Contains("secret"));
        Assert.Equal((false, BackupFailureReasons.ReparseTargetUnknown), (item.BackedUp, item.FailureReason));
        Assert.Equal(3, service.Estimate([Finding(LeftoverKind.Directory, App)]).Bytes);

        var linkItem = Assert.Single(service.Create("Foo", [Finding(LeftoverKind.Directory, $@"{App}\junction")]).Manifest.Items);
        Assert.Equal((true, @"C:\Target", true), (linkItem.ReparsePoint, linkItem.LinkTarget, linkItem.BackedUp));
        Assert.Equal(0, service.Estimate([Finding(LeftoverKind.Directory, $@"{App}\junction")]).Bytes);
    }

    [Fact]
    public void Restore_recreates_link_only_when_target_exists()
    {
        _fs.AddFile(@"C:\Target\secret.txt", new MockFileData("secret"));
        _fs.Directory.CreateSymbolicLink($@"{App}\junction", @"C:\Target");
        _fs.Directory.CreateSymbolicLink($@"{App}\dangling", @"C:\Gone");
        _fs.AddDirectory(@"C:\Gone");
        var service = Service();
        var set = service.Create("Foo", [Finding(LeftoverKind.Directory, $@"{App}\junction"),
            Finding(LeftoverKind.Directory, $@"{App}\dangling")]);
        _fs.Directory.Delete($@"{App}\junction");
        _fs.Directory.Delete($@"{App}\dangling");
        _fs.Directory.Delete(@"C:\Gone");

        var report = service.Restore(set);

        Assert.Equal([$@"{App}\junction"], report.Restored);
        Assert.Equal(@"C:\Target", _fs.DirectoryInfo.New($@"{App}\junction").LinkTarget);
        Assert.Contains(report.Errors, e => e.StartsWith($@"{App}\dangling", StringComparison.Ordinal));
        Assert.False(_fs.Directory.Exists($@"{App}\dangling"));
    }

    // ---- Locked files ----

    [Fact]
    public void Locked_file_marked_without_backup()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _fs.AddFile($@"{App}\locked.dll", new MockFileData("l") { AllowedFileShare = FileShare.None });

        var items = Service().Create("Foo",
            [Finding(LeftoverKind.Directory, App), Finding(LeftoverKind.File, $@"{App}\locked.dll")]).Manifest.Items;

        Assert.Equal((false, BackupFailureReasons.Locked), (items[0].BackedUp, items[0].FailureReason));
        var locked = Assert.Single(items[0].Files!, f => f.Path == $@"{App}\locked.dll");
        Assert.Equal((false, (string?)null, BackupFailureReasons.Locked), (locked.BackedUp, locked.ZipEntry, locked.FailureReason));
        Assert.True(Assert.Single(items[0].Files!, f => f.Path == $@"{App}\foo.exe").BackedUp);
        Assert.Equal((false, BackupFailureReasons.Locked), (items[1].BackedUp, items[1].FailureReason));
    }

    [Fact]
    public void Restore_reports_unsaved_items_as_errors_and_ignores_never_existing_ones()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _fs.AddFile($@"{App}\locked.dll", new MockFileData("l") { AllowedFileShare = FileShare.None });
        _reg.AddUnreadableKey(@"HKLM\SOFTWARE\Denied");
        var service = Service();
        var set = service.Create("Foo",
        [
            Finding(LeftoverKind.Directory, App), Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Denied"),
            Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Missing"),
        ]);
        _fs.RemoveFile($@"{App}\locked.dll");
        _fs.Directory.Delete(App, recursive: true);

        var report = service.Restore(set);

        Assert.Equal(2, report.Errors.Count);
        Assert.StartsWith($@"{App}\locked.dll: ", report.Errors[0], StringComparison.Ordinal);
        Assert.StartsWith(@"HKLM\SOFTWARE\Denied", report.Errors[1], StringComparison.Ordinal);
        Assert.Equal("exe", _fs.File.ReadAllText($@"{App}\foo.exe"));
    }

    // ---- Restore ----

    private const string SessionManager = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager";

    [Theory]
    [InlineData("PendingFileRenameOperations", @"\??\C:\Program Files\Foo\foo.exe")]
    [InlineData("PendingFileRenameOperations2", @"\??\c:\program files\foo")]
    public void Restore_skips_files_still_registered_for_deletion_at_the_next_start(string value, string pending)
    {
        // P3 (review 2026-12-10): Windows would delete the restored file again at the next start
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _fs.AddFile(@"C:\Program Files\Bar\bar.exe", new MockFileData("bar"));
        var service = Service();
        var set = service.Create("Foo",
            [Finding(LeftoverKind.Directory, App), Finding(LeftoverKind.Directory, @"C:\Program Files\Bar")]);
        _fs.Directory.Delete(App, recursive: true);
        _fs.Directory.Delete(@"C:\Program Files\Bar", recursive: true);
        _reg.SetValue(SessionManager, value, new[] { @"\??\C:\Other\x.tmp", @"!\??\C:\Other\y.tmp", pending, "" });

        var report = service.Restore(set);

        var error = Assert.Single(report.Errors);
        Assert.StartsWith(App, error);
        Assert.Contains(BackupService.PendingDeleteMessage, error);
        Assert.False(_fs.File.Exists($@"{App}\foo.exe"));
        Assert.Equal("bar", _fs.File.ReadAllText(@"C:\Program Files\Bar\bar.exe"));
    }

    [Fact]
    public void Restore_ignores_pending_operations_outside_the_backup_and_unreadable_lists_block_files()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        var service = Service();
        var set = service.Create("Foo", [Finding(LeftoverKind.Directory, App)]);
        _fs.Directory.Delete(App, recursive: true);
        _reg.SetValue(SessionManager, "PendingFileRenameOperations", new[] { @"\??\C:\Program Files\Foo2\a.dll", "" });

        Assert.Empty(service.Restore(set).Errors);
        Assert.True(_fs.File.Exists($@"{App}\foo.exe"));

        _fs.Directory.Delete(App, recursive: true);
        _reg.AddUnreadableKey(SessionManager); // unknown counts as registered
        var report = service.Restore(set);
        Assert.Contains(BackupService.PendingDeleteMessage, Assert.Single(report.Errors));
        Assert.False(_fs.File.Exists($@"{App}\foo.exe"));
    }

    [Fact]
    public void Restore_does_not_overwrite_existing_files()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _fs.AddFile($@"{App}\sub\data.txt", new MockFileData("data"));
        _fs.File.SetAttributes($@"{App}\sub\data.txt", FileAttributes.ReadOnly);
        var written = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        _fs.File.SetLastWriteTimeUtc($@"{App}\sub\data.txt", written);
        var service = Service();
        var set = service.Create("Foo", [Finding(LeftoverKind.Directory, App)]);
        _fs.File.SetAttributes($@"{App}\sub\data.txt", FileAttributes.Normal);
        _fs.Directory.Delete(App, recursive: true);
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("new"));

        var report = service.Restore(set);

        Assert.Equal([$@"{App}\foo.exe"], report.Conflicts);
        Assert.Equal("new", _fs.File.ReadAllText($@"{App}\foo.exe"));
        Assert.Contains($@"{App}\sub\data.txt", report.Restored);
        Assert.Equal("data", _fs.File.ReadAllText($@"{App}\sub\data.txt"));
        Assert.Equal(FileAttributes.ReadOnly, _fs.File.GetAttributes($@"{App}\sub\data.txt"));
        Assert.Equal(written, _fs.File.GetLastWriteTimeUtc($@"{App}\sub\data.txt"));
        Assert.Contains(($@"{App}\sub\data.txt", FileAttributes.ReadOnly, (DateTime?)written), _target.AppliedViaHandle);
        Assert.Empty(report.Errors);
    }

    [Fact]
    public void Restore_recreates_registry_without_overwriting()
    {
        _reg.SetValue(@"HKLM\SOFTWARE\Foo", "InstallDir", App);
        _reg.SetValue(@"HKLM\SOFTWARE\Foo", "Path", RegistryValueKind.ExpandString, @"%ProgramFiles%\Foo", RegArch.X64);
        _reg.SetValue(@"HKLM\SOFTWARE\Foo\Sub", "N", 5);
        _reg.AddKey(@"HKLM\SOFTWARE\Foo\Empty");
        _reg.SetValue(Run, "Foo", "foo.exe");
        _reg.SetValue(Run, "Other", "other.exe");
        var service = Service();
        var set = service.Create("Foo",
            [Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Foo"), Finding(LeftoverKind.RegistryValue, Run, "Foo")]);
        _reg.DeleteKeyTree(@"HKLM\SOFTWARE\Foo", RegArch.X64);
        _reg.DeleteValue(Run, "Foo", RegArch.X64);
        _reg.SetValue(@"HKLM\SOFTWARE\Foo", "InstallDir", "changed"); // recreated in the meantime

        var report = service.Restore(set);

        Assert.Equal([@"HKLM\SOFTWARE\Foo [InstallDir]"], report.Conflicts);
        Assert.Equal("changed", _reg.GetValues(@"HKLM\SOFTWARE\Foo", RegArch.X64)["InstallDir"]);
        var path = _reg.GetTypedValues(@"HKLM\SOFTWARE\Foo", RegArch.X64)["Path"];
        Assert.Equal((RegistryValueKind.ExpandString, (object?)@"%ProgramFiles%\Foo"), (path.Kind, path.Data));
        Assert.Equal(new RegistryValueData(RegistryValueKind.DWord, 5), _reg.GetTypedValues(@"HKLM\SOFTWARE\Foo\Sub", RegArch.X64)["N"]);
        Assert.True(_reg.KeyExists(@"HKLM\SOFTWARE\Foo\Empty", RegArch.X64));
        Assert.Equal("foo.exe", _reg.GetValues(Run, RegArch.X64)["Foo"]);
        Assert.Contains($@"{Run} [Foo]", report.Restored);
        Assert.Contains(@"HKLM\SOFTWARE\Foo\Sub", report.Restored);
        Assert.Empty(report.Errors);
    }

    [Fact]
    public void Restore_reimports_missing_tasks_and_reports_existing_ones()
    {
        _tasks.WithXml(@"\Foo\Updater", "<Task>u</Task>");
        var service = Service();
        var set = service.Create("Foo", [Finding(LeftoverKind.ScheduledTask, @"\Foo\Updater")]);
        _tasks.Remove(@"\Foo\Updater");

        var first = service.Restore(set);
        var second = service.Restore(set);

        Assert.Equal([@"\Foo\Updater"], first.Restored);
        Assert.Equal("<Task>u</Task>", _tasks.ExportXml(@"\Foo\Updater"));
        Assert.Equal([@"\Foo\Updater"], second.Conflicts);
        Assert.Empty(second.Restored);

        _tasks.Remove(@"\Foo\Updater");
        _tasks.FailImport = true;
        Assert.Single(service.Restore(set).Errors);
    }

    [Fact]
    public void Overlapping_findings_share_zip_entries_and_restore_without_conflicts()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _reg.SetValue(@"HKLM\SOFTWARE\Foo", "V", "x");
        var service = Service();
        var set = service.Create("Foo",
        [
            Finding(LeftoverKind.Directory, App), Finding(LeftoverKind.File, $@"{App}\foo.exe"),
            Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Foo"), Finding(LeftoverKind.RegistryValue, @"HKLM\SOFTWARE\Foo", "V"),
        ]);
        _fs.Directory.Delete(App, recursive: true);
        _reg.DeleteKeyTree(@"HKLM\SOFTWARE\Foo", RegArch.X64);

        var report = service.Restore(set);

        Assert.Equal(["C/Program Files/Foo/foo.exe"], ZipEntries(set));
        Assert.Empty(report.Conflicts);
        Assert.Empty(report.Errors);
        Assert.Equal("exe", _fs.File.ReadAllText($@"{App}\foo.exe"));
        Assert.Equal("x", _reg.GetValues(@"HKLM\SOFTWARE\Foo", RegArch.X64)["V"]);
    }

    [Fact]
    public void Restore_rejects_tampered_manifest_paths()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _reg.SetValue(@"HKLM\SOFTWARE\Foo", "V", "x");
        var service = Service();
        var set = service.Create("Foo", [Finding(LeftoverKind.Directory, App), Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Foo")]);
        _fs.Directory.Delete(App, recursive: true);
        _reg.DeleteKeyTree(@"HKLM\SOFTWARE\Foo", RegArch.X64);
        var dir = set.Manifest.Items[0];
        var exe = dir.Files!.Single(f => f.Path.EndsWith("foo.exe", StringComparison.Ordinal));

        // zip-slip entry name, file outside the finding's folder, reg file outside the backup folder, reg key outside the finding
        var reports = new[]
        {
            service.Restore(Tamper(set, dir with { Files = [exe with { ZipEntry = "../../evil.exe" }] })),
            service.Restore(Tamper(set, dir with { Files = [exe with { Path = @"C:\Windows\evil.exe" }] })),
            service.Restore(Tamper(set, set.Manifest.Items[1] with { RegFile = @"..\..\x.reg" })),
            service.Restore(Tamper(set, set.Manifest.Items[1] with { Path = @"HKLM\SOFTWARE\Other" })),
        };

        Assert.All(reports, r => Assert.Single(r.Errors));
        Assert.All(reports, r => Assert.Empty(r.Restored));
        Assert.False(_fs.File.Exists($@"{App}\foo.exe"));
        Assert.False(_fs.File.Exists(@"C:\Windows\evil.exe"));
        Assert.False(_reg.KeyExists(@"HKLM\SOFTWARE\Foo", RegArch.X64));
    }

    [Fact]
    public void Restore_reads_the_manifest_from_the_folder_and_ignores_the_callers_copy()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        var service = Service();
        var set = service.Create("Foo", [Finding(LeftoverKind.Directory, App)]);
        _fs.Directory.Delete(App, recursive: true);
        var forged = set with
        {
            Folder = set.Folder + @"\", // normalized
            Manifest = set.Manifest with { Items = [set.Manifest.Items[0] with { Path = @"C:\Windows", Files = [] }] },
        };

        var report = service.Restore(forged);

        Assert.Empty(report.Errors);
        Assert.Equal("exe", _fs.File.ReadAllText($@"{App}\foo.exe"));

        _fs.File.WriteAllText(Path.Combine(set.Folder, BackupService.ManifestFileName), "{ broken");
        Assert.Single(service.Restore(set).Errors);
        _secure.Owners[Path.Combine(set.Folder, BackupService.ManifestFileName)] = OtherUser;
        Assert.Throws<UnsafeBackupFolderException>(() => service.Restore(set));
    }

    // ---- List ----

    [Fact]
    public void List_reads_valid_backups_and_OlderThan_uses_manifest_time()
    {
        var service = Service();
        _clock.Now = new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);
        var old = service.Create("Old", []);
        _clock.Now = new DateTimeOffset(2026, 12, 10, 14, 30, 0, TimeSpan.Zero);
        var recent = service.Create("Recent", []);
        _fs.AddFile($@"{Root}\broken\manifest.json", new MockFileData("{ not json"));
        _fs.AddFile($@"{Root}\future\manifest.json", new MockFileData("{\"FormatVersion\": 99, \"ProgramName\": \"x\", \"Items\": []}"));
        _fs.AddDirectory($@"{Root}\incomplete");

        var all = service.List();

        Assert.Equal([recent.Folder, old.Folder], all.Select(s => s.Folder));
        Assert.Equal("Old", all[1].Manifest.ProgramName);
        Assert.Equal([old.Folder], service.OlderThan(TimeSpan.FromDays(30)).Select(s => s.Folder));
        Assert.Empty(Service(@"C:\NoSuchRoot").List());
    }

    // ---- R38: secure backup folder ----

    [Fact]
    public void Unsafe_root_makes_Create_List_and_Restore_refuse()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        var service = Service();
        var set = service.Create("Foo", [Finding(LeftoverKind.Directory, App)]);
        Assert.Equal([Root, set.Folder], _secure.Ensured); // the new folder is created/checked through the seam too
        _fs.Directory.Delete(App, recursive: true);

        _secure.Unsafe.Add(Root);

        Assert.Throws<UnsafeBackupFolderException>(() => service.Create("Foo", [Finding(LeftoverKind.Directory, App)]));
        Assert.Throws<UnsafeBackupFolderException>(() => service.List());
        Assert.Throws<UnsafeBackupFolderException>(() => service.OlderThan(TimeSpan.Zero));
        Assert.Throws<UnsafeBackupFolderException>(() => service.Restore(set));
        Assert.Equal([set.Folder], _fs.Directory.GetDirectories(Root));
        Assert.False(_fs.File.Exists($@"{App}\foo.exe"));
    }

    [Fact]
    public void List_skips_reparse_point_and_foreign_owned_backups_and_Restore_refuses_them()
    {
        var service = Service();
        var good = service.Create("Good", []);
        var junction = service.Create("Junction", []);
        var foreignFolder = service.Create("ForeignFolder", []);
        var foreignManifest = service.Create("ForeignManifest", []);
        var linkedManifest = service.Create("LinkedManifest", []);
        _fs.File.SetAttributes(junction.Folder, FileAttributes.Directory | FileAttributes.ReparsePoint);
        _secure.Owners[foreignFolder.Folder] = OtherUser;
        _secure.Owners[Path.Combine(foreignManifest.Folder, BackupService.ManifestFileName)] = OtherUser;
        _fs.File.SetAttributes(Path.Combine(linkedManifest.Folder, BackupService.ManifestFileName), FileAttributes.ReparsePoint);

        Assert.Equal([good.Folder], service.List().Select(s => s.Folder));

        Assert.Empty(service.Restore(good).Errors);
        Assert.Throws<UnsafeBackupFolderException>(() => service.Restore(junction));
        Assert.Throws<UnsafeBackupFolderException>(() => service.Restore(foreignFolder));
        Assert.Throws<UnsafeBackupFolderException>(() => service.Restore(good with { Folder = @"C:\Elsewhere\20261210-143000_Good" }));
        Assert.Throws<UnsafeBackupFolderException>(() => service.Restore(good with { Folder = $@"{good.Folder}\nested" }));
    }

    [Fact]
    public void List_accepts_only_Administrators_or_SYSTEM_as_owner_not_the_process_user()
    {
        var service = Service();
        var admin = service.Create("Admin", []);
        var system = service.Create("System", []);
        var mine = service.Create("Mine", []);
        var processUser = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        _secure.Owners[system.Folder] = "S-1-5-18";
        _secure.Owners[mine.Folder] = processUser; // R41: a same-user process could have planted it

        Assert.Equal([admin.Folder, system.Folder], service.List().Select(s => s.Folder).Order(StringComparer.Ordinal));
        Assert.Throws<UnsafeBackupFolderException>(() => service.Restore(mine));
    }

    // ---- R40: restore never follows planted junctions/symlinks ----

    [Fact]
    public void Restore_refuses_an_unrecorded_junction_in_the_target_path()
    {
        const string vendor = @"C:\ProgramData\Vendor";
        _fs.AddFile($@"{vendor}\Sub\data.dll", new MockFileData("data"));
        _fs.AddDirectory(@"C:\Program Files\Service");
        var service = Service();
        var set = service.Create("Vendor", [Finding(LeftoverKind.Directory, vendor), Finding(LeftoverKind.Directory, $@"{vendor}\Sub")]);
        _fs.Directory.Delete(vendor, recursive: true);
        _fs.Directory.CreateSymbolicLink(vendor, @"C:\Program Files\Service"); // planted by a standard user

        var report = service.Restore(set);

        Assert.Empty(report.Restored);
        Assert.NotEmpty(report.Errors);
        Assert.All(report.Errors, e => Assert.Contains(SafePathWalker.LinkRefusal, e));
        Assert.Empty(_fs.Directory.EnumerateFileSystemEntries(@"C:\Program Files\Service"));
        Assert.Empty(_target.AppliedViaHandle);
    }

    [Fact]
    public void Restore_follows_a_recorded_junction_only_while_its_target_is_unchanged()
    {
        const string docs = @"C:\Users\anna\Documents";
        _fs.AddDirectory(@"C:\Data\Docs");
        _fs.Directory.CreateSymbolicLink(docs, @"C:\Data\Docs"); // relocated folder (legitimate)
        _fs.AddFile($@"{docs}\Foo\x.txt", new MockFileData("x"));
        var service = Service();
        var set = service.Create("Foo", [Finding(LeftoverKind.Directory, $@"{docs}\Foo")]);
        Assert.Equal([new ReparseAncestor(docs, @"C:\Data\Docs")], set.Manifest.Items[0].ReparseAncestors!);
        _fs.Directory.Delete($@"{docs}\Foo", recursive: true);

        var report = service.Restore(set);

        Assert.Empty(report.Errors);
        Assert.Equal("x", _fs.File.ReadAllText(@"C:\Data\Docs\Foo\x.txt")); // written along the recorded target
        Assert.Contains(_target.AppliedViaHandle, a => a.Path == @"C:\Data\Docs\Foo\x.txt");

        _fs.Directory.Delete(@"C:\Data\Docs\Foo", recursive: true);
        _fs.Directory.Delete(docs);
        _fs.AddDirectory(@"C:\Windows\System32");
        _fs.Directory.CreateSymbolicLink(docs, @"C:\Windows\System32"); // same link, new target

        var refused = service.Restore(set);

        Assert.Empty(refused.Restored);
        Assert.All(refused.Errors, e => Assert.Contains(SafePathWalker.LinkRefusal, e));
        Assert.False(_fs.Directory.Exists(@"C:\Windows\System32\Foo"));
    }

    // ---- R42: a pinned folder turned into a link after it was inspected ----

    /// <summary>After its first inspection as a folder, <paramref name="folder"/> becomes a link to <paramref name="target"/>.</summary>
    private void TurnIntoLinkAfterInspection(string folder, string target) =>
        _target.AfterInspect = (path, state) =>
        {
            if (!path.Equals(folder, StringComparison.OrdinalIgnoreCase) || state.Kind != PathComponentKind.Directory
                || (_fs.File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                return;
            _fs.Directory.Delete(folder, recursive: true);
            _fs.Directory.CreateSymbolicLink(folder, target);
        };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Restore_writes_nothing_when_a_pinned_folder_turns_into_a_link_after_inspection(bool targetHasTheSubfolder)
    {
        const string vendor = @"C:\ProgramData\Vendor";
        _fs.AddFile($@"{vendor}\Sub\data.dll", new MockFileData("data"));
        _fs.AddDirectory(@"C:\Windows\System32");
        if (targetHasTheSubfolder)
            _fs.AddDirectory(@"C:\Windows\System32\Sub"); // the redirected open would land in an existing folder
        var service = Service();
        var set = service.Create("Vendor", [Finding(LeftoverKind.Directory, $@"{vendor}\Sub")]);
        _fs.Directory.Delete($@"{vendor}\Sub", recursive: true);
        TurnIntoLinkAfterInspection(vendor, @"C:\Windows\System32");

        var report = service.Restore(set);

        Assert.Empty(report.Restored);
        Assert.Equal(2, report.Errors.Count); // folder and file
        Assert.All(report.Errors, e => Assert.Contains(SafePathWalker.LinkRefusal, e));
        Assert.Equal(targetHasTheSubfolder ? new[] { @"C:\Windows\System32\Sub" } : [],
            _fs.Directory.EnumerateFileSystemEntries(@"C:\Windows\System32", "*", SearchOption.AllDirectories));
        Assert.Empty(_target.AppliedViaHandle);
    }

    [Fact]
    public void New_file_and_link_are_refused_when_their_pinned_parent_turns_into_a_link()
    {
        const string vendor = @"C:\ProgramData\Vendor";
        _fs.AddDirectory(vendor);
        _fs.AddDirectory(@"C:\Windows\System32");
        _fs.AddDirectory(@"C:\Data");

        TurnIntoLinkAfterInspection(vendor, @"C:\Windows\System32");
        var file = _target.CreateFile($@"{vendor}\x.dll", new MemoryStream([1]), FileAttributes.None, null, []);
        _fs.Directory.Delete(vendor);
        _fs.AddDirectory(vendor);
        var link = _target.CreateSymbolicLink($@"{vendor}\data", @"C:\Data", isDirectory: true, []);

        Assert.Equal((RestoreTargetStatus.Refused, RestoreTargetStatus.Refused), (file.Status, link.Status));
        Assert.Empty(_fs.Directory.EnumerateFileSystemEntries(@"C:\Windows\System32"));
        Assert.Empty(_target.AppliedViaHandle);
    }

    // ---- N6 / N4: only local drive letters; link targets in Win32 form ----

    [Theory]
    [InlineData(@"\\server\share\Foo\x.txt")]
    [InlineData(@"\\?\UNC\server\share\Foo\x.txt")]
    [InlineData(@"\\?\C:\Foo\x.txt")]
    [InlineData(@"\\.\C:\Foo\x.txt")]
    public void Restore_target_refuses_paths_that_are_not_on_a_local_drive_letter(string path)
    {
        var result = _target.CreateFile(path, new MemoryStream([1]), FileAttributes.None, null, []);

        Assert.Equal(RestoreTargetStatus.Refused, result.Status);
        Assert.Contains(SafePathWalker.NotLocalDriveRefusal, result.Detail);
    }

    [Fact]
    public void A_recorded_link_to_a_network_share_is_neither_recorded_nor_followed()
    {
        const string docs = @"C:\Users\anna\Documents";
        _fs.AddDirectory(@"C:\Users\anna");
        _fs.Directory.CreateSymbolicLink(docs, @"\\server\share\Docs");

        Assert.Empty(_target.RecordAncestors($@"{docs}\Foo"));
        var result = _target.CreateDirectory($@"{docs}\Foo", FileAttributes.None, [new ReparseAncestor(docs, @"\\server\share\Docs")]);

        Assert.Equal(RestoreTargetStatus.Refused, result.Status);
        Assert.Contains(SafePathWalker.NotLocalDriveRefusal, result.Detail);
    }

    [Fact]
    public void Network_or_substituted_drive_letters_are_refused_also_as_link_targets()
    {
        const string docs = @"C:\Users\anna\Documents";
        _target.RemoteDrives.Add(@"Z:\");
        _fs.AddDirectory(@"Z:\Docs");
        _fs.AddDirectory(@"C:\Users\anna");
        _fs.Directory.CreateSymbolicLink(docs, @"Z:\Docs");

        var direct = _target.CreateFile(@"Z:\Foo\x.txt", new MemoryStream([1]), FileAttributes.None, null, []);
        var viaLink = _target.CreateDirectory($@"{docs}\Foo", FileAttributes.None, [new ReparseAncestor(docs, @"Z:\Docs")]);

        Assert.Equal((RestoreTargetStatus.Refused, RestoreTargetStatus.Refused), (direct.Status, viaLink.Status));
        Assert.Contains(SafePathWalker.NotLocalDriveRefusal, direct.Detail);
        Assert.Contains(SafePathWalker.NotLocalDriveRefusal, viaLink.Detail);
        Assert.Empty(_fs.Directory.EnumerateFileSystemEntries(@"Z:\Docs"));
        Assert.Empty(_target.RecordAncestors($@"{docs}\Foo"));
    }

    [Theory]
    [InlineData(@"\??\C:\Data", @"\\?\C:\Data")]
    [InlineData(@"\??\UNC\server\share", @"\\?\UNC\server\share")]
    [InlineData(@"C:\Data", @"C:\Data")]
    [InlineData(@"..\Data", @"..\Data")]
    public void Link_targets_are_written_in_Win32_form(string target, string written) =>
        Assert.Equal(written, SafePathWalker.ToWin32LinkTarget(target));

    [Theory]
    [InlineData(@"\??\Volume{6f1d1e54-0000-0000-0000-100000000000}\")]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume2\")]
    public void Volume_mount_points_are_never_followed(string target) => Assert.Null(SafePathWalker.Resolve(@"C:\Mnt", target));

    // ---- Minors ----

    [Fact]
    public void Value_read_failure_after_open_is_not_a_complete_backup()
    {
        _reg.SetValue(@"HKLM\SOFTWARE\Foo", "V", "x");
        _reg.FailValueReads(@"HKLM\SOFTWARE\Foo\Sub");
        _reg.FailValueReads(@"HKLM\SOFTWARE\Bar");

        var items = Service().Create("Foo",
            [Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Foo"), Finding(LeftoverKind.RegistryValue, @"HKLM\SOFTWARE\Bar", "V")]).Manifest.Items;

        Assert.Equal((false, BackupFailureReasons.ReadError), (items[0].BackedUp, items[0].FailureReason));
        Assert.NotNull(items[0].RegFile); // the readable part is still saved
        Assert.Equal((false, BackupFailureReasons.ReadError), (items[1].BackedUp, items[1].FailureReason));
    }

    [Fact]
    public void Subkey_enumeration_failure_after_open_is_not_a_complete_backup()
    {
        _reg.SetValue(@"HKLM\SOFTWARE\Foo", "V", "x");
        _reg.SetValue(@"HKLM\SOFTWARE\Foo\Sub\Deeper", "W", "y");
        _reg.FailSubKeyReads(@"HKLM\SOFTWARE\Foo\Sub");

        var item = Service().Create("Foo", [Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Foo")]).Manifest.Items[0];

        Assert.Equal((false, BackupFailureReasons.ReadError), (item.BackedUp, item.FailureReason));
        Assert.NotNull(item.RegFile); // Foo and Sub (the readable part) are still saved
        Assert.Empty(_reg.GetSubKeyNames(@"HKLM\SOFTWARE\Foo\Sub", RegArch.X64)); // old contract for other callers
    }

    [Fact]
    public void Failed_Create_leaves_a_folder_it_did_not_create()
    {
        var foreign = $@"{Root}\20261210-143000_Foo";
        _secure.BeforeCreateDirectory = path =>
        {
            if (path.Equals(foreign, StringComparison.OrdinalIgnoreCase))
                _fs.AddFile($@"{foreign}\manifest.json", new MockFileData("{}")); // someone else was first
        };

        Assert.Throws<IOException>(() => Service().Create("Foo", []));

        Assert.True(_fs.File.Exists($@"{foreign}\manifest.json")); // N5: not ours, not removed
    }

    [Fact]
    public void Failed_Create_removes_its_partial_folder()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _secure.FailCreate = path => path.EndsWith(BackupService.ManifestFileName, StringComparison.Ordinal);

        Assert.Throws<IOException>(() => Service().Create("Foo", [Finding(LeftoverKind.Directory, App)]));

        Assert.True(_fs.Directory.Exists(Root));
        Assert.Empty(_fs.Directory.EnumerateFileSystemEntries(Root));
        Assert.True(_fs.File.Exists($@"{App}\foo.exe"));
    }

    [Fact]
    public void Create_writes_everything_through_the_secure_folder()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _reg.SetValue(@"HKLM\SOFTWARE\Foo", "V", "x");
        _tasks.WithXml(@"\Foo", "<Task/>");
        var created = new List<string>();
        _secure.FailCreate = path =>
        {
            created.Add(path);
            return false;
        };

        var set = Service().Create("Foo",
            [Finding(LeftoverKind.Directory, App), Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Foo"), Finding(LeftoverKind.ScheduledTask, @"\Foo")]);

        Assert.Equal(
            [$@"{set.Folder}\files.zip", $@"{set.Folder}\manifest.json", $@"{set.Folder}\reg\0002.reg", $@"{set.Folder}\tasks\0003.xml"],
            created.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Create_refuses_a_new_backup_folder_that_is_a_reparse_point()
    {
        _secure.OnEnsure = path =>
        {
            if (!path.Equals(Root, StringComparison.OrdinalIgnoreCase))
            {
                _fs.AddDirectory(path); // swapped for a junction while being created
                _fs.File.SetAttributes(path, FileAttributes.Directory | FileAttributes.ReparsePoint);
            }
        };

        var ex = Assert.Throws<UnsafeBackupFolderException>(() => Service().Create("Foo", []));

        Assert.Equal($@"{Root}\20261210-143000_Foo", ex.FolderPath);
        Assert.False(_fs.File.Exists($@"{Root}\20261210-143000_Foo\{BackupService.ManifestFileName}"));
    }

    // ---- Entry names ----

    [Theory]
    [InlineData(@"C:\Program Files\Foo\x.dll", "C/Program Files/Foo/x.dll")]
    [InlineData(@"d:\data", "D/data")]
    [InlineData(@"C:\", "C")]
    [InlineData(@"\\server\share\dir\x.txt", "UNC/server/share/dir/x.txt")]
    [InlineData(@"\\?\C:\Long\x", "C/Long/x")]
    [InlineData(@"\\?\UNC\server\share\x", "UNC/server/share/x")]
    public void Zip_entry_names_are_reversible(string path, string entry)
    {
        Assert.Equal(entry, ZipEntryNames.FromPath(path));
        Assert.Equal(ZipEntryNames.FromPath(path), ZipEntryNames.FromPath(ZipEntryNames.ToPath(entry)));
        Assert.True(ZipEntryNames.IsSafe(entry));
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("C/../../x")]
    [InlineData("/C/x")]
    [InlineData("C:/x")]
    [InlineData(@"C\x")]
    [InlineData("C//x")]
    [InlineData("")]
    public void Unsafe_zip_entry_names_are_rejected(string entry) => Assert.False(ZipEntryNames.IsSafe(entry));

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
