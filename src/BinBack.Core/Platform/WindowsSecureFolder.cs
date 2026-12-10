using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace BinBack.Core.Platform;

/// <summary>
/// <see cref="ISecureFolder"/> over the real file system (R38/R41). All paths must lie at or below
/// <see cref="BaseFolder"/> (default <c>%ProgramData%\BinBack</c>); <see cref="EnsureSecure"/> handles every level
/// from the base folder down to the requested path, so a backup root can never sit below a user-controlled folder.
/// The parent of the base folder (<c>%ProgramData%</c>) is a system folder in which users cannot delete or rename
/// folders created by administrators.
/// </summary>
/// <remarks>
/// Every folder and file created here gets an explicit security descriptor: owner BUILTIN\Administrators and a
/// protected DACL (Administrators + SYSTEM full control). Setting that owner needs an elevated administrator token;
/// otherwise creation fails. Existing folders are never modified (no ACL repair). Owners are judged by
/// <see cref="TrustedOwners"/> (Administrators/SYSTEM only).
/// </remarks>
public sealed class WindowsSecureFolder(string baseFolder) : ISecureFolder
{
    public const string BackupsFolderName = "Backups";
    public const string LogsFolderName = "Logs";

    // Rights that allow changing the folder or its contents (FILE_GENERIC_* bits plus the generic mapping bits that
    // appear unmapped in inherit-only ACEs such as CREATOR OWNER GENERIC_ALL).
    private const FileSystemRights WriteRights =
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes
        | FileSystemRights.WriteAttributes | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    private const int GenericAll = 0x10000000;
    private const int GenericWrite = 0x40000000;

    public WindowsSecureFolder() : this(DefaultBaseFolder)
    {
    }

    /// <summary><c>%ProgramData%\BinBack</c>.</summary>
    public static string DefaultBaseFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "BinBack");

    public string BaseFolder { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseFolder));

    public string BackupsFolder => Path.Combine(BaseFolder, BackupsFolderName);

    public string LogsFolder => Path.Combine(BaseFolder, LogsFolderName);

    /// <summary>Ensures the base folder, <c>Backups</c> and <c>Logs</c>.</summary>
    /// <exception cref="UnsafeBackupFolderException">One of them is unsafe or cannot be created.</exception>
    public void EnsureAppFolders()
    {
        EnsureSecure(BackupsFolder);
        EnsureSecure(LogsFolder);
    }

    public void EnsureSecure(string path)
    {
        var segments = SegmentsBelowBase(path); // rejects a path outside the base before anything is created
        var level = BaseFolder;
        EnsureLevel(level);
        foreach (var segment in segments)
        {
            level = Path.Combine(level, segment);
            EnsureLevel(level);
        }
    }

    public bool CreateDirectory(string path)
    {
        var full = InsideBase(path);
        var descriptor = CreateDirectorySecurity().GetSecurityDescriptorBinaryForm();
        var pinned = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
        try
        {
            var attributes = new SECURITY_ATTRIBUTES
            {
                Length = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                SecurityDescriptor = pinned.AddrOfPinnedObject(),
            };
            if (CreateDirectoryW(full, ref attributes))
                return true; // N5: exactly this call created it
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorAlreadyExists && Directory.Exists(full))
                return false;
            throw new IOException($"'{full}' cannot be created: {new Win32Exception(error).Message}",
                unchecked((int)0x80070000 | error));
        }
        finally
        {
            pinned.Free();
        }
    }

    public Stream CreateFile(string path) =>
        new FileInfo(InsideBase(path)).Create(FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write,
            FileShare.None, 4096, FileOptions.None, CreateFileSecurity());

    public bool HasTrustedOwner(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            FileSystemSecurity security = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Owner);
            return TrustedOwners.IsTrusted(security.GetOwner(typeof(SecurityIdentifier)));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Why the existing folder is unsafe, or null if it is safe. Read-only.</summary>
    public string? FindProblem(string folder)
    {
        try
        {
            var attributes = File.GetAttributes(folder);
            if ((attributes & FileAttributes.Directory) == 0)
                return "not a folder";
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return "is a junction or symbolic link";

            var security = new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            var owner = security.GetOwner(typeof(SecurityIdentifier));
            if (!TrustedOwners.IsTrusted(owner))
                return $"owner {Describe(owner)} is not Administrators or SYSTEM";

            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                var rights = (int)rule.FileSystemRights;
                if (rule.AccessControlType == AccessControlType.Allow && !TrustedOwners.IsTrusted(rule.IdentityReference)
                    && ((rights & (int)WriteRights) != 0 || (rights & (GenericAll | GenericWrite)) != 0))
                    return $"{Describe(rule.IdentityReference)} has write access";
            }
            return null;
        }
        catch (Exception ex)
        {
            return $"cannot be checked: {ex.Message}";
        }
    }

    /// <summary>The path's segments below <see cref="BaseFolder"/>; throws if the path is not at or below it.</summary>
    private string[] SegmentsBelowBase(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var relative = Path.GetRelativePath(BaseFolder, full);
        if (relative == ".")
            return [];
        if (Path.IsPathRooted(relative) || relative.Split('\\').Any(s => s == ".."))
            throw new UnsafeBackupFolderException(full, $"not inside '{BaseFolder}'");
        return relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
    }

    private string InsideBase(string path)
    {
        if (SegmentsBelowBase(path).Length == 0)
            throw new UnsafeBackupFolderException(path, "the base folder itself cannot be created here");
        return Path.GetFullPath(path);
    }

    private void EnsureLevel(string folder)
    {
        if (!Directory.Exists(folder) && !File.Exists(folder))
        {
            try
            {
                new DirectoryInfo(folder).Create(CreateDirectorySecurity());
            }
            catch (Exception ex)
            {
                throw new UnsafeBackupFolderException(folder, $"cannot be created: {ex.Message}", ex);
            }
        }

        // also after creating: someone may have created it first (then our security was not applied)
        if (FindProblem(folder) is { } problem)
            throw new UnsafeBackupFolderException(folder, problem);
    }

    private static DirectorySecurity CreateDirectorySecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(TrustedOwners.Administrators);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { TrustedOwners.Administrators, TrustedOwners.LocalSystem })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit,
                PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private static FileSecurity CreateFileSecurity()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(TrustedOwners.Administrators);
        foreach (var sid in new[] { TrustedOwners.Administrators, TrustedOwners.LocalSystem })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    private const int ErrorAlreadyExists = 183;

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string pathName, ref SECURITY_ATTRIBUTES securityAttributes);

    private static string Describe(IdentityReference? identity)
    {
        if (identity is null)
            return "(none)";
        try
        {
            return identity.Translate(typeof(NTAccount)).Value;
        }
        catch (Exception)
        {
            return identity.Value;
        }
    }
}
