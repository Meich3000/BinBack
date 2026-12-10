using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Platform;

/// <summary>
/// Smoke tests against the real CreateProcess/job object API. Only harmless System32 tools are started (cmd.exe with
/// <c>exit</c>, PING.EXE against the loopback address as a timed child process); nothing is written anywhere.
/// </summary>
public class JobObjectProcessRunnerTests
{
    private static readonly string System32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
    private static readonly string Cmd = Path.Combine(System32, "cmd.exe");
    private static readonly string Ping = Path.Combine(System32, "PING.EXE");

    [Fact]
    public async Task Returns_the_exit_code_of_the_started_process()
    {
        var progress = new List<string>();

        var result = await new JobObjectProcessRunner().RunAndWaitForJobAsync(
            new ProcessCommand(Cmd, "/d /c exit 3"), () => true, new SyncProgress(progress), CancellationToken.None);

        Assert.Equal(new ProcessRunResult(3, false), result);
        Assert.NotEmpty(progress);
    }

    [Fact]
    public async Task Waits_for_child_processes_after_the_launcher_exits()
    {
        // cmd starts PING (about 2 s) in the background and exits at once, like an NSIS launcher.
        var watch = Stopwatch.StartNew();

        var result = await new JobObjectProcessRunner().RunAndWaitForJobAsync(
            new ProcessCommand(Cmd, $"/d /c start \"\" /b \"{Ping}\" -n 3 127.0.0.1 >nul & exit 5"),
            () => true, null, CancellationToken.None);

        Assert.Equal(new ProcessRunResult(5, false), result);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(1500), $"returned after {watch.Elapsed}");
    }

    [Fact]
    public async Task Stops_waiting_when_the_entry_disappears()
    {
        var watch = Stopwatch.StartNew();

        var result = await new JobObjectProcessRunner().RunAndWaitForJobAsync(
            new ProcessCommand(Ping, "-n 8 127.0.0.1"), () => false, null, CancellationToken.None);

        Assert.Equal(new ProcessRunResult(null, true), result); // PING still runs: no exit code yet
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"returned after {watch.Elapsed}");
    }

    [Fact]
    public async Task Failing_presence_check_counts_as_still_installed()
    {
        var watch = Stopwatch.StartNew();

        var result = await new JobObjectProcessRunner { PresencePollInterval = TimeSpan.FromMilliseconds(100) }
            .RunAndWaitForJobAsync(new ProcessCommand(Ping, "-n 2 127.0.0.1"),
                () => throw new IOException("fake: registry error"), null, CancellationToken.None);

        Assert.Equal(new ProcessRunResult(0, false), result); // waited for PING to end (about 1 s)
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(700), $"returned after {watch.Elapsed}");
    }

    [Fact]
    public async Task Stops_waiting_on_request()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();

        var result = await new JobObjectProcessRunner().RunAndWaitForJobAsync(
            new ProcessCommand(Ping, "-n 8 127.0.0.1"), () => true, null, stop.Token);

        Assert.Equal(new ProcessRunResult(null, true), result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"returned after {watch.Elapsed}");
    }

    [Fact]
    public async Task Start_failure_throws_Win32Exception()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"BinBack.Tests.{Guid.NewGuid():N}.exe");

        await Assert.ThrowsAsync<Win32Exception>(() => new JobObjectProcessRunner().RunAndWaitForJobAsync(
            new ProcessCommand(missing, ""), () => true, null, CancellationToken.None));
    }

    [Fact]
    public async Task Relative_file_name_is_refused()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => new JobObjectProcessRunner().RunAndWaitForJobAsync(
            new ProcessCommand("cmd.exe", "/c exit 0"), () => true, null, CancellationToken.None));
    }

    /// <summary>
    /// R48 smoke test. xUnit 2 has no runtime skip, so the test branches on the environment: if a desktop shell exists
    /// whose token belongs to this process's user, and this process is elevated (only then does it hold
    /// SeImpersonatePrivilege, which <c>CreateProcessWithTokenW</c> needs), the de-elevated start must work (exit code
    /// 0). Otherwise it must fail with <see cref="DeElevationException"/> — never silently start with this process's token.
    /// </summary>
    [Fact]
    [Trait("Category", "DesktopSession")] // needs a real Windows 11 desktop (not the CI server runner)
    public async Task De_elevated_start_runs_as_the_shell_user_or_fails_without_fallback()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User!.Value;
        var command = new ProcessCommand(Cmd, "/d /c exit 0") { RunAsSessionUserSid = sid };

        Task<ProcessRunResult> Run() =>
            new JobObjectProcessRunner().RunAndWaitForJobAsync(command, () => true, null, CancellationToken.None);

        var shellIsOwn = string.Equals(ShellTokenSid(), sid, StringComparison.OrdinalIgnoreCase);
        if (shellIsOwn && IsElevated(identity))
            Assert.Equal(new ProcessRunResult(0, false), await Run());
        else
            await Assert.ThrowsAsync<DeElevationException>(Run);
    }

    [Fact]
    public async Task De_elevation_refuses_a_foreign_session_sid()
    {
        var command = new ProcessCommand(Cmd, "/d /c exit 0") { RunAsSessionUserSid = "S-1-5-21-1-2-3-999999" };

        await Assert.ThrowsAsync<DeElevationException>(() => new JobObjectProcessRunner().RunAndWaitForJobAsync(
            command, () => true, null, CancellationToken.None));
    }

    [Fact]
    public async Task De_elevation_refuses_command_lines_over_1024_chars_before_anything_else()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var command = new ProcessCommand(Cmd, "/d /c exit 0 " + new string('x', 1024))
        {
            RunAsSessionUserSid = identity.User!.Value,
        };

        var ex = await Assert.ThrowsAsync<DeElevationException>(() => new JobObjectProcessRunner().RunAndWaitForJobAsync(
            command, () => true, null, CancellationToken.None));
        Assert.Contains("1024", ex.Message);
    }

    /// <summary>SID of the desktop shell's token owner; null if there is no shell or its token cannot be read.</summary>
    private static string? ShellTokenSid()
    {
        var shell = GetShellWindow();
        if (shell == IntPtr.Zero || GetWindowThreadProcessId(shell, out var pid) == 0 || pid == 0)
            return null;

        using var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid || !OpenProcessToken(process, 0x0008 | 0x0002, out var token)) // QUERY | DUPLICATE
            return null;

        using (token)
        using (var shellIdentity = new WindowsIdentity(token.DangerousGetHandle()))
            return shellIdentity.User?.Value;
    }

    private static bool IsElevated(WindowsIdentity identity) =>
        GetTokenInformation(identity.AccessToken, 20, out var elevated, sizeof(int), out _) && elevated != 0;

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        SafeAccessTokenHandle token, int infoClass, out int info, int length, out int returnLength);

    private sealed class SyncProgress(List<string> sink) : IProgress<string>
    {
        public void Report(string value)
        {
            lock (sink)
                sink.Add(value);
        }
    }
}
