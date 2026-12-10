using System.Runtime.InteropServices;

// R26: the app runs elevated; native DLLs (msi.dll, …) are loaded from System32 only, never from the EXE folder.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace BinBack.Core;

/// <summary>
/// Marker type for the BinBack.Core assembly (used for assembly lookups in tests).
/// </summary>
public static class CoreAssembly
{
}
