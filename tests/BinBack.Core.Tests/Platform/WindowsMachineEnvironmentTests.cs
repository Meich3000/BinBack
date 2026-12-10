using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Platform;

/// <summary>Read-only checks of the system environment block (R49).</summary>
public class WindowsMachineEnvironmentTests
{
    [Fact]
    public void System32_is_the_system_directory()
    {
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.System), WindowsMachineEnvironment.Instance.System32,
            ignoreCase: true);
    }

    [Theory]
    [InlineData("SystemRoot", Environment.SpecialFolder.Windows)]
    [InlineData("windir", Environment.SpecialFolder.Windows)]
    [InlineData("ProgramFiles", Environment.SpecialFolder.ProgramFiles)]
    [InlineData("ProgramFiles(x86)", Environment.SpecialFolder.ProgramFilesX86)]
    [InlineData("ProgramData", Environment.SpecialFolder.CommonApplicationData)]
    public void Machine_variables_have_the_system_values(string name, Environment.SpecialFolder folder)
    {
        Assert.Equal(Environment.GetFolderPath(folder), new WindowsMachineEnvironment().GetMachineVariable(name),
            ignoreCase: true);
    }

    [Fact]
    public void Process_only_variables_are_not_visible()
    {
        var name = $"BINBACK_TEST_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(name, @"C:\Users\u\evil"); // unique name: no other test is affected
        try
        {
            Assert.Null(new WindowsMachineEnvironment().GetMachineVariable(name));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }
}
