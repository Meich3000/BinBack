using BinBack.Core.Model;

namespace BinBack.Core.Platform;

/// <summary>
/// <see cref="IServiceView"/> over the registry key <c>HKLM\SYSTEM\CurrentControlSet\Services</c> (64-bit view): reads
/// <c>ImagePath</c> and <c>Type</c> of every subkey.
/// </summary>
/// <remarks>
/// <c>ImagePath</c> prefixes as written by the kernel/SCM are made usable for path comparison:
/// <c>\SystemRoot\…</c> → <c>%SystemRoot%\…</c>; a relative <c>System32\…</c>/<c>SysWOW64\…</c> (relative to the Windows
/// directory, typical for drivers) → <c>%SystemRoot%\System32\…</c>; <c>\??\</c> (also after a leading quote) removed.
/// Keys without a string <c>ImagePath</c> (e.g. driver groups) are skipped.
/// </remarks>
public sealed class WindowsServiceView(IRegistryView registry) : IServiceView
{
    private const string ServicesKey = @"HKLM\SYSTEM\CurrentControlSet\Services";

    /// <summary>Kernel (0x1), file system (0x2), adapter (0x4) and recognizer (0x8) drivers.</summary>
    private const int DriverTypeMask = 0xF;

    public IReadOnlyList<ServiceInfo> List()
    {
        var result = new List<ServiceInfo>();
        IReadOnlyList<string> names;
        try
        {
            names = registry.GetSubKeyNames(ServicesKey, RegArch.X64);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
                                       or ArgumentException)
        {
            return result;
        }

        foreach (var name in names)
        {
            try
            {
                var values = registry.GetValues($@"{ServicesKey}\{name}", RegArch.X64);
                if (values.GetValueOrDefault("ImagePath") is not string imagePath || string.IsNullOrWhiteSpace(imagePath))
                    continue;

                var isDriver = values.GetValueOrDefault("Type") switch
                {
                    int type => (type & DriverTypeMask) != 0,
                    long type => (type & DriverTypeMask) != 0,
                    _ => true, // unknown type: treat as driver (only shown, never deleted)
                };
                result.Add(new ServiceInfo(name, ExpandImagePath(imagePath), isDriver));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or System.Security.SecurityException or ArgumentException)
            {
                // skip this service
            }
        }
        return result;
    }

    /// <summary>Resolves the kernel prefixes of an <c>ImagePath</c> (see class remarks).</summary>
    public static string ExpandImagePath(string imagePath)
    {
        var text = imagePath.Trim();
        var quote = text.StartsWith('"') ? "\"" : "";
        var path = text[quote.Length..];

        if (path.StartsWith(@"\??\", StringComparison.Ordinal))
            path = path[4..];
        else if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            path = @"%SystemRoot%\" + path[@"\SystemRoot\".Length..];
        else if (path.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase)
                 || path.StartsWith(@"SysWOW64\", StringComparison.OrdinalIgnoreCase))
            path = @"%SystemRoot%\" + path;

        return quote + path;
    }
}
