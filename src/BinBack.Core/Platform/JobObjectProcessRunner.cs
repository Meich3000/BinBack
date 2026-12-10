using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BinBack.Core.Platform;

/// <summary>
/// <see cref="IProcessRunner"/> over a job object (spec §7.2 step 4): many uninstallers start a child (NSIS copies itself
/// to %TEMP%) and exit at once, so the wait covers every process in the job.
/// <list type="number">
/// <item><c>CreateJobObjectW</c> without limits — in particular without <c>KILL_ON_JOB_CLOSE</c>: closing the handle
/// (or this app) never kills the uninstaller.</item>
/// <item><c>CreateProcessW</c> directly (no shell, no search path): application name = <see cref="ProcessCommand.FileName"/>,
/// command line = quoted file name + space + <see cref="ProcessCommand.Arguments"/>, current directory = the
/// executable's folder, no inherited handles, <c>CREATE_SUSPENDED</c>. R48 — with
/// <see cref="ProcessCommand.RunAsSessionUserSid"/>: <c>GetShellWindow</c> → <c>GetWindowThreadProcessId</c> →
/// <c>OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)</c> → <c>OpenProcessToken</c> → token user must be that SID and
/// <c>TokenElevation</c> = 0 → <c>DuplicateTokenEx(TokenPrimary)</c> → <c>CreateProcessWithTokenW</c>
/// (<c>CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT</c>, environment from <c>CreateEnvironmentBlock</c>); any failure →
/// <see cref="DeElevationException"/>, never an elevated fallback.</item>
/// <item><c>AssignProcessToJobObject</c>, then <c>ResumeThread</c> — so even an immediate child lands in the job. If
/// assigning fails (job nesting not possible), only the started process is waited for, and a note is reported.</item>
/// <item>Wait until <c>JOBOBJECT_BASIC_ACCOUNTING_INFORMATION.ActiveProcesses == 0</c> (or the process ended, without
/// job), or <c>stillInstalled()</c> returns false (polled every <see cref="PresencePollInterval"/>), or
/// <c>stopWaiting</c> is cancelled.</item>
/// </list>
/// Limits (spec): COM/DCOM servers, the msiexec service, services and breakaway processes are not in the job; tray
/// processes left behind keep it open — hence the presence poll. All handles are <see cref="SafeHandle"/>s.
/// </summary>
public sealed class JobObjectProcessRunner : IProcessRunner
{
    private const uint CreateSuspended = 0x00000004;
    private const uint StillActive = 259;
    private const uint WaitObject0 = 0;
    private const int JobObjectBasicAccountingInformation = 1;
    private const int MaxCommandLineLength = 32766;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenAssignPrimary = 0x0001;
    private const uint TokenDuplicate = 0x0002;
    private const uint TokenQuery = 0x0008;
    private const uint MaximumAllowed = 0x02000000;
    private const int TokenElevationClass = 20;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int MaxTokenCommandLineLength = 1024; // CreateProcessWithTokenW: lpCommandLine at most 1024 chars

    internal TimeSpan PresencePollInterval { get; init; } = TimeSpan.FromSeconds(2);

    internal TimeSpan ActivityPollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    public async Task<ProcessRunResult> RunAndWaitForJobAsync(
        ProcessCommand cmd, Func<bool> stillInstalled, IProgress<string>? p, CancellationToken stopWaiting)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(stillInstalled);
        if (!Path.IsPathFullyQualified(cmd.FileName))
            throw new ArgumentException($"Executable path is not absolute: '{cmd.FileName}'.", nameof(cmd));

        using var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        var (process, inJob) = Start(cmd, job, p);
        using (process)
        {
            p?.Report(inJob
                ? "Deinstallation läuft – warte auf alle Prozesse des Deinstallers …"
                : "Deinstallation läuft – warte auf den Deinstaller …");
            var stillRunning = await WaitAsync(process, inJob ? job : null, stillInstalled, p, stopWaiting);
            return new ProcessRunResult(ExitCode(process), stillRunning);
        }
    }

    private static (SafeKernelHandle Process, bool InJob) Start(ProcessCommand cmd, SafeKernelHandle job, IProgress<string>? p)
    {
        var commandLine = new StringBuilder($"\"{cmd.FileName}\"");
        if (!string.IsNullOrWhiteSpace(cmd.Arguments))
            commandLine.Append(' ').Append(cmd.Arguments);
        if (commandLine.Length > MaxCommandLineLength)
            throw new Win32Exception(206, "Befehlszeile zu lang."); // ERROR_FILENAME_EXCED_RANGE
        if (cmd.RunAsSessionUserSid is not null && commandLine.Length > MaxTokenCommandLineLength)
        {
            throw new DeElevationException(
                $"Befehlszeile zu lang für den Start ohne Adminrechte (höchstens {MaxTokenCommandLineLength} Zeichen).");
        }

        var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
        ProcessInformation info;
        if (cmd.RunAsSessionUserSid is { } sid)
        {
            info = CreateDeElevated(cmd, commandLine, sid, ref startup);
        }
        else if (!CreateProcessW(cmd.FileName, commandLine, IntPtr.Zero, IntPtr.Zero, false, CreateSuspended, IntPtr.Zero,
                     Path.GetDirectoryName(cmd.FileName), ref startup, out info))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var process = new SafeKernelHandle(info.hProcess);
        using var thread = new SafeKernelHandle(info.hThread);
        try
        {
            var inJob = AssignProcessToJobObject(job, process);
            if (!inJob)
            {
                p?.Report("Hinweis: Der Deinstaller konnte keinem Job-Objekt zugeordnet werden – es wird nur auf "
                          + "den gestarteten Prozess gewartet.");
            }

            if (ResumeThread(thread) == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return (process, inJob);
        }
        catch
        {
            TerminateProcess(process, 1); // still suspended: it never ran
            process.Dispose();
            throw;
        }
    }

    /// <summary>
    /// R48: starts the process suspended with the session user's own (non-elevated) shell token. Every failure throws
    /// <see cref="DeElevationException"/> — there is never a fallback to the elevated token.
    /// </summary>
    private static ProcessInformation CreateDeElevated(ProcessCommand cmd, StringBuilder commandLine, string sid, ref StartupInfo startup)
    {
        var shell = GetShellWindow();
        if (shell == IntPtr.Zero)
            throw new DeElevationException("Kein Desktop-Shell-Fenster (Explorer) gefunden.");
        if (GetWindowThreadProcessId(shell, out var shellPid) == 0 || shellPid == 0)
            throw new DeElevationException("Prozess des Shell-Fensters nicht ermittelbar.", LastError());

        using var shellProcess = OpenProcess(ProcessQueryLimitedInformation, false, shellPid);
        if (shellProcess.IsInvalid)
            throw new DeElevationException("Shell-Prozess kann nicht geöffnet werden.", LastError());
        if (!OpenProcessToken(shellProcess, TokenDuplicate | TokenQuery | TokenAssignPrimary, out var shellToken))
            throw new DeElevationException("Token des Shell-Prozesses kann nicht geöffnet werden.", LastError());

        using (shellToken)
        {
            string? tokenSid;
            using (var identity = new WindowsIdentity(shellToken.DangerousGetHandle()))
                tokenSid = identity.User?.Value;
            if (!string.Equals(tokenSid, sid, StringComparison.OrdinalIgnoreCase))
                throw new DeElevationException("Die Shell gehört nicht dem angemeldeten Benutzer.");

            if (!GetTokenInformation(shellToken, TokenElevationClass, out var elevated, sizeof(int), out _))
                throw new DeElevationException("Erhöhungsstatus des Shell-Tokens nicht lesbar.", LastError());
            if (elevated != 0)
                throw new DeElevationException("Die Shell läuft mit Adminrechten.");

            if (!DuplicateTokenEx(shellToken, MaximumAllowed, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out var primary))
                throw new DeElevationException("Token kann nicht dupliziert werden.", LastError());

            using (primary)
            {
                if (!CreateEnvironmentBlock(out var environment, primary, false))
                    throw new DeElevationException("Umgebung des Benutzers kann nicht erzeugt werden.", LastError());
                try
                {
                    if (!CreateProcessWithTokenW(primary, 0, cmd.FileName, commandLine, CreateSuspended | CreateUnicodeEnvironment,
                            environment, Path.GetDirectoryName(cmd.FileName), ref startup, out var info))
                        throw new DeElevationException("Start mit Benutzerrechten fehlgeschlagen.", LastError());
                    return info;
                }
                finally
                {
                    DestroyEnvironmentBlock(environment);
                }
            }
        }
    }

    private static Win32Exception LastError() => new(Marshal.GetLastPInvokeError());

    /// <summary>Returns true if processes were still active when the wait ended (entry gone or stop requested).</summary>
    private async Task<bool> WaitAsync(
        SafeKernelHandle process, SafeKernelHandle? job, Func<bool> stillInstalled, IProgress<string>? p,
        CancellationToken stopWaiting)
    {
        var sincePresenceCheck = Stopwatch.StartNew();
        uint lastActive = 0;
        var queryFailureReported = false;
        while (true)
        {
            var active = ActiveProcesses(process, job, out var queryFailed);
            if (queryFailed && !queryFailureReported)
            {
                p?.Report("Hinweis: Die Prozesse des Job-Objekts können nicht abgefragt werden – es wird nur auf den "
                          + "gestarteten Prozess gewartet.");
                queryFailureReported = true;
            }

            if (active == 0)
                return false;
            if (stopWaiting.IsCancellationRequested)
                break;
            if (job is not null && !queryFailed && active != lastActive)
            {
                p?.Report($"Warte auf {active} Prozess(e) des Deinstallers …");
                lastActive = active;
            }

            if (sincePresenceCheck.Elapsed >= PresencePollInterval)
            {
                if (!IsStillInstalled(stillInstalled))
                {
                    p?.Report("Uninstall-Eintrag ist verschwunden.");
                    return true;
                }
                sincePresenceCheck.Restart();
            }

            try
            {
                await Task.Delay(ActivityPollInterval, stopWaiting);
            }
            catch (OperationCanceledException)
            {
                // loop once more: records whether processes are still active, then ends
            }
        }
        p?.Report("Warten abgebrochen.");
        return true;
    }

    /// <summary>An exception from the presence check counts as "still installed" (never ends the wait early).</summary>
    private static bool IsStillInstalled(Func<bool> stillInstalled)
    {
        try
        {
            return stillInstalled();
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>
    /// Active processes of the job; without job — or if the job query fails (<paramref name="queryFailed"/>) — 1/0 for
    /// the started process.
    /// </summary>
    private static uint ActiveProcesses(SafeKernelHandle process, SafeKernelHandle? job, out bool queryFailed)
    {
        queryFailed = false;
        if (job is not null)
        {
            if (QueryInformationJobObject(job, JobObjectBasicAccountingInformation, out var info,
                    Marshal.SizeOf<JobObjectBasicAccountingInformationData>(), IntPtr.Zero))
                return info.ActiveProcesses;
            queryFailed = true;
        }

        return WaitForSingleObject(process, 0) == WaitObject0 ? 0u : 1u;
    }

    private static int? ExitCode(SafeKernelHandle process) =>
        WaitForSingleObject(process, 0) == WaitObject0 && GetExitCodeProcess(process, out var code) && code != StillActive
            ? unchecked((int)code)
            : null;

    private sealed class SafeKernelHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeKernelHandle() : base(true)
        {
        }

        public SafeKernelHandle(IntPtr handle) : base(true) => SetHandle(handle);

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicAccountingInformationData
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeKernelHandle CreateJobObjectW(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment,
        string? currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeKernelHandle job, SafeKernelHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeKernelHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeKernelHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(
        SafeKernelHandle job, int infoClass, out JobObjectBasicAccountingInformationData info, int length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeKernelHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeKernelHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeKernelHandle OpenProcess(
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeKernelHandle process, uint access, out SafeKernelHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        SafeKernelHandle token, int infoClass, out int info, int length, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        SafeKernelHandle token, uint access, IntPtr tokenAttributes, int impersonationLevel, int tokenType,
        out SafeKernelHandle newToken);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(
        out IntPtr environment, SafeKernelHandle token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessWithTokenW(
        SafeKernelHandle token, uint logonFlags, string applicationName, StringBuilder commandLine, uint creationFlags,
        IntPtr environment, string? currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);
}

/// <summary>
/// R48: a command that must run with the session user's non-elevated token could not be started that way (no shell
/// window, foreign or elevated shell token, missing privilege, …). Nothing was started; there is no elevated fallback.
/// </summary>
public sealed class DeElevationException(string message, Exception? inner = null) : Exception(message, inner);
