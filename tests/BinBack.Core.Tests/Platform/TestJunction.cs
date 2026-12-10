using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BinBack.Core.Tests.Platform;

/// <summary>Creates a real directory junction (mount point) without privileges, like <c>mklink /J</c>. Tests only.</summary>
internal static class TestJunction
{
    private const uint IoReparseTagMountPoint = 0xA0000003;
    private const uint FsctlSetReparsePoint = 0x000900A4;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint BackupSemanticsAndOpenReparsePoint = 0x02000000 | 0x00200000;

    public static void Create(string link, string target)
    {
        Directory.CreateDirectory(link);
        var print = Encoding.Unicode.GetBytes(Path.GetFullPath(target));
        var substitute = Encoding.Unicode.GetBytes(@"\??\" + Path.GetFullPath(target));

        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.Unicode, leaveOpen: true))
        {
            var pathBufferLength = substitute.Length + 2 + print.Length + 2;
            writer.Write(IoReparseTagMountPoint);
            writer.Write((ushort)(8 + pathBufferLength)); // ReparseDataLength: 4 offsets/lengths + path buffer
            writer.Write((ushort)0);                      // Reserved
            writer.Write((ushort)0);                      // SubstituteNameOffset
            writer.Write((ushort)substitute.Length);      // SubstituteNameLength
            writer.Write((ushort)(substitute.Length + 2)); // PrintNameOffset
            writer.Write((ushort)print.Length);           // PrintNameLength
            writer.Write(substitute);
            writer.Write((ushort)0);
            writer.Write(print);
            writer.Write((ushort)0);
        }
        var data = buffer.ToArray();

        using var handle = CreateFileW(link, GenericWrite, 0, IntPtr.Zero, OpenExisting, BackupSemanticsAndOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (!DeviceIoControl(handle, FsctlSetReparsePoint, data, data.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, byte[] inBuffer, int inBufferSize,
        IntPtr outBuffer, int outBufferSize, out int bytesReturned, IntPtr overlapped);
}
