using System.Security.AccessControl;
using System.Security.Principal;
using BinBack.Core.Platform;
using BinBack.Core.Safety;

namespace BinBack.Core.Tests.Platform;

/// <summary>
/// R44 against the real file system, only inside a fresh temp folder that is removed afterwards (junctions are removed
/// as links, never followed). The ACL checks additionally read (never change) the security of system folders.
/// <see cref="WindowsNativeFileOps.MoveFileExDelayed"/> is not called: it would change the machine's boot-time
/// operations.
/// </summary>
public sealed class WindowsNativeFileOpsTests : IDisposable
{
    // long-name form: final paths are compared with it (an 8.3 temp root such as RUNNER~1 would be refused by R42)
    private readonly string _temp = Path.Combine(PathNormalizer.Normalize(Path.GetTempPath()), $"BinBack.Tests.{Guid.NewGuid():N}");
    private readonly WindowsNativeFileOps _ops = new();

    public WindowsNativeFileOpsTests() => Directory.CreateDirectory(_temp);

    public void Dispose() => WindowsRestoreTargetTests.Remove(new DirectoryInfo(_temp));

    private string Create(string relative, string content = "x")
    {
        var path = Path.Combine(_temp, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Deletes_a_junction_itself_and_never_its_target_content()
    {
        var keep = Create(@"target\keep.txt", "keep");
        var link = Path.Combine(_temp, "app", "junction");
        TestJunction.Create(link, Path.Combine(_temp, "target"));

        var asFolder = _ops.Delete(link, DeleteEntryKind.Directory, []); // a link where a folder was recorded
        Assert.Equal(NativeDeleteStatus.Refused, asFolder.Status);
        Assert.True(Directory.Exists(link));

        var result = _ops.Delete(link, DeleteEntryKind.Link, []);

        Assert.Equal(NativeDeleteStatus.Deleted, result.Status);
        Assert.False(Directory.Exists(link));
        Assert.Equal("keep", File.ReadAllText(keep));
    }

    [Fact]
    public void Refuses_paths_through_an_unrecorded_junction_and_follows_a_recorded_one()
    {
        var file = Create(@"real\Foo\a.txt");
        var link = Path.Combine(_temp, "link");
        TestJunction.Create(link, Path.Combine(_temp, "real"));
        var viaLink = Path.Combine(link, "Foo", "a.txt");

        var refused = _ops.Delete(viaLink, DeleteEntryKind.File, []);

        Assert.Equal(NativeDeleteStatus.Refused, refused.Status);
        Assert.Contains(SafePathWalker.LinkRefusal, refused.Detail);
        Assert.True(File.Exists(file));

        var recorded = new WindowsRestoreTarget().RecordAncestors(Path.Combine(link, "Foo"));
        var deleted = _ops.Delete(viaLink, DeleteEntryKind.File, recorded);

        Assert.Equal(NativeDeleteStatus.Deleted, deleted.Status);
        Assert.False(File.Exists(file));
        Assert.True(Directory.Exists(Path.Combine(_temp, "real", "Foo")));
    }

    [Fact]
    public void Deletes_files_and_only_empty_folders_of_the_recorded_kind()
    {
        var file = Create(@"app\sub\a.txt");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        var sub = Path.GetDirectoryName(file)!;

        var notEmpty = _ops.Delete(sub, DeleteEntryKind.Directory, []);
        Assert.Equal(NativeDeleteStatus.NotEmpty, notEmpty.Status);
        Assert.True(SafePathWalker.SamePath(sub, notEmpty.FinalPath!));

        Assert.Equal(NativeDeleteStatus.Refused, _ops.Delete(file, DeleteEntryKind.Directory, []).Status);
        Assert.Equal(NativeDeleteStatus.Refused, _ops.Delete(sub, DeleteEntryKind.File, []).Status);
        Assert.True(File.Exists(file));

        Assert.Equal(NativeDeleteStatus.Deleted, _ops.Delete(file, DeleteEntryKind.File, []).Status); // read-only too
        Assert.Equal(NativeDeleteStatus.Deleted, _ops.Delete(sub, DeleteEntryKind.Directory, []).Status);
        Assert.False(Directory.Exists(sub));

        Assert.Equal(NativeDeleteStatus.NotFound, _ops.Delete(sub, DeleteEntryKind.Directory, []).Status);
        Assert.Equal(NativeDeleteStatus.NotFound, _ops.Delete(Path.Combine(_temp, "missing", "x.txt"), DeleteEntryKind.File, []).Status);
    }

    [Fact]
    public void A_file_in_use_is_reported_locked_with_its_final_path()
    {
        var file = Create(@"app\in-use.dll");

        NativeDeleteResult result;
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read)) // no FILE_SHARE_DELETE
            result = _ops.Delete(file, DeleteEntryKind.File, []);

        Assert.Equal(NativeDeleteStatus.Locked, result.Status);
        Assert.True(SafePathWalker.SamePath(file, result.FinalPath!));
        Assert.False(result.FinalPath!.StartsWith(@"\\?\", StringComparison.Ordinal));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void A_file_whose_permissions_deny_deletion_is_access_denied_not_locked()
    {
        var file = Create(@"app\denied.dll");
        var folder = new DirectoryInfo(Path.GetDirectoryName(file)!);
        var user = WindowsIdentity.GetCurrent().User!;
        var denyFile = new FileSystemAccessRule(user, FileSystemRights.Delete, AccessControlType.Deny);
        var denyChild = new FileSystemAccessRule(user, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny);
        var fileInfo = new FileInfo(file);
        var fileAcl = fileInfo.GetAccessControl();
        fileAcl.AddAccessRule(denyFile);
        fileInfo.SetAccessControl(fileAcl);
        var folderAcl = folder.GetAccessControl();
        folderAcl.AddAccessRule(denyChild);
        folder.SetAccessControl(folderAcl);
        NativeDeleteResult result;
        try
        {
            result = _ops.Delete(file, DeleteEntryKind.File, []);
        }
        finally
        {
            // the test's own temp folder: take the deny entries back so it can be cleaned up
            folderAcl = folder.GetAccessControl();
            folderAcl.RemoveAccessRule(denyChild);
            folder.SetAccessControl(folderAcl);
            fileAcl = fileInfo.GetAccessControl();
            fileAcl.RemoveAccessRule(denyFile);
            fileInfo.SetAccessControl(fileAcl);
        }

        Assert.Equal(NativeDeleteStatus.AccessDenied, result.Status); // R46: never a delete-on-reboot candidate
        Assert.Null(result.FinalPath);
        Assert.True(File.Exists(file));
    }

    // R44b judgement of crafted descriptors (SDDL); BA = Administrators, SY = SYSTEM, BU = Users, AU = Authenticated Users
    [Theory]
    [InlineData("O:S-1-5-21-1000-2000-3000-1001D:P(A;;FA;;;BA)(A;;FA;;;SY)", WindowsNativeFileOps.WriteMask, true)] // user owner
    [InlineData("O:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;BU)", WindowsNativeFileOps.WriteMask, false)]
    [InlineData("O:SYD:P(A;;FA;;;S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464)(A;;FRFX;;;BU)",
        WindowsNativeFileOps.WriteMask, false)] // TrustedInstaller
    [InlineData("O:BAD:P(A;;FA;;;BA)(A;;GW;;;BU)", WindowsNativeFileOps.WriteMask, true)]
    [InlineData("O:BAD:P(A;;FA;;;BA)(A;;GA;;;BU)", WindowsNativeFileOps.WriteMask, true)]
    [InlineData("O:BAD:P(A;;FA;;;BA)(A;OICIIO;FA;;;BU)", WindowsNativeFileOps.WriteMask, false)] // inherit-only
    [InlineData("O:BAD:P(A;;FA;;;BA)(A;OICIIO;GA;;;CO)", WindowsNativeFileOps.WriteMask, false)]
    [InlineData("O:BAD:P(A;;FA;;;BA)(A;;FA;;;CO)", WindowsNativeFileOps.WriteMask, true)] // CREATOR OWNER on the object
    [InlineData("O:BAD:NO_ACCESS_CONTROL", WindowsNativeFileOps.WriteMask, true)] // NULL DACL
    [InlineData("O:BAD:P(D;;FA;;;BU)(D;;FA;;;WD)", WindowsNativeFileOps.WriteMask, false)] // deny only
    [InlineData("O:BAD:P(A;;FA;;;BA)(A;;0x4;;;AU)", WindowsNativeFileOps.WriteMask, true)] // add subdirectory
    [InlineData("O:BAD:P(A;;FA;;;BA)(A;;0x4;;;AU)", WindowsNativeFileOps.RootMask, false)] // ... allowed on a volume root
    [InlineData("O:BAD:P(A;;FA;;;BA)(A;;0x40;;;AU)", WindowsNativeFileOps.RootMask, true)] // delete child never
    public void GrantsWriteToOthers_judges_owner_and_applying_allow_entries(string sddl, int mask, bool expected) =>
        Assert.Equal(expected, WindowsNativeFileOps.GrantsWriteToOthers(new RawSecurityDescriptor(sddl), mask));

    [Fact]
    public void IsReparsePoint_reports_links_without_following_them()
    {
        var folder = Path.Combine(_temp, "folder");
        Directory.CreateDirectory(folder);
        var link = Path.Combine(_temp, "link");
        TestJunction.Create(link, folder);

        Assert.True(_ops.IsReparsePoint(link));
        Assert.False(_ops.IsReparsePoint(folder));
        Assert.True(_ops.IsReparsePoint(Path.Combine(_temp, "missing"))); // unknown: fail closed
    }

    [Fact]
    public void IsWritableByNonAdmins_flags_user_folders_but_not_system_folders_read_only()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);

        Assert.True(_ops.IsWritableByNonAdmins(_temp)); // owned by the (non-admin or medium) test user
        Assert.True(_ops.IsWritableByNonAdmins(Create("file.txt")));
        Assert.True(_ops.IsWritableByNonAdmins(Path.Combine(_temp, "missing"))); // unknown: fail closed
        Assert.False(_ops.IsWritableByNonAdmins(programFiles));
        Assert.False(_ops.IsWritableByNonAdmins(system32));
        Assert.False(_ops.IsWritableByNonAdmins(Path.Combine(system32, "kernel32.dll")));
        Assert.False(_ops.IsWritableByNonAdmins(Path.GetPathRoot(system32)!)); // users may only add folders to the root
    }
}
