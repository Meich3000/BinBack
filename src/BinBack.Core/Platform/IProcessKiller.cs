using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BinBack.Core.Platform;

/// <summary>One running process as seen by <see cref="IProcessKiller.List"/>.</summary>
/// <param name="Id">Process id.</param>
/// <param name="ImagePath">
/// Full path of the main image (<c>QueryFullProcessImageNameW</c>, Win32 form), or null if it cannot be read
/// (access denied, protected process, already exited). Processes without a readable image are never killed.
/// </param>
/// <param name="IsCritical">
/// True if the process is critical (<c>IsProcessCritical</c>) — or if that cannot be determined (fail-safe).
/// </param>
public sealed record ProcessImage(int Id, string? ImagePath, bool IsCritical);

public enum ProcessKillStatus
{
    /// <summary>Terminated by this call and confirmed gone within the timeout.</summary>
    Killed,

    /// <summary>The process had already exited (or the id no longer exists).</summary>
    AlreadyExited,

    /// <summary>Not terminated (refused, changed, access denied, or still running after the timeout); see the error.</summary>
    Failed,
}

/// <summary>Outcome of <see cref="IProcessKiller.Kill"/>; <see cref="Error"/> is set for <see cref="ProcessKillStatus.Failed"/>.</summary>
public sealed record ProcessKillResult(ProcessKillStatus Status, string? Error = null);

/// <summary>
/// Lists and terminates processes for forced removal (spec §7.4 step 1). Which processes may be terminated is decided
/// by the caller (<c>ForcedRemovalPlanner</c>); this seam only reports facts and terminates exactly what it is given.
/// </summary>
public interface IProcessKiller
{
    /// <summary>All processes of the system with image path and critical flag. Never throws.</summary>
    IReadOnlyList<ProcessImage> List();

    /// <summary>
    /// Terminates <paramref name="process"/> (<c>TerminateProcess</c>, exit code 1) and waits up to
    /// <paramref name="timeout"/> for it to end. Refuses (Failed) the own process, PID 0/4, a process whose image (read
    /// again through the opened handle) no longer equals <see cref="ProcessImage.ImagePath"/> (PID reuse), and a
    /// critical process. Never throws.
    /// </summary>
    ProcessKillResult Kill(ProcessImage process, TimeSpan timeout);
}

/// <summary>
/// <see cref="IProcessKiller"/> over <c>OpenProcess</c>, <c>QueryFullProcessImageNameW</c>, <c>IsProcessCritical</c>,
/// <c>TerminateProcess</c> and <c>WaitForSingleObject</c>. The image is read with
/// <c>PROCESS_QUERY_LIMITED_INFORMATION</c> only; <see cref="Kill"/> re-checks image and critical flag on the very handle
/// it terminates through, so a reused PID is never hit.
/// </summary>
public sealed class WindowsProcessKiller : IProcessKiller
{
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint WaitObject0 = 0;
    private const int ErrorInvalidParameter = 87;
    private const int MaxPath = 32768;

    public IReadOnlyList<ProcessImage> List()
    {
        var ids = new List<int>();
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                    ids.Add(process.Id);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return [];
        }

        var result = new List<ProcessImage>(ids.Count);
        foreach (var id in ids)
        {
            using var handle = OpenProcess(ProcessQueryLimitedInformation, false, id);
            result.Add(handle.IsInvalid
                ? new ProcessImage(id, null, true)
                : new ProcessImage(id, QueryImage(handle), IsCritical(handle)));
        }
        return result;
    }

    public ProcessKillResult Kill(ProcessImage process, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (process.Id is 0 or 4 || process.Id == Environment.ProcessId)
            return Failed("System- oder eigener Prozess – wird nie beendet");
        if (string.IsNullOrEmpty(process.ImagePath))
            return Failed("Programmdatei des Prozesses unbekannt – nicht beendet");

        using var handle = OpenProcess(ProcessTerminate | ProcessQueryLimitedInformation | Synchronize, false, process.Id);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            return error == ErrorInvalidParameter
                ? new ProcessKillResult(ProcessKillStatus.AlreadyExited)
                : Failed(new Win32Exception(error).Message);
        }

        if (HasExited(handle))
            return new ProcessKillResult(ProcessKillStatus.AlreadyExited);
        if (!string.Equals(QueryImage(handle), process.ImagePath, StringComparison.OrdinalIgnoreCase))
            return Failed("Prozess hat sich seit der Auswahl geändert – nicht beendet");
        if (IsCritical(handle))
            return Failed("kritischer Systemprozess – wird nie beendet");

        if (!TerminateProcess(handle, 1))
        {
            var error = Marshal.GetLastPInvokeError();
            return HasExited(handle)
                ? new ProcessKillResult(ProcessKillStatus.AlreadyExited)
                : Failed(new Win32Exception(error).Message);
        }

        var milliseconds = (uint)Math.Clamp(timeout.TotalMilliseconds, 0, int.MaxValue);
        return WaitForSingleObject(handle, milliseconds) == WaitObject0
            ? new ProcessKillResult(ProcessKillStatus.Killed)
            : Failed($"nach {timeout.TotalSeconds:0} s noch nicht beendet");
    }

    private static ProcessKillResult Failed(string error) => new(ProcessKillStatus.Failed, error);

    private static bool HasExited(SafeProcessHandle handle) => WaitForSingleObject(handle, 0) == WaitObject0;

    private static string? QueryImage(SafeProcessHandle handle)
    {
        var buffer = new char[MaxPath];
        var size = buffer.Length;
        return QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0 ? new string(buffer, 0, size) : null;
    }

    /// <summary>Fail-safe: a process whose critical flag cannot be read counts as critical.</summary>
    private static bool IsCritical(SafeProcessHandle handle) =>
        !IsProcessCritical(handle, out var critical) || critical;

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, [Out] char[] exeName,
        ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessCritical(SafeProcessHandle process, [MarshalAs(UnmanagedType.Bool)] out bool critical);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
}
