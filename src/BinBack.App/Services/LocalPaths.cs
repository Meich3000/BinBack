using System.IO;
using BinBack.Core.Platform;
using BinBack.Core.Safety;

namespace BinBack.App.Services;

/// <summary>Registry-supplied paths the elevated UI may touch (icons, "Installationsordner öffnen").</summary>
internal static class LocalPaths
{
    /// <summary>
    /// True only for a fully qualified drive-letter path on a local FIXED drive, normalized with machine variables only
    /// (R51). Rejected before any file-system call: non-machine variables (this process may run under another account),
    /// UNC / <c>\\?\</c> / <c>\\.\</c> / <c>//</c> paths (network access, NTLM leak), relative and drive-relative paths.
    /// Network, removable and optical drives are rejected too (could block or point elsewhere). Existence is not checked.
    /// </summary>
    public static bool TryNormalizeOnLocalFixedDrive(string? rawPath, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(rawPath) || PathNormalizer.ContainsNonMachineVariable(rawPath))
            return false;

        var expanded = PathNormalizer.ExpandVariables(rawPath, WindowsMachineEnvironment.Instance, otherVariables: null).Trim();
        if (expanded.Length < 3 || expanded[0] is '\\' or '/' || expanded[1] != ':' || expanded[2] is not ('\\' or '/')
            || !char.IsAsciiLetter(expanded[0]) || !Path.IsPathFullyQualified(expanded))
            return false;

        if (new DriveInfo(expanded[..1]).DriveType != DriveType.Fixed)
            return false;

        try
        {
            path = PathNormalizer.Normalize(expanded);
            return true;
        }
        catch (ArgumentException)
        {
            path = "";
            return false;
        }
    }
}
