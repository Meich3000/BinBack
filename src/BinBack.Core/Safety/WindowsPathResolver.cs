using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BinBack.Core.Safety;

/// <summary>
/// <see cref="IPathResolver"/> over the live file system: opens the longest existing prefix with
/// <c>CreateFileW(0 access, share all, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS)</c> — which follows every link —
/// and reads <c>GetFinalPathNameByHandleW(FILE_NAME_NORMALIZED | VOLUME_NAME_DOS)</c>.
/// </summary>
/// <remarks>
/// Only "file/path not found" (and "invalid name") move the search to the parent; every other error on an existing
/// component (access denied, sharing violation, device not ready, no DOS name for the volume, …) yields <c>null</c>.
/// A dangling link is treated as non-existing (its target cannot be opened), so it resolves lexically.
/// </remarks>
public sealed class WindowsPathResolver : IPathResolver
{
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorInvalidName = 123;
    private const uint FileShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    public string? Resolve(string normalizedPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedPath);

        var tail = new Stack<string>();
        for (var current = normalizedPath; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            using var handle = CreateFileW(ToExtended(current), 0, FileShareAll, IntPtr.Zero, OpenExisting,
                FileFlagBackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error is not (ErrorFileNotFound or ErrorPathNotFound or ErrorInvalidName))
                    return null;
                tail.Push(Path.GetFileName(current));
                continue;
            }

            var final = GetFinalPath(handle);
            if (final is null)
                return null;
            return tail.Count == 0 ? final : Path.Join([final, .. tail]);
        }

        return normalizedPath; // nothing of it exists (e.g. drive missing): nothing to resolve
    }

    private static string? GetFinalPath(SafeFileHandle handle)
    {
        var buffer = new char[512];
        while (true)
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0)
                return null;
            if (length < buffer.Length)
                return StripExtendedPrefix(new string(buffer, 0, (int)length));
            buffer = new char[length + 1];
        }
    }

    private static string StripExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[8..];
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    private static string ToExtended(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, char[] buffer, uint bufferLength, uint flags);
}
