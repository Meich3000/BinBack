// BinBack sandbox test payload. Compiled by build-test-installers.ps1 with the .NET Framework C# compiler
// (csc.exe from %WINDIR%\Microsoft.NET\Framework64\v4.0.30319 - C# 5 only, runs on the .NET Framework 4.8 that every
// Windows 11 and Windows Sandbox has). Windows application: no console window.
//
// Modes:
//   BinBackTestTool.exe "<Product>"   (Start-menu shortcut of the test installers) writes the runtime leftovers a typical
//                                  program leaves behind and no uninstaller removes:
//                                    %ProgramData%\<Product>\state.txt
//                                    %APPDATA%\<Product>\settings.txt
//                                    %LOCALAPPDATA%\<Product>\cache.txt
//                                    HKCU\Software\BinBackTest Vendor\<Product>   (value LastRun)
//   --wait [seconds]               stays running (default: until terminated) - "running process" for forced removal
//                                  and child process of the per-user test uninstaller
//   --service                      real Windows service (ServiceBase); started by the SCM, runs until stopped
//   --task                         scheduled-task action; does nothing
using System;
using System.IO;
using System.ServiceProcess;
using System.Threading;
using Microsoft.Win32;

internal static class Program
{
    private const string Vendor = "BinBackTest Vendor";

    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--service")
        {
            ServiceBase.Run(new TestService());
            return 0;
        }
        if (args.Length > 0 && args[0] == "--task")
            return 0;
        if (args.Length > 0 && args[0] == "--wait")
        {
            int seconds;
            if (args.Length > 1 && int.TryParse(args[1], out seconds) && seconds > 0)
                Thread.Sleep(TimeSpan.FromSeconds(seconds));
            else
                Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        var product = args.Length > 0 && args[0].Trim().Length > 0 ? args[0].Trim() : "BinBackTest";
        try
        {
            WriteFile(Environment.SpecialFolder.CommonApplicationData, product, "state.txt");
            WriteFile(Environment.SpecialFolder.ApplicationData, product, "settings.txt");
            WriteFile(Environment.SpecialFolder.LocalApplicationData, product, "cache.txt");
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\" + Vendor + @"\" + product))
            {
                key.SetValue("LastRun", DateTime.Now.ToString("s"));
            }
        }
        catch (Exception)
        {
            return 1;
        }
        return 0;
    }

    private static void WriteFile(Environment.SpecialFolder root, string product, string fileName)
    {
        var folder = Path.Combine(Environment.GetFolderPath(root), product);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, fileName), "BinBack sandbox test data (" + product + ")\r\n");
    }
}

/// <summary>Minimal SCM-compatible service: starts at once, idles, stops when the SCM asks.</summary>
internal sealed class TestService : ServiceBase
{
    public TestService()
    {
        ServiceName = "BinBackTestService";
        CanStop = true;
        AutoLog = false; // no event log source "BinBackTestService" is created (it would remain after the test)
    }

    protected override void OnStart(string[] args)
    {
    }

    protected override void OnStop()
    {
    }
}
