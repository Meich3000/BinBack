using System.Reflection;
using System.Runtime.InteropServices;
using BinBack.Core.Msi;

namespace BinBack.Core.Tests.Platform;

/// <summary>R26: native DLLs are loaded from System32 only (no DLL planting next to the elevated EXE).</summary>
public class DllImportSearchPathTests
{
    [Fact]
    public void Core_assembly_restricts_dll_import_search_to_System32()
    {
        var attribute = typeof(CoreAssembly).Assembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();

        Assert.NotNull(attribute);
        Assert.Equal(DllImportSearchPath.System32, attribute.Paths);
    }

    [Fact]
    public void WindowsMsiApi_imports_are_restricted_to_System32()
    {
        var imports = typeof(WindowsMsiApi)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.GetCustomAttribute<DllImportAttribute>() is not null)
            .ToList();

        Assert.Equal(4, imports.Count); // + MsiGetProductInfoExW (C1)
        Assert.All(imports, m =>
            Assert.Equal(DllImportSearchPath.System32, m.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>()?.Paths));
    }
}
