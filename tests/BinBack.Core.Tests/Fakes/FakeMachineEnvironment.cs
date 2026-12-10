using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Fakes;

/// <summary>
/// <see cref="IMachineEnvironment"/> with fixed system values: <c>C:\Windows</c>, <c>C:\Program Files</c>, … (names
/// case-insensitive); <see cref="Variables"/> can be changed per test.
/// </summary>
public sealed class FakeMachineEnvironment : IMachineEnvironment
{
    public Dictionary<string, string> Variables { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SystemRoot"] = @"C:\Windows",
        ["windir"] = @"C:\Windows",
        ["SystemDrive"] = "C:",
        ["ProgramFiles"] = @"C:\Program Files",
        ["ProgramFiles(x86)"] = @"C:\Program Files (x86)",
        ["ProgramData"] = @"C:\ProgramData",
    };

    public string System32 { get; set; } = @"C:\Windows\System32";

    public string? GetMachineVariable(string name) => Variables.GetValueOrDefault(name);
}
