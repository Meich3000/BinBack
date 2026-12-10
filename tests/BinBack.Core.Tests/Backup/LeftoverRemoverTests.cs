using System.IO.Abstractions.TestingHelpers;
using BinBack.Core.Backup;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Safety;
using BinBack.Core.Scan;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Backup;

public class LeftoverRemoverTests
{
    private const string Root = @"C:\ProgramData\BinBack\Backups";
    private const string App = @"C:\Program Files\Foo";
    private const string Run = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string Services = @"HKLM\SYSTEM\CurrentControlSet\Services";
    private const string Svc = $@"{Services}\FooSvc";
    private const string Sid = "S-1-5-21-1000-2000-3000-1001";
    private const string OtherUser = "S-1-5-21-1000-2000-3000-1002"; // a non-admin user

    private readonly MockFileSystem _fs = new();
    private readonly FakeRegistryView _reg = new();
    private readonly FakeTaskView _tasks = new();
    private readonly FakeServiceControl _services = new();
    private readonly FakeNativeFileOps _native;
    private readonly FakeSecureFolder _secure;
    private readonly List<string> _log = [];
    private readonly BackupService _backups;
    private readonly LeftoverRemover _remover;

    public LeftoverRemoverTests()
    {
        _native = new FakeNativeFileOps(_fs) { Log = _log };
        _reg.Log = _log;
        _tasks.Log = _log;
        _services.Log = _log;
        _secure = new FakeSecureFolder(_fs);
        _backups = new BackupService(_fs, _reg, _tasks, Root, _secure, new FakeRestoreTarget(_fs));
        _remover = new LeftoverRemover(_backups, new ProtectionRules(new FakeKnownFolders(), new FakePathResolver()), _reg,
            _tasks, _services, _native, _fs);
    }

    private static Leftover Finding(LeftoverKind kind, string path, string? valueName = null, string reason = "scan.test",
        Confidence confidence = Confidence.Safe) => new(kind, path, valueName, confidence, reason);

    private BackupSet Backup(params Leftover[] items) => _backups.Create("Foo", items);

    // ---- Preconditions ----

    [Fact]
    public void Refuses_items_not_in_backup_manifest()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _reg.SetValue(@"HKLM\SOFTWARE\Foo", "V", "x");
        _reg.SetValue(Svc, "Type", 16);
        var dir = Finding(LeftoverKind.Directory, App);
        var service = Finding(LeftoverKind.Service, Svc);
        var key = Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Foo");
        var set = Backup(dir, service);

        Assert.Throws<InvalidOperationException>(() => _remover.Remove([dir, service, key], set));
        Assert.Throws<InvalidOperationException>(() => _remover.Remove([Finding(LeftoverKind.File, App)], set)); // other kind

        // M1: only the manifest in the trusted backup folder counts, not the caller's in-memory copy
        var forged = set with
        {
            Manifest = set.Manifest with
            {
                Items = [.. set.Manifest.Items, new BackupItem { Kind = LeftoverKind.RegistryKey, Path = key.Path, BackedUp = true }],
            },
        };
        Assert.Throws<InvalidOperationException>(() => _remover.Remove([dir, key], forged));

        _secure.Owners[set.Folder] = OtherUser;
        Assert.Throws<UnsafeBackupFolderException>(() => _remover.Remove([dir], set));

        Assert.Empty(_log); // nothing stopped, nothing deleted
        Assert.True(_fs.File.Exists($@"{App}\foo.exe"));
        Assert.True(_reg.KeyExists(@"HKLM\SOFTWARE\Foo", RegArch.X64));
    }

    [Fact]
    public void Refuses_protected_items_even_if_passed()
    {
        _fs.AddFile(@"C:\Windows\System32\drivers\etc\hosts", new MockFileData("h"));
        _fs.AddFile(@"C:\Windows\Installer\abc.msi", new MockFileData("msi"));
        _fs.AddFile(@"C:\Windows\Installer\def.msi", new MockFileData("msi"));
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _reg.SetValue(@"HKLM\SOFTWARE\Microsoft", "V", 1);
        _reg.SetValue(Services, "V", 1);
        var items = new[]
        {
            Finding(LeftoverKind.File, @"C:\Windows\System32\drivers\etc\hosts"),
            Finding(LeftoverKind.File, @"C:\Windows\Installer\def.msi"), // only a CachedMsi finding may delete it
            Finding(LeftoverKind.Directory, App) with { Protected = true },
            Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Microsoft"),
            Finding(LeftoverKind.RegistryValue, Services, "V"),
            Finding(LeftoverKind.CachedMsi, @"C:\Windows\Installer\abc.msi"),
        };
        var set = Backup(items);

        var results = _remover.Remove(items, set);

        Assert.All(results.Take(5), r =>
        {
            Assert.False(r.Removed, r.Item.Path);
            Assert.Equal(LeftoverRemover.ProtectedMessage, r.Error);
        });
        Assert.True(results[5].Removed, results[5].Error); // the cached package of this product is the one exception
        Assert.False(_fs.File.Exists(@"C:\Windows\Installer\abc.msi"));
        Assert.Equal([@"delete C:\Windows\Installer\abc.msi"], _log);
        Assert.True(_fs.File.Exists(@"C:\Windows\Installer\def.msi"));
        Assert.True(_fs.File.Exists($@"{App}\foo.exe"));
        Assert.True(_reg.KeyExists(@"HKLM\SOFTWARE\Microsoft", RegArch.X64));
        Assert.Equal(1, _reg.GetValues(Services, RegArch.X64)["V"]);
    }

    [Fact]
    public void Skips_InfoOnly_items()
    {
        const string driver = $@"{Services}\FooDrv";
        _reg.SetValue(driver, "Type", 1);
        var info = Finding(LeftoverKind.InfoOnly, driver, confidence: Confidence.Unsafe);
        var set = Backup(info);
        Assert.Empty(set.Manifest.Items); // never backed up because never deleted

        var result = Assert.Single(_remover.Remove([info], set));

        Assert.Equal((info, false, false, (string?)null), (result.Item, result.Removed, result.PendingReboot, result.Error));
        Assert.True(_reg.KeyExists(driver, RegArch.X64));
        Assert.Empty(_log);
    }

    [Fact]
    public void Not_backed_up_items_need_a_separate_confirmation()
    {
        _fs.AddFile($@"{App}\locked.dll", new MockFileData("l") { AllowedFileShare = FileShare.None });
        var file = Finding(LeftoverKind.File, $@"{App}\locked.dll");
        var gone = Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Gone");
        var vanished = Finding(LeftoverKind.Directory, $@"{App}\Vanished");
        var set = Backup(file, gone, vanished);
        Assert.All(set.Manifest.Items, i => Assert.False(i.BackedUp));
        _reg.SetValue(@"HKLM\SOFTWARE\Gone", "New", 1); // appeared after the backup
        _fs.AddFile($@"{App}\Vanished\new.txt", new MockFileData("new"));

        var refused = _remover.Remove([file, gone, vanished], set);

        Assert.Equal(LeftoverRemover.NotBackedUpMessage, refused[0].Error);
        Assert.Equal(LeftoverRemover.NotPresentAtBackupMessage, refused[1].Error);
        Assert.Equal(LeftoverRemover.NotPresentAtBackupMessage, refused[2].Error);
        Assert.All(refused, r => Assert.False(r.Removed));
        Assert.Empty(_log);

        _fs.GetFile($@"{App}\locked.dll").AllowedFileShare = FileShare.ReadWrite | FileShare.Delete; // no longer in use
        var confirmed =_remover.Remove([file, gone, vanished], set, confirmedWithoutBackup: [file, gone, vanished]);

        Assert.True(confirmed[0].Removed, confirmed[0].Error);
        Assert.False(_fs.File.Exists($@"{App}\locked.dll"));
        Assert.Equal(LeftoverRemover.NotPresentAtBackupMessage, confirmed[1].Error); // nothing of it is in the backup
        Assert.Equal(LeftoverRemover.NotPresentAtBackupMessage, confirmed[2].Error);
        Assert.True(_reg.KeyExists(@"HKLM\SOFTWARE\Gone", RegArch.X64));
        Assert.True(_fs.File.Exists($@"{App}\Vanished\new.txt"));
    }

    // ---- Files and folders ----

    [Fact]
    public void Deletes_junction_not_target()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _fs.AddFile($@"{App}\sub\data.txt", new MockFileData("d"));
        _fs.AddFile(@"C:\Target\secret.txt", new MockFileData("secret"));
        _fs.Directory.CreateSymbolicLink($@"{App}\junction", @"C:\Target");
        _fs.Directory.CreateSymbolicLink(@"C:\ProgramData\FooLink", @"C:\Target"); // a finding that is itself a link
        var items = new[] { Finding(LeftoverKind.Directory, App), Finding(LeftoverKind.Directory, @"C:\ProgramData\FooLink") };
        var set = Backup(items);

        var results = _remover.Remove(items, set);

        Assert.All(results, r => Assert.True(r.Removed, r.Error));
        Assert.False(_fs.Directory.Exists(App));
        Assert.False(_fs.Directory.Exists(@"C:\ProgramData\FooLink"));
        Assert.Equal("secret", _fs.File.ReadAllText(@"C:\Target\secret.txt"));
        Assert.Contains($@"delete {App}\junction", _log);
        Assert.DoesNotContain(_log, l => l.Contains(@"C:\Target", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Only_files_listed_in_the_backup_are_deleted_and_new_files_stay()
    {
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _fs.AddFile($@"{App}\sub\a.txt", new MockFileData("a"));
        _fs.AddFile($@"{App}\empty\keep.txt", new MockFileData("k"));
        var dir = Finding(LeftoverKind.Directory, App);
        var set = Backup(dir);
        _fs.AddFile($@"{App}\sub\new.txt", new MockFileData("new")); // appeared after the backup

        var result = Assert.Single(_remover.Remove([dir], set));

        Assert.False(result.Removed);
        Assert.False(result.PendingReboot);
        Assert.Contains(LeftoverRemover.FolderNotEmptyMessage, result.Error);
        Assert.Equal("new", _fs.File.ReadAllText($@"{App}\sub\new.txt"));
        Assert.False(_fs.File.Exists($@"{App}\foo.exe"));
        Assert.False(_fs.File.Exists($@"{App}\sub\a.txt"));
        Assert.False(_fs.Directory.Exists($@"{App}\empty"));
    }

    [Fact]
    public void An_unrecorded_junction_on_the_way_is_refused()
    {
        _fs.AddFile(@"C:\ProgramData\Foo\data.txt", new MockFileData("d"));
        _fs.AddFile(@"C:\Privileged\data.txt", new MockFileData("keep"));
        var dir = Finding(LeftoverKind.Directory, @"C:\ProgramData\Foo");
        var set = Backup(dir);
        // after the backup a standard user swaps the folder for a junction to a privileged folder with the same names
        _fs.Directory.Delete(@"C:\ProgramData\Foo", recursive: true);
        _fs.Directory.CreateSymbolicLink(@"C:\ProgramData\Foo", @"C:\Privileged");

        var result = Assert.Single(_remover.Remove([dir], set));

        Assert.False(result.Removed);
        Assert.Contains(SafePathWalker.LinkRefusal, result.Error);
        Assert.Equal("keep", _fs.File.ReadAllText(@"C:\Privileged\data.txt"));
        Assert.True(_fs.Directory.Exists(@"C:\ProgramData\Foo"));
        Assert.Empty(_log);
    }

    // ---- I2: ancestor state recorded by the scan ----

    [Fact]
    public void Ancestor_swapped_for_a_junction_between_scan_and_backup_is_refused_I2()
    {
        _fs.AddFile(@"C:\Users\TestUser\AppData\Local\Foo\Data\a.txt", new MockFileData("mine"));
        var scanned = Finding(LeftoverKind.Directory, @"C:\Users\TestUser\AppData\Local\Foo\Data") with { ScanAncestors = [] };
        // after the scan, before the backup: the parent becomes a junction into a privileged folder with the same names
        _fs.Directory.Delete(@"C:\Users\TestUser\AppData\Local\Foo", recursive: true);
        _fs.AddFile(@"C:\Privileged\Data\data.txt", new MockFileData("keep"));
        _fs.Directory.CreateSymbolicLink(@"C:\Users\TestUser\AppData\Local\Foo", @"C:\Privileged");
        var set = Backup(scanned);

        // even with "delete without backup" confirmed
        var result = Assert.Single(_remover.Remove([scanned], set, confirmedWithoutBackup: [scanned]));

        Assert.False(result.Removed);
        Assert.Equal(LeftoverRemover.ChangedSinceScanMessage, result.Error);
        Assert.Equal("keep", _fs.File.ReadAllText(@"C:\Privileged\Data\data.txt"));
        Assert.Empty(_log);
    }

    [Fact]
    public void Finding_whose_backup_ancestors_differ_from_the_scan_is_refused_I2()
    {
        _fs.AddFile(@"C:\Privileged\Data\data.txt", new MockFileData("keep"));
        _fs.Directory.CreateSymbolicLink(@"C:\Users\TestUser\AppData\Local\Foo", @"C:\Privileged");
        var unrecorded = Finding(LeftoverKind.Directory, @"C:\Users\TestUser\AppData\Local\Foo\Data");
        var set = Backup(unrecorded); // records the junction as an ancestor
        var scanned = unrecorded with { ScanAncestors = [] }; // the scan saw a plain folder

        var result = Assert.Single(_remover.Remove([scanned], set, confirmedWithoutBackup: [scanned]));

        Assert.False(result.Removed);
        Assert.Equal(LeftoverRemover.ChangedSinceScanMessage, result.Error);
        Assert.Equal("keep", _fs.File.ReadAllText(@"C:\Privileged\Data\data.txt"));
        Assert.Empty(_log);
    }

    [Fact]
    public void A_finding_that_changed_its_kind_since_the_backup_is_left_alone()
    {
        _fs.AddFile($@"{App}\x.dat", new MockFileData("x"));
        var file = Finding(LeftoverKind.File, $@"{App}\x.dat");
        var set = Backup(file);
        _fs.File.Delete($@"{App}\x.dat");
        _fs.AddFile($@"{App}\x.dat\inner.txt", new MockFileData("i")); // now a folder

        var result = Assert.Single(_remover.Remove([file], set));

        Assert.False(result.Removed);
        Assert.NotNull(result.Error);
        Assert.True(_fs.File.Exists($@"{App}\x.dat\inner.txt"));
        Assert.Empty(_log);
    }

    [Fact]
    public void Locked_file_scheduled_for_reboot_then_folder()
    {
        const string locked = $@"{App}\bin\locked.dll";
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _fs.AddFile(locked, new MockFileData("l") { AllowedFileShare = FileShare.None }); // in use: not in the backup
        var dir = Finding(LeftoverKind.Directory, App);
        var set = Backup(dir);
        Assert.False(set.Manifest.Items[0].BackedUp);
        _native.Locked.Add(locked);

        var result = Assert.Single(_remover.Remove([dir], set, confirmedWithoutBackup: [dir]));

        Assert.Equal((true, true, (string?)null), (result.Removed, result.PendingReboot, result.Error));
        Assert.False(_fs.File.Exists($@"{App}\foo.exe"));
        Assert.True(_fs.File.Exists(locked)); // until the reboot
        Assert.Equal([$"reboot {locked}", $@"reboot {App}\bin", $"reboot {App}"],
            _log.Where(l => l.StartsWith("reboot ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"C:\ProgramData\Foo")]
    [InlineData(@"C:\ProgramData\Foo\locked.dll")]
    public void Locked_file_is_not_scheduled_when_a_standard_user_could_change_its_path(string writable)
    {
        const string locked = @"C:\ProgramData\Foo\locked.dll";
        _fs.AddFile(locked, new MockFileData("l"));
        var dir = Finding(LeftoverKind.Directory, @"C:\ProgramData\Foo");
        var set = Backup(dir);
        _native.Locked.Add(locked);
        _native.WritableByNonAdmins.Add(writable);

        var result = Assert.Single(_remover.Remove([dir], set));

        Assert.False(result.Removed);
        Assert.False(result.PendingReboot);
        Assert.Contains(LeftoverRemover.LockedMessage, result.Error);
        Assert.Empty(_native.Scheduled);
        Assert.True(_fs.File.Exists(locked));
    }

    [Fact]
    public void Access_denied_entries_are_not_deleted_and_never_scheduled_for_reboot()
    {
        const string denied = $@"{App}\bin\denied.dll";
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        _fs.AddFile(denied, new MockFileData("d"));
        var dir = Finding(LeftoverKind.Directory, App);
        var set = Backup(dir);
        _native.Denied.Add(denied); // R46: the ACL denies DELETE to the administrator – not "in use"

        var result = Assert.Single(_remover.Remove([dir], set));

        Assert.Equal((false, false), (result.Removed, result.PendingReboot));
        Assert.Contains($"{LeftoverRemover.NotDeletableMessage}: {denied}", result.Error);
        Assert.DoesNotContain(LeftoverRemover.LockedMessage, result.Error);
        Assert.Empty(_native.Scheduled);
        Assert.DoesNotContain(_log, l => l.StartsWith("reboot ", StringComparison.Ordinal));
        Assert.True(_fs.File.Exists(denied));
        Assert.False(_fs.File.Exists($@"{App}\foo.exe"));
    }

    [Fact]
    public void A_container_that_is_or_became_a_link_is_refused()
    {
        _fs.AddFile(@"D:\Vendor\Other\other.exe", new MockFileData("o"));
        _fs.Directory.CreateSymbolicLink(@"C:\ProgramData\Vendor", @"D:\Vendor"); // recorded as a link at backup time
        _fs.AddDirectory(@"C:\ProgramData\Vendor2");
        _fs.AddDirectory(@"D:\Empty");
        Leftover Container(string path) => Finding(LeftoverKind.Directory, path, reason: ScanReasonKeys.PublisherOnly,
            confidence: Confidence.Unsafe);
        _fs.Directory.CreateSymbolicLink(@"C:\ProgramData\Vendor3", @"D:\Empty");
        var items = new[]
        {
            Container(@"C:\ProgramData\Vendor"), Container(@"C:\ProgramData\Vendor2"), Container(@"C:\ProgramData\Vendor3"),
        };
        var set = Backup(items);
        // after the backup the empty container is swapped for a link to an (empty) folder elsewhere
        _fs.Directory.Delete(@"C:\ProgramData\Vendor2");
        _fs.Directory.CreateSymbolicLink(@"C:\ProgramData\Vendor2", @"D:\Empty");
        // ... and the recorded link for an empty real folder: what the link was at backup time still decides
        _fs.Directory.Delete(@"C:\ProgramData\Vendor3");
        _fs.AddDirectory(@"C:\ProgramData\Vendor3");
        var results = _remover.Remove(items, set);

        Assert.All(results, r => Assert.Equal((false, LeftoverRemover.ContainerLinkMessage), (r.Removed, r.Error)));
        Assert.True(_fs.Directory.Exists(@"C:\ProgramData\Vendor"));
        Assert.True(_fs.Directory.Exists(@"C:\ProgramData\Vendor2"));
        Assert.True(_fs.Directory.Exists(@"C:\ProgramData\Vendor3"));
        Assert.True(_fs.File.Exists(@"D:\Vendor\Other\other.exe"));
        Assert.True(_fs.Directory.Exists(@"D:\Empty"));
        Assert.Empty(_log);
    }

    [Fact]
    public void Windows_tasks_below_Microsoft_are_never_deleted()
    {
        _tasks.WithXml(@"\Microsoft\Windows\Defrag\ScheduledDefrag", "<Task/>");
        _tasks.WithXml(@"\microsoft\Foo", "<Task/>");
        _tasks.WithXml(@"\Foo\Updater", "<Task/>");
        var items = new[]
        {
            Finding(LeftoverKind.ScheduledTask, @"\Microsoft\Windows\Defrag\ScheduledDefrag"),
            Finding(LeftoverKind.ScheduledTask, @"\microsoft\Foo"),
            Finding(LeftoverKind.ScheduledTask, @"\Foo\Updater"),
        };
        var set = Backup(items);

        var results = _remover.Remove(items, set);

        Assert.All(results.Take(2), r => Assert.Equal((false, LeftoverRemover.ProtectedMessage), (r.Removed, r.Error)));
        Assert.True(results[2].Removed, results[2].Error);
        Assert.Equal([@"task \Foo\Updater"], _log);
    }

    [Fact]
    public void Keys_below_a_driver_service_are_refused_like_the_service()
    {
        _reg.SetValue($@"{Services}\FooDrv", "Type", 1);
        _reg.SetValue($@"{Services}\FooDrv\Parameters", "V", 1);
        _reg.SetValue(@"HKLM\SYSTEM\ControlSet001\Services\FooFs", "Type", 2);
        _reg.SetValue(@"HKLM\SYSTEM\ControlSet001\Services\FooFs\Instances", "V", 1);
        _reg.SetValue($@"{Services}\FooUnknown\Parameters", "V", 1); // service key without Type
        _reg.SetValue(Svc, "Type", 16);
        _reg.SetValue($@"{Svc}\Parameters", "V", 1);
        var items = new[]
        {
            Finding(LeftoverKind.RegistryKey, $@"{Services}\FooDrv\Parameters"),
            Finding(LeftoverKind.RegistryKey, @"HKLM\SYSTEM\ControlSet001\Services\FooFs\Instances"),
            Finding(LeftoverKind.MsiRegistration, $@"{Services}\FooUnknown\Parameters"),
            Finding(LeftoverKind.RegistryKey, $@"{Svc}\Parameters"),
        };
        var set = Backup(items);

        var results = _remover.Remove(items, set);

        Assert.All(results.Take(3), r => Assert.Equal((false, LeftoverRemover.DriverServiceMessage), (r.Removed, r.Error)));
        Assert.True(results[3].Removed, results[3].Error);
        Assert.Equal([$@"key {Svc}\Parameters"], _log);
        Assert.True(_reg.KeyExists($@"{Services}\FooDrv\Parameters", RegArch.X64));
    }

    private const string UserData = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData";

    [Fact]
    public void A_cached_package_another_product_still_uses_is_refused()
    {
        _fs.AddFile(@"C:\Windows\Installer\shared.msi", new MockFileData("msi"));
        _fs.AddFile(@"C:\Windows\Installer\own.msi", new MockFileData("msi"));
        _reg.SetValue($@"{UserData}\S-1-5-18\Products\OTHER\InstallProperties", "LocalPackage", @"c:\windows\installer\SHARED.msi");
        _reg.SetValue($@"{UserData}\S-1-5-18\Products\OWN\InstallProperties", "LocalPackage", @"C:\Windows\Installer\own.msi");
        var shared = Finding(LeftoverKind.CachedMsi, @"C:\Windows\Installer\shared.msi");
        var own = Finding(LeftoverKind.CachedMsi, @"C:\Windows\Installer\own.msi");
        var registration = Finding(LeftoverKind.MsiRegistration, $@"{UserData}\S-1-5-18\Products\OWN"); // removed with it
        var set = Backup(shared, own, registration);

        var results = _remover.Remove([shared, own, registration], set);

        Assert.Equal((false, LeftoverRemover.MsiPackageInUseMessage), (results[0].Removed, results[0].Error));
        Assert.True(_fs.File.Exists(@"C:\Windows\Installer\shared.msi"));
        Assert.True(results[1].Removed, results[1].Error);
        Assert.True(results[2].Removed, results[2].Error);
        Assert.False(_fs.File.Exists(@"C:\Windows\Installer\own.msi"));
    }

    [Fact]
    public void A_cached_package_is_refused_when_the_registered_products_cannot_be_read()
    {
        _fs.AddFile(@"C:\Windows\Installer\abc.msi", new MockFileData("msi"));
        _reg.SetValue($@"{UserData}\S-1-5-18\Products\OTHER\InstallProperties", "LocalPackage", @"C:\Windows\Installer\x.msi");
        var msi = Finding(LeftoverKind.CachedMsi, @"C:\Windows\Installer\abc.msi");
        var set = Backup(msi);
        _reg.AddUnreadableKey($@"{UserData}\S-1-5-18\Products\OTHER\InstallProperties");

        var result = Assert.Single(_remover.Remove([msi], set));

        Assert.Equal((false, LeftoverRemover.MsiPackageCheckFailedMessage), (result.Removed, result.Error));
        Assert.True(_fs.File.Exists(@"C:\Windows\Installer\abc.msi"));
        Assert.Empty(_log);
    }

    [Fact]
    public void Containers_are_only_deleted_when_empty()
    {
        _fs.AddFile(@"C:\Program Files\Vendor\Foo\foo.exe", new MockFileData("f"));
        _fs.AddFile(@"C:\Program Files\Vendor\Other\other.exe", new MockFileData("o"));
        _fs.AddFile(@"C:\Program Files\Vendor2\Foo\foo.exe", new MockFileData("f"));
        _reg.SetValue(@"HKLM\SOFTWARE\Vendor\Foo", "V", 1);
        _reg.SetValue(@"HKLM\SOFTWARE\Vendor", "", "");
        _reg.SetValue(@"HKLM\SOFTWARE\Vendor3\Foo", "V", 1);
        _reg.SetValue(@"HKLM\SOFTWARE\Vendor3", "Data", 1);
        Leftover Container(LeftoverKind kind, string path, string reason) => Finding(kind, path, reason: reason, confidence: Confidence.Unsafe);
        var items = new[]
        {
            // containers first: they must still run after the other findings
            Container(LeftoverKind.Directory, @"C:\Program Files\Vendor", ScanReasonKeys.PublisherOnly),
            Container(LeftoverKind.Directory, @"C:\Program Files\Vendor2", ScanReasonKeys.InstallFolderUnreliable),
            Container(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Vendor", ScanReasonKeys.PublisherOnly),
            Container(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Vendor3", ScanReasonKeys.PublisherOnly),
            Finding(LeftoverKind.Directory, @"C:\Program Files\Vendor\Foo"),
            Finding(LeftoverKind.Directory, @"C:\Program Files\Vendor2\Foo"),
            Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Vendor\Foo"),
            Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Vendor3\Foo"),
        };
        var set = Backup(items);

        var results = _remover.Remove(items, set);

        Assert.Equal((false, LeftoverRemover.ContainerNotEmptyMessage), (results[0].Removed, results[0].Error));
        Assert.True(_fs.File.Exists(@"C:\Program Files\Vendor\Other\other.exe"));
        Assert.True(results[1].Removed, results[1].Error);
        Assert.False(_fs.Directory.Exists(@"C:\Program Files\Vendor2"));
        Assert.True(results[2].Removed, results[2].Error);
        Assert.False(_reg.KeyExists(@"HKLM\SOFTWARE\Vendor", RegArch.X64));
        Assert.Equal((false, LeftoverRemover.ContainerNotEmptyMessage), (results[3].Removed, results[3].Error));
        Assert.Equal(1, _reg.GetValues(@"HKLM\SOFTWARE\Vendor3", RegArch.X64)["Data"]);
        Assert.All(results.Skip(4), r => Assert.True(r.Removed, r.Error));
        Assert.True(_log.IndexOf(@"delete C:\Program Files\Vendor2\Foo") < _log.IndexOf(@"delete C:\Program Files\Vendor2"));
        Assert.True(_log.IndexOf(@"key HKLM\SOFTWARE\Vendor\Foo") < _log.IndexOf(@"key HKLM\SOFTWARE\Vendor"));
    }

    // ---- Registry ----

    [Fact]
    public void Registry_value_finding_deletes_only_the_value()
    {
        _reg.SetValue(Run, "Foo", "foo.exe");
        _reg.SetValue(Run, "Other", "other.exe");
        var value = Finding(LeftoverKind.RegistryValue, Run, "Foo", ScanReasonKeys.RunValue);
        var set = Backup(value);

        var result = Assert.Single(_remover.Remove([value], set));

        Assert.True(result.Removed, result.Error);
        var values = _reg.GetValues(Run, RegArch.X64);
        Assert.False(values.ContainsKey("Foo"));
        Assert.Equal("other.exe", values["Other"]);
        Assert.Equal([$"value {Run} [Foo]"], _log);
    }

    // P2 (review 2026-12-10): what changed after the backup is never deleted, so nothing is lost that is not saved.

    [Fact]
    public void A_registry_key_changed_since_the_backup_is_kept()
    {
        _reg.SetValue(@"HKLM\SOFTWARE\Foo", "V", 1);
        _reg.SetValue(@"HKLM\SOFTWARE\Bar", "V", 1);
        _reg.SetValue(@"HKLM\SOFTWARE\Baz", "V", 1);
        var added = Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Foo");
        var changed = Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Bar");
        var same = Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Baz");
        var set = Backup(added, changed, same);
        _reg.SetValue(@"HKLM\SOFTWARE\Foo\New", "W", "written after the backup");
        _reg.SetValue(@"HKLM\SOFTWARE\Bar", "V", 2);

        var results = _remover.Remove([added, changed, same], set);

        Assert.Equal((false, LeftoverRemover.ChangedSinceBackupMessage), (results[0].Removed, results[0].Error));
        Assert.Equal((false, LeftoverRemover.ChangedSinceBackupMessage), (results[1].Removed, results[1].Error));
        Assert.True(results[2].Removed, results[2].Error);
        Assert.Equal("written after the backup", _reg.GetValues(@"HKLM\SOFTWARE\Foo\New", RegArch.X64)["W"]);
        Assert.Equal(2, _reg.GetValues(@"HKLM\SOFTWARE\Bar", RegArch.X64)["V"]);
        Assert.Equal([@"key HKLM\SOFTWARE\Baz"], _log);
    }

    [Fact]
    public void A_registry_value_changed_since_the_backup_is_kept()
    {
        _reg.SetValue(Run, "Foo", "foo.exe");
        var value = Finding(LeftoverKind.RegistryValue, Run, "Foo", ScanReasonKeys.RunValue);
        var set = Backup(value);
        _reg.SetValue(Run, "Foo", "other.exe");

        var result = Assert.Single(_remover.Remove([value], set));

        Assert.Equal((false, LeftoverRemover.ChangedSinceBackupMessage), (result.Removed, result.Error));
        Assert.Equal("other.exe", _reg.GetValues(Run, RegArch.X64)["Foo"]);
        Assert.Empty(_log);
    }

    [Fact]
    public void A_service_key_changed_since_the_backup_is_stopped_but_not_deleted()
    {
        _reg.SetValue(Svc, "Type", 16);
        var service = Finding(LeftoverKind.Service, Svc);
        var set = Backup(service);
        _reg.SetValue($@"{Svc}\Parameters", "State", 7);

        var result = Assert.Single(_remover.Remove([service], set));

        Assert.Equal((false, LeftoverRemover.ChangedSinceBackupMessage), (result.Removed, result.Error));
        Assert.Equal(["stop FooSvc"], _log);
        Assert.True(_reg.KeyExists($@"{Svc}\Parameters", RegArch.X64));
    }

    [Fact]
    public void Registry_links_on_the_path_are_refused()
    {
        _reg.SetValue($@"HKU\{Sid}\Software\Vendor\Foo", "V", 1);
        _reg.SetValue($@"HKU\{Sid}\Software\Other\Foo", "V", 1);
        _reg.SetValue($@"HKU\{Sid}\Software\Run", "Foo", "foo.exe");
        var linked = Finding(LeftoverKind.RegistryKey, $@"HKU\{Sid}\Software\Vendor\Foo");
        var unchecked_ = Finding(LeftoverKind.RegistryKey, $@"HKU\{Sid}\Software\Other\Foo");
        var value = Finding(LeftoverKind.RegistryValue, $@"HKU\{Sid}\Software\Run", "Foo");
        var set = Backup(linked, unchecked_, value);
        _reg.AddLink($@"HKU\{Sid}\Software\Vendor");
        _reg.FailLinkCheck($@"HKU\{Sid}\Software\Other\Foo");
        _reg.AddLink($@"HKU\{Sid}\Software\Run");

        var results = _remover.Remove([linked, unchecked_, value], set);

        Assert.All(results, r =>
        {
            Assert.False(r.Removed);
            Assert.Contains(LeftoverRemover.RegistryLinkMessage, r.Error);
        });
        Assert.True(_reg.KeyExists($@"HKU\{Sid}\Software\Vendor\Foo", RegArch.X64));
        Assert.True(_reg.KeyExists($@"HKU\{Sid}\Software\Other\Foo", RegArch.X64));
        Assert.Equal("foo.exe", _reg.GetValues($@"HKU\{Sid}\Software\Run", RegArch.X64)["Foo"]);
        Assert.Empty(_log);
    }

    [Fact]
    public void A_failing_item_is_reported_and_the_others_continue()
    {
        _reg.SetValue(@"HKLM\SOFTWARE\Foo\Sub", "V", 1);
        _tasks.WithXml(@"\Foo\Updater", "<Task/>");
        _fs.AddFile($@"{App}\foo.exe", new MockFileData("exe"));
        var key = Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Foo");
        var task = Finding(LeftoverKind.ScheduledTask, @"\Foo\Updater");
        var dir = Finding(LeftoverKind.Directory, App);
        var set = Backup(key, task, dir);
        _reg.AddUnreadableKey(@"HKLM\SOFTWARE\Foo\Sub"); // access denied since the backup
        _tasks.FailDelete = true;

        var results = _remover.Remove([key, task, dir], set);

        // P2: an unreadable subkey no longer matches the backup, so the key is kept before any partial deletion
        Assert.Equal((false, LeftoverRemover.ChangedSinceBackupMessage), (results[0].Removed, results[0].Error));
        Assert.True(_reg.KeyExists(@"HKLM\SOFTWARE\Foo", RegArch.X64));
        Assert.Equal((false, LeftoverRemover.TaskDeleteFailedMessage), (results[1].Removed, results[1].Error));
        Assert.True(results[2].Removed, results[2].Error);
    }

    // ---- Services and order ----

    [Fact]
    public void Order_services_stopped_before_files()
    {
        _reg.SetValue(Svc, "Type", 16);
        _reg.SetValue(Svc, "ImagePath", $@"{App}\svc.exe");
        _reg.AddLink(@"HKLM\SYSTEM\CurrentControlSet"); // the system's own link is followed
        _fs.AddFile($@"{App}\svc.exe", new MockFileData("exe"));
        _tasks.WithXml(@"\Foo\Updater", "<Task/>");
        _reg.SetValue(Run, "Foo", "foo.exe");
        _reg.SetValue(@"HKLM\SOFTWARE\Foo", "V", 1);
        var items = new[]
        {
            Finding(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Foo"),
            Finding(LeftoverKind.RegistryValue, Run, "Foo"),
            Finding(LeftoverKind.Directory, App),
            Finding(LeftoverKind.Service, Svc),
            Finding(LeftoverKind.ScheduledTask, @"\Foo\Updater"),
        };
        var set = Backup(items);

        var results = _remover.Remove(items, set);

        Assert.Equal(items, results.Select(r => r.Item)); // results in the order of the request
        Assert.All(results, r => Assert.True(r.Removed, r.Error));
        Assert.Equal(
        [
            "stop FooSvc",
            @"task \Foo\Updater",
            $@"delete {App}\svc.exe",
            $"delete {App}",
            $"value {Run} [Foo]",
            @"key HKLM\SOFTWARE\Foo",
            "delete-service FooSvc",
        ], _log);
    }

    [Fact]
    public void Services_are_deleted_through_the_service_manager_and_drivers_never()
    {
        _reg.SetValue(Svc, "Type", 16);
        _reg.SetValue($@"{Services}\FooDrv", "Type", 1);
        _reg.SetValue($@"{Services}\FooMarked", "Type", 32);
        _reg.SetValue($@"{Services}\FooGone", "Type", 16);
        _reg.SetValue($@"{Services}\FooUnknown", "Start", 2);
        var items = new[]
        {
            Finding(LeftoverKind.Service, Svc),
            Finding(LeftoverKind.Service, $@"{Services}\FooDrv"),
            Finding(LeftoverKind.Service, $@"{Services}\FooMarked"),
            Finding(LeftoverKind.Service, $@"{Services}\FooGone"),
            Finding(LeftoverKind.Service, $@"{Services}\FooUnknown"),
        };
        var set = Backup(items);
        _services.FailStop.Add("FooSvc");
        _services.MarkedForDelete.Add("FooMarked");
        _services.Missing.Add("FooGone");

        var results = _remover.Remove(items, set);

        Assert.True(results[0].Removed);
        Assert.Contains(LeftoverRemover.ServiceStopFailedMessage, results[0].Error); // noted, deletion continued
        Assert.Equal((false, LeftoverRemover.DriverServiceMessage), (results[1].Removed, results[1].Error));
        Assert.Equal((true, true, (string?)null), (results[2].Removed, results[2].PendingReboot, results[2].Error));
        Assert.Equal((true, false, (string?)null), (results[3].Removed, results[3].PendingReboot, results[3].Error));
        Assert.False(_reg.KeyExists($@"{Services}\FooGone", RegArch.X64)); // key without service: removed directly
        Assert.Equal((false, LeftoverRemover.DriverServiceMessage), (results[4].Removed, results[4].Error));
        Assert.DoesNotContain(_log, l => l.EndsWith("FooDrv", StringComparison.Ordinal) || l.EndsWith("FooUnknown", StringComparison.Ordinal));
        Assert.True(_reg.KeyExists($@"{Services}\FooDrv", RegArch.X64));
        Assert.Equal(
            ["stop FooSvc", "stop FooMarked", "stop FooGone", "delete-service FooSvc", "delete-service FooMarked",
                "delete-service FooGone", $@"key {Services}\FooGone"],
            _log);
    }
}
