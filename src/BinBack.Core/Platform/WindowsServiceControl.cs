using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BinBack.Core.Platform;

/// <summary>
/// <see cref="IServiceControl"/> over the Service Control Manager (advapi32): <c>ControlService(SERVICE_CONTROL_STOP)</c>
/// with polling of <c>QueryServiceStatus</c> (every 250 ms, at most <see cref="StopTimeout"/>), and <c>DeleteService</c>.
/// Whether a deleted service is gone at once is checked by opening it again: it is removed only once it is stopped and
/// every handle to it is closed, otherwise it stays marked for deletion (at the latest until the next restart).
/// </summary>
public sealed class WindowsServiceControl : IServiceControl
{
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);

    public void Stop(string name)
    {
        Validate(name);
        using var manager = OpenManager();
        using var service = OpenServiceW(manager, name, ServiceStop | ServiceQueryStatus);
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorServiceDoesNotExist)
                return;
            throw new Win32Exception(error);
        }

        if (!QueryServiceStatus(service, out var status))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (status.CurrentState == ServiceStopped)
            return;
        if (!ControlService(service, ServiceControlStop, out status))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorServiceNotActive)
                return;
            throw new Win32Exception(error);
        }

        var clock = Stopwatch.StartNew();
        while (status.CurrentState != ServiceStopped)
        {
            if (clock.Elapsed > StopTimeout)
                throw new TimeoutException($"Dienst {name} wurde nach {StopTimeout.TotalSeconds:0} s nicht beendet.");
            Thread.Sleep(250);
            if (!QueryServiceStatus(service, out status))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    public ServiceDeleteStatus Delete(string name)
    {
        Validate(name);
        using var manager = OpenManager();
        using (var service = OpenServiceW(manager, name, DeleteAccess))
        {
            if (service.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                return error switch
                {
                    ErrorServiceDoesNotExist => ServiceDeleteStatus.NotFound,
                    ErrorServiceMarkedForDelete => ServiceDeleteStatus.MarkedForDelete,
                    _ => throw new Win32Exception(error),
                };
            }
            if (!DeleteService(service))
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == ErrorServiceMarkedForDelete)
                    return ServiceDeleteStatus.MarkedForDelete;
                throw new Win32Exception(error);
            }
        }

        // our handle is closed: a stopped service without other open handles is gone now
        using var again = OpenServiceW(manager, name, ServiceQueryStatus);
        return again.IsInvalid && Marshal.GetLastPInvokeError() == ErrorServiceDoesNotExist
            ? ServiceDeleteStatus.Deleted
            : ServiceDeleteStatus.MarkedForDelete;
    }

    /// <summary>A service (key) name: not empty, no backslash or slash, at most 256 characters.</summary>
    private static void Validate(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 256 || name.IndexOfAny(['\\', '/']) >= 0)
            throw new ArgumentException($"Ungültiger Dienstname: '{name}'.", nameof(name));
    }

    private static ServiceHandle OpenManager()
    {
        var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            manager.Dispose();
            throw new Win32Exception(error);
        }
        return manager;
    }

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStop = 0x0020;
    private const uint DeleteAccess = 0x00010000;
    private const uint ServiceControlStop = 0x00000001;
    private const uint ServiceStopped = 0x00000001;
    private const int ErrorServiceNotActive = 1062;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorServiceMarkedForDelete = 1072;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ServiceHandle() : base(true)
        {
        }

        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(ServiceHandle service, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(ServiceHandle service, uint control, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(ServiceHandle service);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
