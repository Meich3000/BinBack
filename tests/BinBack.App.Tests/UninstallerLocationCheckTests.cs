using BinBack.App.Services;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using static BinBack.App.Tests.FlowData;

namespace BinBack.App.Tests;

public class UninstallerLocationCheckTests
{
    private static readonly Func<string, bool> Exists = _ => true;

    [Fact]
    public void Machine_uninstaller_in_user_writable_folder_is_reported()
    {
        var tool = Program("Tool") with { UninstallString = @"C:\Tools\Tool\uninst.exe /S" };
        var files = new FakeFiles(@"C:\Tools");

        Assert.Equal(@"C:\Tools\Tool\uninst.exe", UninstallerLocationCheck.FindWritableUninstaller(tool, files, Exists));
    }

    [Fact]
    public void Admin_only_location_is_not_reported()
    {
        var tool = Program("Tool") with { UninstallString = @"""C:\Program Files\Tool\uninst.exe"" /S" };
        var files = new FakeFiles();

        Assert.Null(UninstallerLocationCheck.FindWritableUninstaller(tool, files, Exists));
        Assert.Equal([@"C:\Program Files\Tool\uninst.exe", @"C:\Program Files\Tool", @"C:\Program Files", @"C:\"],
            files.Checked);
    }

    [Fact]
    public void Quiet_uninstaller_is_checked_too()
    {
        var tool = Program("Tool") with
        {
            UninstallString = @"C:\Program Files\Tool\uninst.exe",
            QuietUninstallString = @"""C:\Users\Public\uninst.exe"" /quiet",
        };

        Assert.Equal(@"C:\Users\Public\uninst.exe",
            UninstallerLocationCheck.FindWritableUninstaller(tool, new FakeFiles(@"C:\Users\Public\uninst.exe"), Exists));
    }

    [Fact]
    public void User_scope_store_msiexec_and_missing_files_are_not_checked()
    {
        var files = new FakeFiles(@"C:\");
        var user = Program("Tool", scope: ProgramScope.User) with { UninstallString = @"C:\Tools\uninst.exe" };
        var store = Program("App", ProgramKind.Store) with { UninstallString = @"C:\Tools\uninst.exe" };
        var msi = Program("Msi", ProgramKind.Msi) with { UninstallString = "MsiExec.exe /X{11111111-1111-1111-1111-111111111111}" };
        var missing = Program("Gone") with { UninstallString = @"C:\Tools\gone.exe" };

        Assert.Null(UninstallerLocationCheck.FindWritableUninstaller(user, files, Exists));
        Assert.Null(UninstallerLocationCheck.FindWritableUninstaller(store, files, Exists));
        Assert.Null(UninstallerLocationCheck.FindWritableUninstaller(msi, files, Exists));
        Assert.Null(UninstallerLocationCheck.FindWritableUninstaller(missing, files, _ => false));
        Assert.Empty(files.Checked);
    }

    /// <summary>Writable = exactly the given paths; records every check.</summary>
    private sealed class FakeFiles(params string[] writable) : INativeFileOps
    {
        public List<string> Checked { get; } = [];

        public bool IsWritableByNonAdmins(string path)
        {
            Checked.Add(path);
            return writable.Contains(path, StringComparer.OrdinalIgnoreCase);
        }

        public NativeDeleteResult Delete(string path, DeleteEntryKind kind, IReadOnlyList<ReparseAncestor> allowed) =>
            throw new InvalidOperationException("never called");

        public bool IsReparsePoint(string path) => throw new InvalidOperationException("never called");

        public bool MoveFileExDelayed(string path) => throw new InvalidOperationException("never called");
    }
}
