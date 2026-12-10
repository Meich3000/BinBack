using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Native = BinBack.Core.Platform.WindowsRestoreTarget.Native;

namespace BinBack.Core.Platform;

/// <summary>
/// <see cref="INativeFileOps"/> over kernel32/ntdll/advapi32 (R44, R44b). Reuses the pinned walk of
/// <see cref="WindowsRestoreTarget"/>: every folder on the way stays open with share mode READ only (nobody can rename,
/// delete or swap it while the entry is deleted), links on the way only if recorded at backup time
/// (<see cref="SafePathWalker.WalkExisting"/>), each pinned component checked against its pinned parent (R42).
/// <list type="bullet">
/// <item>The entry is opened with <c>NtCreateFile(FILE_OPEN)</c> relative to the pinned parent handle with
/// <c>FILE_OPEN_REPARSE_POINT</c> + <c>OBJ_DONT_REPARSE</c> and <c>DELETE</c> access (share read/write/delete, so it
/// does not block others), checked for the recorded kind (<c>FileAttributeTagInfo</c>; only name-surrogate tags are
/// links) and for <c>FinalPath == parent pin + name</c>, then deleted through that handle with
/// <c>FileDispositionInfoEx</c> (<c>DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE</c>; without POSIX semantics,
/// then the classic <c>FileDispositionInfo</c>, where a file system does not support them). A junction/symbolic link
/// opened this way is deleted as the link itself.</item>
/// <item><see cref="IsWritableByNonAdmins"/> reads owner and DACL through a handle opened with
/// <c>FILE_FLAG_OPEN_REPARSE_POINT</c> (<c>GetSecurityInfo</c>) and judges the raw ACEs: inherit-only ACEs do not apply
/// to the object itself; deny ACEs are not credited; unknown ACE types and a missing (NULL) DACL count as writable.</item>
/// <item><see cref="MoveFileExDelayed"/>: <c>MoveFileExW(path, NULL, MOVEFILE_DELAY_UNTIL_REBOOT)</c> (needs
/// administrator rights; recorded in <c>PendingFileRenameOperations</c>).</item>
/// </list>
/// </summary>
public sealed class WindowsNativeFileOps : INativeFileOps
{
    public const string ChangedRefusal = "seit der Sicherung verändert – nicht gelöscht";
    public const string MisplacedRefusal = "liegt nicht im erwarteten Ordner – nicht gelöscht";

    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private static readonly SecurityIdentifier TrustedInstaller = new(TrustedInstallerSid);

    // directory: add file, add subdirectory, write EA, delete child, write attributes; DELETE, WRITE_DAC, WRITE_OWNER;
    // generic write/all (may appear unmapped)
    internal const int WriteMask = 0x2 | 0x4 | 0x10 | 0x40 | 0x100 | 0x10000 | 0x40000 | 0x80000 | 0x40000000 | 0x10000000;

    // volume root: standard users may create folders (AD) there by default; what lets them replace an existing child is
    // delete-child (or rewriting the DACL/owner)
    internal const int RootMask = 0x40 | 0x40000 | 0x80000 | 0x10000000;

    public NativeDeleteResult Delete(string path, DeleteEntryKind kind, IReadOnlyList<ReparseAncestor> allowed)
    {
        if (!Path.IsPathFullyQualified(path))
            return Result(NativeDeleteStatus.Refused, detail: $"kein absoluter Pfad: {path}");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var name = Path.GetFileName(full);
        var parent = Path.GetDirectoryName(full);
        if (parent is null || name.Length == 0)
            return Result(NativeDeleteStatus.Refused, detail: $"Laufwerkswurzel wird nie gelöscht: {path}");

        try
        {
            using var pins = new WindowsRestoreTarget.PinnedComponents(null);
            var walk = SafePathWalker.WalkExisting(parent, allowed, pins);
            if (walk.Missing || walk.Failure?.Status == RestoreTargetStatus.Conflict) // a file where a folder is needed
                return Result(NativeDeleteStatus.NotFound);
            if (walk.Failure is { } failure)
                return Result(NativeDeleteStatus.Refused, detail: failure.Detail);

            var expected = Path.Join(pins.FinalPath(walk.Path!), name);
            var options = kind switch
            {
                DeleteEntryKind.File => Native.FILE_NON_DIRECTORY_FILE,
                DeleteEntryKind.Directory => Native.FILE_DIRECTORY_FILE,
                _ => 0u,
            };
            var status = Native.OpenIn(pins.Pinned(walk.Path!), name, Native.DELETE | Native.FILE_READ_ATTRIBUTES | Native.SYNCHRONIZE,
                FileShare.ReadWrite | FileShare.Delete, Native.FILE_OPEN, options, out var handle);
            using (handle)
            {
                if (status < 0)
                    return OpenFailure(status, expected, full);
                return DeleteOpened(handle, kind, expected, full);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            return Result(NativeDeleteStatus.Failed, detail: ex.Message);
        }
    }

    private static NativeDeleteResult OpenFailure(int status, string expected, string path) => status switch
    {
        Nt.ObjectNameNotFound or Nt.ObjectPathNotFound or Nt.NoSuchFile => Result(NativeDeleteStatus.NotFound),
        // R46: denied by the ACL at open time is not "in use" – never a candidate for delete-on-reboot
        Nt.AccessDenied => Result(NativeDeleteStatus.AccessDenied, detail: path),
        Nt.SharingViolation or Nt.DeletePending => LocalPath(expected) is { } local
            ? Result(NativeDeleteStatus.Locked, local)
            : Result(NativeDeleteStatus.Refused, detail: $"{SafePathWalker.NotLocalDriveRefusal}: {path}"),
        Nt.FileIsADirectory or Nt.NotADirectory or Nt.ReparsePointEncountered =>
            Result(NativeDeleteStatus.Refused, detail: $"{ChangedRefusal}: {path}"),
        _ => Result(NativeDeleteStatus.Failed, detail: new Win32Exception(Native.RtlNtStatusToDosError(status)).Message),
    };

    private static NativeDeleteResult DeleteOpened(SafeFileHandle handle, DeleteEntryKind kind, string expected, string path)
    {
        var attributes = Native.Attributes(handle, out var nameSurrogate);
        var isLink = (attributes & FileAttributes.ReparsePoint) != 0 && nameSurrogate;
        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        var matches = kind switch
        {
            DeleteEntryKind.File => !isLink && !isDirectory,
            DeleteEntryKind.Directory => !isLink && isDirectory,
            _ => isLink,
        };
        if (!matches)
            return Result(NativeDeleteStatus.Refused, detail: $"{ChangedRefusal}: {path}");

        // R42: the opened entry must be its pinned parent's child (cannot differ for a relative open; checked anyway)
        var final = Native.TryFinalPath(handle);
        if (final is null || !SafePathWalker.SamePath(final, expected) || LocalPath(final) is not { } local)
            return Result(NativeDeleteStatus.Refused, detail: $"{MisplacedRefusal}: {path}");

        if (MarkForDeletion(handle, out var error))
            return Result(NativeDeleteStatus.Deleted);
        return error switch
        {
            Win32.DirNotEmpty => Result(NativeDeleteStatus.NotEmpty, local),
            Win32.AccessDenied or Win32.SharingViolation or Win32.LockViolation or Win32.UserMappedFile =>
                Result(NativeDeleteStatus.Locked, local),
            Win32.FileNotFound => Result(NativeDeleteStatus.NotFound),
            _ => Result(NativeDeleteStatus.Failed, detail: new Win32Exception(error).Message),
        };
    }

    /// <summary>
    /// Deletion on close through the handle: POSIX semantics (the name disappears at once even if others still have
    /// the file open with share-delete) and ignoring the read-only attribute; on file systems without these flags
    /// (<c>ERROR_INVALID_PARAMETER</c>/<c>ERROR_NOT_SUPPORTED</c>) without POSIX semantics, then classic.
    /// </summary>
    private static bool MarkForDeletion(SafeFileHandle handle, out int error)
    {
        foreach (var flags in new[] { DispositionDelete | DispositionPosix | DispositionIgnoreReadOnly, DispositionDelete | DispositionIgnoreReadOnly })
        {
            var info = new FILE_DISPOSITION_INFO_EX { Flags = flags };
            if (SetFileInformationByHandle(handle, FileDispositionInfoEx, ref info, (uint)Marshal.SizeOf<FILE_DISPOSITION_INFO_EX>()))
            {
                error = 0;
                return true;
            }
            error = Marshal.GetLastPInvokeError();
            if (error is not (Win32.InvalidParameter or Win32.NotSupported or Win32.InvalidFunction))
                return false;
        }

        if (Native.MarkForDeletion(handle))
        {
            error = 0;
            return true;
        }
        error = Marshal.GetLastPInvokeError();
        return false;
    }

    /// <summary>A final path (<c>\\?\C:\…</c>) as plain local path; null for UNC and device paths.</summary>
    private static string? LocalPath(string final)
    {
        var local = final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final[4..] : final;
        return local.Length >= 3 && SafePathWalker.IsDriveRoot(local[..3]) ? local : null;
    }

    private static NativeDeleteResult Result(NativeDeleteStatus status, string? finalPath = null, string? detail = null) =>
        new(status, finalPath, detail);

    // ---- R44b ----

    public bool IsWritableByNonAdmins(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path))
                return true;
            using var handle = Native.CreateFileW(Extended(path), ReadControl, FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero, FileMode.Open, Native.FILE_FLAG_BACKUP_SEMANTICS | Native.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
            if (handle.IsInvalid)
                return true;
            var descriptor = ReadSecurity(handle);
            var full = Path.GetFullPath(path);
            var mask = full.Length == 3 && SafePathWalker.IsDriveRoot(full) ? RootMask : WriteMask;
            return descriptor is null || GrantsWriteToOthers(descriptor, mask);
        }
        catch (Exception)
        {
            return true; // cannot be checked: fail closed
        }
    }

    /// <summary>R44b judgement of one security descriptor (see <see cref="INativeFileOps.IsWritableByNonAdmins"/>).</summary>
    internal static bool GrantsWriteToOthers(RawSecurityDescriptor descriptor, int mask)
    {
        if (!IsTrusted(descriptor.Owner) || descriptor.DiscretionaryAcl is not { } dacl
            || (descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0)
            return true; // the owner may always rewrite the DACL; a NULL DACL grants everyone everything

        foreach (var ace in dacl)
        {
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0)
                continue; // only inherited by new children, does not apply here
            if (ace is not KnownAce known)
                return true; // unknown ACE type: cannot be judged
            if (known.AceType is AceType.AccessDenied or AceType.AccessDeniedObject or AceType.AccessDeniedCallback
                or AceType.AccessDeniedCallbackObject or AceType.SystemAudit or AceType.SystemAuditObject
                or AceType.SystemAuditCallback or AceType.SystemAuditCallbackObject or AceType.SystemAlarm
                or AceType.SystemAlarmObject or AceType.SystemAlarmCallback or AceType.SystemAlarmCallbackObject)
                continue; // grants nothing
            if ((known.AccessMask & mask) != 0 && !IsTrusted(known.SecurityIdentifier))
                return true;
        }
        return false;
    }

    private static bool IsTrusted(SecurityIdentifier? sid) =>
        sid is not null && (sid == TrustedOwners.Administrators || sid == TrustedOwners.LocalSystem || sid == TrustedInstaller);

    private static RawSecurityDescriptor? ReadSecurity(SafeFileHandle handle)
    {
        var error = GetSecurityInfo(handle, SeFileObject, OwnerSecurityInformation | DaclSecurityInformation,
            out _, out _, out _, out _, out var descriptor);
        if (error != 0)
            return null;
        try
        {
            var length = GetSecurityDescriptorLength(descriptor);
            var bytes = new byte[length];
            Marshal.Copy(descriptor, bytes, 0, (int)length);
            return new RawSecurityDescriptor(bytes, 0);
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    public bool IsReparsePoint(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            return true;
        var attributes = GetFileAttributesW(Extended(path));
        return attributes == InvalidFileAttributes || (attributes & (uint)FileAttributes.ReparsePoint) != 0;
    }

    public bool MoveFileExDelayed(string path) =>
        Path.IsPathFullyQualified(path) && MoveFileExW(Extended(path), null, MoveFileDelayUntilReboot);

    /// <summary>A normalized local path with the <c>\\?\</c> prefix (no length limit, no further name parsing).</summary>
    private static string Extended(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) ? path : @"\\?\" + Path.GetFullPath(path);

    // ---- interop ----

    private const uint ReadControl = 0x00020000;
    private const int FileDispositionInfoEx = 21;
    private const uint DispositionDelete = 0x1;
    private const uint DispositionPosix = 0x2;
    private const uint DispositionIgnoreReadOnly = 0x10;
    private const int SeFileObject = 1;
    private const uint OwnerSecurityInformation = 0x1;
    private const uint DaclSecurityInformation = 0x4;
    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const uint MoveFileDelayUntilReboot = 0x4;

    private static class Nt
    {
        public const int NoSuchFile = unchecked((int)0xC000000F);
        public const int AccessDenied = unchecked((int)0xC0000022);
        public const int ObjectNameNotFound = unchecked((int)0xC0000034);
        public const int ObjectPathNotFound = unchecked((int)0xC000003A);
        public const int SharingViolation = unchecked((int)0xC0000043);
        public const int DeletePending = unchecked((int)0xC0000056);
        public const int FileIsADirectory = unchecked((int)0xC00000BA);
        public const int NotADirectory = unchecked((int)0xC0000103);
        public const int ReparsePointEncountered = unchecked((int)0xC000050B);
    }

    private static class Win32
    {
        public const int InvalidFunction = 1;
        public const int FileNotFound = 2;
        public const int AccessDenied = 5;
        public const int SharingViolation = 32;
        public const int LockViolation = 33;
        public const int NotSupported = 50;
        public const int InvalidParameter = 87;
        public const int DirNotEmpty = 145;
        public const int UserMappedFile = 1224;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_DISPOSITION_INFO_EX
    {
        public uint Flags;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref FILE_DISPOSITION_INFO_EX info, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existingFileName, string? newFileName, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string fileName);

    [DllImport("advapi32.dll")]
    private static extern int GetSecurityInfo(SafeFileHandle handle, int objectType, uint securityInfo, out IntPtr owner,
        out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr securityDescriptor);

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(IntPtr securityDescriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
