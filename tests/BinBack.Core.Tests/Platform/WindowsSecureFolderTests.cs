using System.Security.AccessControl;
using System.Security.Principal;
using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Platform;

/// <summary>
/// R38 checks against real folders. Existing system folders are only read; creation is only tried below a fresh temp
/// folder, which is removed afterwards. Never touches %ProgramData%\BinBack.
/// </summary>
public class WindowsSecureFolderTests
{
    private static readonly string System32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
    private static readonly string ProgramData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    [Fact]
    public void Existing_system_folder_with_foreign_owner_is_reported_unsafe_read_only()
    {
        Assert.Contains("owner", new WindowsSecureFolder(System32).FindProblem(System32)); // owner TrustedInstaller
        Assert.False(new WindowsSecureFolder(System32).HasTrustedOwner(System32));

        var ex = Assert.Throws<UnsafeBackupFolderException>(() => new WindowsSecureFolder(System32).EnsureSecure(System32));
        Assert.Equal(System32, ex.FolderPath, ignoreCase: true);
    }

    [Fact]
    public void ProgramData_is_owned_by_system_but_writable_by_users()
    {
        var folder = new WindowsSecureFolder(ProgramData);

        Assert.True(folder.HasTrustedOwner(ProgramData)); // owner SYSTEM
        Assert.Contains("write access", folder.FindProblem(ProgramData)); // Users may create folders
        Assert.False(folder.HasTrustedOwner(Path.Combine(ProgramData, Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void Folders_owned_by_the_process_user_are_not_trusted()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"BinBack.Tests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp); // owned by the user running the tests (non-elevated)
        File.WriteAllText(Path.Combine(temp, "manifest.json"), "{}");
        try
        {
            var folder = new WindowsSecureFolder(temp);
            using var identity = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return; // elevated: the default owner is Administrators, nothing to show here

            Assert.False(folder.HasTrustedOwner(temp)); // R41
            Assert.False(folder.HasTrustedOwner(Path.Combine(temp, "manifest.json")));
            Assert.Contains("owner", folder.FindProblem(temp));
            Assert.ThrowsAny<Exception>(() => folder.CreateFile(Path.Combine(temp, "new.json"))); // owner Administrators needs elevation
            Assert.False(File.Exists(Path.Combine(temp, "new.json")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void Paths_outside_the_base_folder_are_rejected_before_anything_is_created()
    {
        var baseFolder = Path.Combine(Path.GetTempPath(), $"BinBack.Tests.{Guid.NewGuid():N}");

        Assert.Throws<UnsafeBackupFolderException>(() => new WindowsSecureFolder(baseFolder).EnsureSecure(@"C:\Elsewhere"));
        Assert.Throws<UnsafeBackupFolderException>(() => new WindowsSecureFolder(baseFolder).EnsureSecure($@"{baseFolder}\..\Other"));
        Assert.False(Directory.Exists(baseFolder));
    }

    [Fact]
    public void Creates_protected_admin_only_folders_when_elevated_and_refuses_otherwise()
    {
        var baseFolder = Path.Combine(Path.GetTempPath(), $"BinBack.Tests.{Guid.NewGuid():N}");
        var folder = new WindowsSecureFolder(baseFolder);
        using var identity = WindowsIdentity.GetCurrent();
        var elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        try
        {
            if (!elevated)
            {
                // owner Administrators can only be set from an elevated token: nothing is created
                Assert.Throws<UnsafeBackupFolderException>(folder.EnsureAppFolders);
                Assert.False(Directory.Exists(baseFolder));
                return;
            }

            folder.EnsureAppFolders();
            folder.EnsureAppFolders(); // existing safe folders pass unchanged

            foreach (var path in new[] { baseFolder, folder.BackupsFolder, folder.LogsFolder })
            {
                Assert.Null(folder.FindProblem(path));
                var security = new DirectoryInfo(path).GetAccessControl();
                Assert.True(security.AreAccessRulesProtected);
                var sids = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                    .Cast<FileSystemAccessRule>().Select(r => r.IdentityReference.Value).Distinct().Order().ToList();
                Assert.Equal(["S-1-5-18", "S-1-5-32-544"], sids);
            }

            // R41: what the app writes inside gets owner Administrators and the same protected DACL
            var sub = Path.Combine(folder.BackupsFolder, "sub");
            folder.CreateDirectory(sub);
            using (var stream = folder.CreateFile(Path.Combine(sub, "manifest.json")))
                stream.WriteByte(0x7B);
            Assert.Throws<IOException>(() => folder.CreateFile(Path.Combine(sub, "manifest.json")));
            foreach (var path in new[] { sub, Path.Combine(sub, "manifest.json") })
            {
                Assert.True(folder.HasTrustedOwner(path));
                FileSystemSecurity security = Directory.Exists(path)
                    ? new DirectoryInfo(path).GetAccessControl()
                    : new FileInfo(path).GetAccessControl();
                Assert.Equal("S-1-5-32-544", security.GetOwner(typeof(SecurityIdentifier))!.Value);
                Assert.True(security.AreAccessRulesProtected);
            }
        }
        finally
        {
            if (Directory.Exists(baseFolder))
                Directory.Delete(baseFolder, recursive: true);
        }
    }
}
