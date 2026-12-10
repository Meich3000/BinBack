using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BinBack.Core.Platform;

/// <summary>
/// <see cref="IRestoreTarget"/> over kernel32/ntdll (R40, R42).
/// <list type="bullet">
/// <item>Pinning: every directory/link component is opened with <c>FILE_FLAG_BACKUP_SEMANTICS |
/// FILE_FLAG_OPEN_REPARSE_POINT</c>, list access and share mode READ only (so nobody can rename, delete or open it for
/// writing while it is held) and checked with <c>GetFileInformationByHandleEx(FileAttributeTagInfo)</c>. Only
/// name-surrogate reparse tags (junctions, symbolic links) count as links; others (e.g. cloud-file placeholders) do not
/// redirect and are treated as folders. All handles stay open until the operation is finished.</item>
/// <item>R42 parent check: <c>FILE_FLAG_OPEN_REPARSE_POINT</c> only protects the last component — later opens by name
/// re-resolve the ancestors. So every pinned component (folder or link) and everything created must have the final path
/// (<c>GetFinalPathNameByHandleW</c>) of its pinned parent plus its own name; otherwise it is
/// <see cref="PathComponentKind.Redirected"/>/refused and whatever this call created there is deleted through its own
/// handle.</item>
/// <item>Folders and files are created with <c>NtCreateFile(FILE_CREATE)</c> relative to the pinned parent handle (no
/// ancestor name is resolved again, nothing is overwritten) with <c>FILE_OPEN_REPARSE_POINT</c> and
/// <c>OBJ_DONT_REPARSE</c> (R43: a junction/link already at the new name is a taken name, never followed) and checked as
/// above. A new folder is pinned with its
/// creating handle, which also sets its attributes. A new file gets its content, then attributes and last write time
/// via <c>SetFileInformationByHandle(FileBasicInfo)</c> on the creating handle.</item>
/// <item>Links: <c>CreateSymbolicLink</c> (target in Win32 form, N4), then reopened without following and checked as
/// above; a misplaced link of ours (same target) is deleted through that handle.</item>
/// </list>
/// Link targets are read with <see cref="FileSystemInfo.LinkTarget"/> for both recording and checking, so the strings
/// compared on restore come from the same source.
/// </summary>
public sealed class WindowsRestoreTarget : IRestoreTarget
{
    private const FileAttributes RestorableAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System
                                                        | FileAttributes.Archive | FileAttributes.NotContentIndexed;

    /// <summary>
    /// Tests only: runs with the full path right before a new folder or file is created, after all checks — simulates
    /// another process planting something at that name in this moment.
    /// </summary>
    internal Action<string>? BeforeCreate { get; init; }

    /// <summary>
    /// Tests only: replaces <c>CreateSymbolicLink(path, target, isDirectory)</c> (symbolic links need a privilege or
    /// developer mode; tests create junctions instead).
    /// </summary>
    internal Action<string, string, bool>? CreateLink { get; init; }

    public IReadOnlyList<ReparseAncestor> RecordAncestors(string directory)
    {
        using var pins = new PinnedComponents(BeforeCreate);
        return SafePathWalker.Record(directory, pins);
    }

    public RestoreTargetResult CreateDirectory(string path, FileAttributes attributes, IReadOnlyList<ReparseAncestor> allowed)
    {
        using var pins = new PinnedComponents(BeforeCreate);
        var walk = SafePathWalker.Walk(path, allowed, pins);
        if (walk.Failure is { } failure)
            return failure;

        var restorable = attributes & RestorableAttributes;
        if (walk.Created && restorable != 0)
            pins.SetAttributesOfCreated(walk.Path!, restorable); // through the creating handle, already checked (R42)
        return new RestoreTargetResult(walk.Created ? RestoreTargetStatus.Created : RestoreTargetStatus.AlreadyExists);
    }

    public RestoreTargetResult CreateFile(string path, Stream content, FileAttributes attributes, DateTime? lastWriteTimeUtc,
        IReadOnlyList<ReparseAncestor> allowed)
    {
        var (parent, name) = Split(path);
        if (parent is null)
            return new RestoreTargetResult(RestoreTargetStatus.Refused, $"not a file path: {path}");

        using var pins = new PinnedComponents(BeforeCreate);
        var walk = SafePathWalker.Walk(parent, allowed, pins);
        if (walk.Failure is { } failure)
            return failure;

        var target = Path.Join(walk.Path, name);
        var expected = Path.Join(pins.FinalPath(walk.Path!), name);
        BeforeCreate?.Invoke(target);
        var status = Native.CreateIn(pins.Pinned(walk.Path!), name, isDirectory: false, out var created);
        using var handle = created;
        if (Native.IsNameTaken(status))
            return new RestoreTargetResult(RestoreTargetStatus.AlreadyExists);
        if (status < 0)
            throw new Win32Exception(Native.RtlNtStatusToDosError(status));

        var final = Native.TryFinalPath(handle);
        if (final is null || !SafePathWalker.SamePath(final, expected))
        {
            // N2: our new, still empty file is not where it belongs (or cannot be located): delete it via its handle
            var detail = $"{SafePathWalker.LinkRefusal}: {target}";
            if (!Native.MarkForDeletion(handle))
                detail += $"; leere Datei an {final ?? target} konnte nicht entfernt werden";
            return new RestoreTargetResult(RestoreTargetStatus.Refused, detail);
        }

        var stream = new FileStream(handle, FileAccess.Write, 81920);
        try
        {
            content.CopyTo(stream);
            stream.Flush();
            Native.SetBasicInfo(handle, lastWriteTimeUtc, attributes & RestorableAttributes);
        }
        catch (Exception ex)
        {
            if (!Native.MarkForDeletion(handle)) // our own partial file
                throw new IOException($"{ex.Message}; unvollständige Datei an {final} konnte nicht entfernt werden", ex);
            throw;
        }
        finally
        {
            stream.Dispose();
        }
        return new RestoreTargetResult(RestoreTargetStatus.Created);
    }

    public RestoreTargetResult CreateSymbolicLink(string path, string linkTarget, bool isDirectory, IReadOnlyList<ReparseAncestor> allowed)
    {
        var (parent, name) = Split(path);
        if (parent is null)
            return new RestoreTargetResult(RestoreTargetStatus.Refused, $"not a link path: {path}");

        using var pins = new PinnedComponents(BeforeCreate);
        var walk = SafePathWalker.Walk(parent, allowed, pins);
        if (walk.Failure is { } failure)
            return failure;

        var link = Path.Join(walk.Path, name);
        switch (pins.Inspect(link).Kind)
        {
            case PathComponentKind.Missing:
                break;
            case PathComponentKind.Redirected:
                return new RestoreTargetResult(RestoreTargetStatus.Refused, $"{SafePathWalker.LinkRefusal}: {link}");
            default:
                return new RestoreTargetResult(RestoreTargetStatus.AlreadyExists);
        }

        var target = SafePathWalker.ToWin32LinkTarget(linkTarget); // N4
        var notBefore = Native.CoarseUtcNow(); // a link created by this call is not older than this
        if (CreateLink is { } create)
            create(link, target, isDirectory);
        else if (isDirectory)
            Directory.CreateSymbolicLink(link, target);
        else
            File.CreateSymbolicLink(link, target);
        return pins.CheckNewLink(link, target, notBefore);
    }

    private static (string? Parent, string Name) Split(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            return (null, "");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var name = Path.GetFileName(full);
        var parent = Path.GetDirectoryName(full);
        return string.IsNullOrEmpty(name) || parent is null ? (null, "") : (parent, name);
    }

    /// <summary>
    /// Opened components; every directory and link stays open (share READ only) until disposed. Also used for deleting
    /// (<see cref="WindowsNativeFileOps"/>, R44).
    /// </summary>
    internal sealed class PinnedComponents(Action<string>? beforeCreate) : IPathComponents, IDisposable
    {
        private readonly Dictionary<string, SafeFileHandle> _pins = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Folders created by this instance, pinned with their creating handle (with write-attributes access).</summary>
        private readonly HashSet<string> _created = new(StringComparer.OrdinalIgnoreCase);

        public PathComponent Inspect(string path)
        {
            var handle = Native.CreateFileW(path, Native.FILE_LIST_DIRECTORY | Native.FILE_READ_ATTRIBUTES, FileShare.Read,
                IntPtr.Zero, FileMode.Open, Native.FILE_FLAG_BACKUP_SEMANTICS | Native.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                if (error is Native.ERROR_FILE_NOT_FOUND or Native.ERROR_PATH_NOT_FOUND)
                    return new PathComponent(PathComponentKind.Missing);
                throw new IOException($"'{path}' cannot be opened exclusively: {new Win32Exception(error).Message}");
            }

            var attributes = Native.Attributes(handle, out var nameSurrogate);
            var isLink = (attributes & FileAttributes.ReparsePoint) != 0 && nameSurrogate;
            if (!isLink && (attributes & FileAttributes.Directory) == 0)
            {
                handle.Dispose();
                return new PathComponent(PathComponentKind.Other);
            }
            bool inside;
            try
            {
                inside = Path.GetDirectoryName(path) is null
                    ? Native.IsLocalDriveRoot(path, handle) // N6: no network or substituted drive letters
                    : InsidePinnedParent(path, handle); // R42
            }
            catch (Exception)
            {
                handle.Dispose(); // parent not pinned: a caller bug, but no handle leak
                throw;
            }
            if (!inside)
            {
                handle.Dispose();
                return new PathComponent(PathComponentKind.Redirected);
            }

            Pin(path, handle);
            return isLink
                ? new PathComponent(PathComponentKind.Link, LinkTarget(path, attributes))
                : new PathComponent(PathComponentKind.Directory);
        }

        public RestoreTargetResult CreateDirectory(string path)
        {
            var parent = Path.GetDirectoryName(path) ?? throw new InvalidOperationException($"'{path}' has no parent.");
            beforeCreate?.Invoke(path);
            var status = Native.CreateIn(Pinned(parent), Path.GetFileName(path), isDirectory: true, out var handle);
            if (Native.IsNameTaken(status))
            {
                handle.Dispose();
                return new RestoreTargetResult(RestoreTargetStatus.AlreadyExists); // the walker inspects what is there
            }
            if (status < 0)
            {
                handle.Dispose();
                throw new Win32Exception(Native.RtlNtStatusToDosError(status));
            }

            if (!InsidePinnedParent(path, handle)) // R42: cannot happen for a relative create, checked anyway
            {
                var final = Native.TryFinalPath(handle);
                var detail = $"{SafePathWalker.LinkRefusal}: {path}";
                if (!Native.MarkForDeletion(handle))
                    detail += $"; leerer Ordner an {final ?? path} konnte nicht entfernt werden";
                handle.Dispose();
                return new RestoreTargetResult(RestoreTargetStatus.Refused, detail);
            }

            Pin(path, handle);
            _created.Add(path);
            return new RestoreTargetResult(RestoreTargetStatus.Created);
        }

        /// <summary>Attributes of a folder created by <see cref="CreateDirectory"/>, through its creating handle.</summary>
        public void SetAttributesOfCreated(string path, FileAttributes attributes)
        {
            if (!_created.Contains(path))
                throw new InvalidOperationException($"'{path}' was not created here.");
            Native.SetBasicInfo(Pinned(path), null, attributes);
        }

        /// <summary>
        /// Reopens a link just created at <paramref name="link"/> without following it. It must be a link with our
        /// target inside the pinned parent. A misplaced link is deleted through this handle only if it is ours: same
        /// target and created at or after <paramref name="notBefore"/> (FILETIME UTC, taken before creating it).
        /// </summary>
        public RestoreTargetResult CheckNewLink(string link, string target, long notBefore)
        {
            var refusal = $"{SafePathWalker.LinkRefusal}: {link}";
            var mayRemain = $"; die hier angelegte Verknüpfung kann an {link} verblieben sein (bitte prüfen)";
            using var handle = Native.CreateFileW(link, Native.DELETE | Native.FILE_READ_ATTRIBUTES, FileShare.Read,
                IntPtr.Zero, FileMode.Open, Native.FILE_FLAG_BACKUP_SEMANTICS | Native.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
            if (handle.IsInvalid)
                return new RestoreTargetResult(RestoreTargetStatus.Refused, refusal + mayRemain);

            var attributes = Native.Attributes(handle, out var nameSurrogate);
            var sameTarget = (attributes & FileAttributes.ReparsePoint) != 0 && nameSurrogate
                             && LinkTarget(link, attributes) is { } read && SafePathWalker.SamePath(read, target);
            if (!sameTarget) // replaced in the meantime: what is there now is not ours to delete
                return new RestoreTargetResult(RestoreTargetStatus.Refused, refusal + mayRemain);
            if (InsidePinnedParent(link, handle))
                return new RestoreTargetResult(RestoreTargetStatus.Created);

            var final = Native.TryFinalPath(handle) ?? link;
            if (Native.CreationTime(handle) is not { } created || created < notBefore)
                return new RestoreTargetResult(RestoreTargetStatus.Refused,
                    $"{refusal}; die Verknüpfung an {final} stammt nicht von dieser Wiederherstellung und bleibt unverändert");
            if (!Native.MarkForDeletion(handle))
                return new RestoreTargetResult(RestoreTargetStatus.Refused,
                    $"{refusal}; Verknüpfung an {final} konnte nicht entfernt werden");
            return new RestoreTargetResult(RestoreTargetStatus.Refused, refusal);
        }

        public string FinalPath(string pinnedPath) => Native.FinalPath(Pinned(pinnedPath));

        public void Dispose()
        {
            foreach (var handle in _pins.Values)
                handle.Dispose();
            _pins.Clear();
        }

        public SafeFileHandle Pinned(string path) =>
            _pins.TryGetValue(path, out var handle)
                ? handle
                : throw new InvalidOperationException($"'{path}' is not pinned.");

        /// <summary>
        /// R42: the final path of <paramref name="handle"/> is the pinned parent's final path plus the name. A volume root
        /// has no parent (it is the walk's anchor). Unreadable final paths count as outside.
        /// </summary>
        private bool InsidePinnedParent(string path, SafeFileHandle handle)
        {
            var parent = Path.GetDirectoryName(path);
            if (parent is null)
                return true;
            var own = Native.TryFinalPath(handle);
            var parentFinal = Native.TryFinalPath(Pinned(parent));
            return own is not null && parentFinal is not null
                   && SafePathWalker.SamePath(own, Path.Join(parentFinal, Path.GetFileName(path)));
        }

        private void Pin(string path, SafeFileHandle handle)
        {
            if (!_pins.TryAdd(path, handle))
                handle.Dispose(); // already pinned by an earlier inspection
        }

        private static string? LinkTarget(string path, FileAttributes attributes)
        {
            try
            {
                FileSystemInfo info = (attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(path) : new FileInfo(path);
                return string.IsNullOrEmpty(info.LinkTarget) ? null : info.LinkTarget;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    internal static class Native
    {
        public const uint FILE_LIST_DIRECTORY = 0x0001;
        public const uint FILE_READ_ATTRIBUTES = 0x0080;
        public const uint FILE_WRITE_ATTRIBUTES = 0x0100;
        public const uint DELETE = 0x00010000;
        public const uint SYNCHRONIZE = 0x00100000;
        public const uint GENERIC_WRITE = 0x40000000;
        public const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
        public const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        public const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        public const uint NameSurrogateBit = 0x20000000; // IsReparseTagNameSurrogate
        public const int ERROR_FILE_NOT_FOUND = 2;
        public const int ERROR_PATH_NOT_FOUND = 3;
        public const int ERROR_FILE_EXISTS = 80;
        public const int ERROR_ALREADY_EXISTS = 183;
        public const int FileBasicInfo = 0;
        public const int FileDispositionInfo = 4;
        public const int FileAttributeTagInfo = 9;
        private const int STATUS_OBJECT_NAME_COLLISION = unchecked((int)0xC0000035);
        private const int STATUS_FILE_IS_A_DIRECTORY = unchecked((int)0xC00000BA);
        private const int STATUS_NOT_A_DIRECTORY = unchecked((int)0xC0000103);
        private const uint OBJ_CASE_INSENSITIVE = 0x00000040;
        private const uint OBJ_DONT_REPARSE = 0x00001000;
        private const uint DRIVE_REMOTE = 4;
        private const uint FILE_OPEN_REPARSE_POINT = 0x00200000;
        private const int STATUS_INVALID_PARAMETER = unchecked((int)0xC000000D);
        private const int STATUS_REPARSE_POINT_ENCOUNTERED = unchecked((int)0xC000050B);
        public const uint FILE_OPEN = 1;
        private const uint FILE_CREATE = 2;
        public const uint FILE_DIRECTORY_FILE = 0x00000001;
        private const uint FILE_SYNCHRONOUS_IO_NONALERT = 0x00000020;
        public const uint FILE_NON_DIRECTORY_FILE = 0x00000040;

        [StructLayout(LayoutKind.Sequential)]
        public struct FILE_ATTRIBUTE_TAG_INFO
        {
            public uint FileAttributes;
            public uint ReparseTag;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FILE_BASIC_INFO
        {
            public long CreationTime;
            public long LastAccessTime;
            public long LastWriteTime;
            public long ChangeTime;
            public uint FileAttributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FILE_DISPOSITION_INFO
        {
            [MarshalAs(UnmanagedType.U1)]
            public bool DeleteFile;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UNICODE_STRING
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct OBJECT_ATTRIBUTES
        {
            public int Length;
            public IntPtr RootDirectory;
            public IntPtr ObjectName;
            public uint Attributes;
            public IntPtr SecurityDescriptor;
            public IntPtr SecurityQualityOfService;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_STATUS_BLOCK
        {
            public IntPtr Status;
            public IntPtr Information;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, FileShare shareMode,
            IntPtr securityAttributes, FileMode creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
            out FILE_ATTRIBUTE_TAG_INFO info, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref FILE_BASIC_INFO info, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref FILE_DISPOSITION_INFO info, uint size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);

        [DllImport("ntdll.dll")]
        private static extern int NtCreateFile(out SafeFileHandle fileHandle, uint desiredAccess, ref OBJECT_ATTRIBUTES objectAttributes,
            out IO_STATUS_BLOCK ioStatusBlock, IntPtr allocationSize, uint fileAttributes, FileShare shareAccess,
            uint createDisposition, uint createOptions, IntPtr eaBuffer, uint eaLength);

        [DllImport("ntdll.dll")]
        public static extern int RtlNtStatusToDosError(int status);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetDriveTypeW(string rootPathName);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetBasicInfoByHandle(SafeFileHandle file, int infoClass, out FILE_BASIC_INFO info, uint size);

        [DllImport("kernel32.dll")]
        private static extern void GetSystemTimeAsFileTime(out long systemTimeAsFileTime);

        /// <summary>
        /// Current UTC time as FILETIME from the system clock tick (not the precise clock), so it is never later than a
        /// file system timestamp taken afterwards.
        /// </summary>
        public static long CoarseUtcNow()
        {
            GetSystemTimeAsFileTime(out var now);
            return now;
        }

        /// <summary>Creation time (FILETIME UTC) of the opened entry, or null if it cannot be read.</summary>
        public static long? CreationTime(SafeFileHandle handle) =>
            GetBasicInfoByHandle(handle, FileBasicInfo, out var info, (uint)Marshal.SizeOf<FILE_BASIC_INFO>())
                ? info.CreationTime
                : null;

        /// <summary>
        /// <see cref="CreateIn"/> found the name taken: by anything (collision), by a folder where a file was to be created,
        /// by a file where a folder was to be created, or by a reparse point (<c>OBJ_DONT_REPARSE</c>, R43).
        /// </summary>
        public static bool IsNameTaken(int status) =>
            status is STATUS_OBJECT_NAME_COLLISION or STATUS_FILE_IS_A_DIRECTORY or STATUS_NOT_A_DIRECTORY
                or STATUS_REPARSE_POINT_ENCOUNTERED;

        /// <summary>
        /// N6: <paramref name="root"/> (<c>X:\</c>, open as <paramref name="handle"/>) is a local volume root: not a
        /// network drive (<c>GetDriveTypeW</c>) and its final path is a plain <c>\\?\X:\</c> (a drive letter substituted
        /// onto a folder or share has a longer or UNC final path).
        /// </summary>
        public static bool IsLocalDriveRoot(string root, SafeFileHandle handle)
        {
            if (GetDriveTypeW(root) == DRIVE_REMOTE)
                return false;
            var final = TryFinalPath(handle);
            return final is not null && final.StartsWith(@"\\?\", StringComparison.Ordinal)
                   && SafePathWalker.IsDriveRoot(final[4..]);
        }

        /// <summary>Attributes of the opened entry; <paramref name="nameSurrogate"/> = junction/symbolic link tag.</summary>
        public static FileAttributes Attributes(SafeFileHandle handle, out bool nameSurrogate)
        {
            if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var info, (uint)Marshal.SizeOf<FILE_ATTRIBUTE_TAG_INFO>()))
            {
                var error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            var attributes = (FileAttributes)info.FileAttributes;
            nameSurrogate = (attributes & FileAttributes.ReparsePoint) != 0 && (info.ReparseTag & NameSurrogateBit) != 0;
            return attributes;
        }

        /// <summary>
        /// Creates <paramref name="name"/> (one level, never overwriting) inside the folder open as
        /// <paramref name="parent"/> — relative to that handle, so no ancestor name is resolved again — and returns it
        /// opened. A folder: DELETE + attribute access, share READ (it becomes a pin). A file: write + DELETE, no sharing.
        /// NTSTATUS result; <see cref="IsNameTaken"/> = something exists there.
        /// <para>
        /// R43: <c>FILE_OPEN_REPARSE_POINT</c> — a junction/symbolic link already at <paramref name="name"/> is not
        /// followed (with <c>FILE_CREATE</c> alone NTFS would reparse it and create the entry at its target); it is a taken
        /// name. <c>OBJ_DONT_REPARSE</c> additionally fails any reparse during the open; if the system rejects that flag
        /// (<c>STATUS_INVALID_PARAMETER</c>) the create is repeated with <c>FILE_OPEN_REPARSE_POINT</c> only.
        /// </para>
        /// </summary>
        public static int CreateIn(SafeFileHandle parent, string name, bool isDirectory, out SafeFileHandle handle) =>
            isDirectory
                ? OpenIn(parent, name, DELETE | SYNCHRONIZE | FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES,
                    FileShare.Read, FILE_CREATE, FILE_DIRECTORY_FILE, out handle)
                : OpenIn(parent, name, GENERIC_WRITE | DELETE | SYNCHRONIZE | FILE_READ_ATTRIBUTES,
                    FileShare.None, FILE_CREATE, FILE_NON_DIRECTORY_FILE, out handle);

        /// <summary>
        /// <c>NtCreateFile</c> of the single component <paramref name="name"/> relative to the folder open as
        /// <paramref name="parent"/>, always with <c>FILE_OPEN_REPARSE_POINT | FILE_SYNCHRONOUS_IO_NONALERT</c> plus
        /// <paramref name="options"/>, and with <c>OBJ_DONT_REPARSE</c> (repeated without it if the system rejects the flag
        /// with <c>STATUS_INVALID_PARAMETER</c>, see <see cref="CreateIn(SafeFileHandle,string,bool,out SafeFileHandle)"/>).
        /// <paramref name="access"/> must include <c>SYNCHRONIZE</c>. NTSTATUS result. Used by restore (R43) and delete (R44).
        /// </summary>
        public static int OpenIn(SafeFileHandle parent, string name, uint access, FileShare share, uint disposition, uint options,
            out SafeFileHandle handle)
        {
            var status = OpenIn(parent, name, access, share, disposition, options, OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE, out handle);
            if (status != STATUS_INVALID_PARAMETER)
                return status;
            handle.Dispose();
            return OpenIn(parent, name, access, share, disposition, options, OBJ_CASE_INSENSITIVE, out handle);
        }

        private static int OpenIn(SafeFileHandle parent, string name, uint access, FileShare share, uint disposition,
            uint options, uint objectAttributes, out SafeFileHandle handle)
        {
            var buffer = Marshal.StringToHGlobalUni(name);
            var objectName = Marshal.AllocHGlobal(Marshal.SizeOf<UNICODE_STRING>());
            var added = false;
            try
            {
                parent.DangerousAddRef(ref added);
                var bytes = checked((ushort)(name.Length * sizeof(char)));
                Marshal.StructureToPtr(new UNICODE_STRING { Length = bytes, MaximumLength = bytes, Buffer = buffer }, objectName, false);
                var attributes = new OBJECT_ATTRIBUTES
                {
                    Length = Marshal.SizeOf<OBJECT_ATTRIBUTES>(),
                    RootDirectory = parent.DangerousGetHandle(),
                    ObjectName = objectName,
                    Attributes = objectAttributes,
                };
                return NtCreateFile(out handle, access, ref attributes, out _, IntPtr.Zero, FILE_ATTRIBUTE_NORMAL, share,
                    disposition, options | FILE_SYNCHRONOUS_IO_NONALERT | FILE_OPEN_REPARSE_POINT, IntPtr.Zero, 0);
            }
            finally
            {
                if (added)
                    parent.DangerousRelease();
                Marshal.FreeHGlobal(objectName);
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>Last write time (null = unchanged) and attributes (0 = unchanged) through the handle.</summary>
        public static void SetBasicInfo(SafeFileHandle handle, DateTime? lastWriteTimeUtc, FileAttributes attributes)
        {
            if (lastWriteTimeUtc is null && attributes == 0)
                return;
            var info = new FILE_BASIC_INFO
            {
                LastWriteTime = lastWriteTimeUtc?.ToFileTimeUtc() ?? 0,
                FileAttributes = (uint)attributes,
            };
            if (!SetFileInformationByHandle(handle, FileBasicInfo, ref info, (uint)Marshal.SizeOf<FILE_BASIC_INFO>()))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        /// <summary>N2: marks the opened entry for deletion on close; false if that failed.</summary>
        public static bool MarkForDeletion(SafeFileHandle handle)
        {
            var info = new FILE_DISPOSITION_INFO { DeleteFile = true };
            return SetFileInformationByHandle(handle, FileDispositionInfo, ref info, (uint)Marshal.SizeOf<FILE_DISPOSITION_INFO>());
        }

        /// <summary>The handle's normalized DOS path (with the <c>\\?\</c> prefix; <see cref="SafePathWalker.SamePath"/> ignores it).</summary>
        public static string FinalPath(SafeFileHandle handle)
        {
            var buffer = new StringBuilder(1024);
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length >= buffer.Capacity)
            {
                buffer = new StringBuilder((int)length + 1);
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            }
            if (length == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return buffer.ToString();
        }

        /// <summary><see cref="FinalPath"/>, or null if it cannot be read.</summary>
        public static string? TryFinalPath(SafeFileHandle handle)
        {
            try
            {
                return FinalPath(handle);
            }
            catch (Win32Exception)
            {
                return null;
            }
        }
    }
}
