using System.IO;
using System.Reflection;
using System.Text;

namespace BinBack.App.Services;

/// <summary>
/// License texts embedded in the EXE (see the csproj): third-party notices first, then the components' notice files,
/// then the GPL-3.0 itself. The single-file EXE is often passed on alone, so the MIT notices of the bundled components
/// (and the GPL's "Appropriate Legal Notices") must be readable inside the program.
/// </summary>
internal static class LicenseTexts
{
    /// <summary>Logical names of the embedded resources, in display order.</summary>
    internal static readonly string[] ResourceNames =
    [
        "Licenses/THIRD-PARTY-NOTICES.md",
        "Licenses/WPF-UI-LICENSE.txt",
        "Licenses/WPF-UI-ThirdPartyNotices.txt",
        "Licenses/CommunityToolkit-LICENSE.txt",
        "Licenses/CommunityToolkit-ThirdPartyNotices.txt",
        "Licenses/dotnet-runtime-LICENSE.txt",
        "Licenses/windowsdesktop-runtime-LICENSE.txt",
        "Licenses/dotnet-runtime-THIRD-PARTY-NOTICES.txt",
        "Licenses/System.Management-THIRD-PARTY-NOTICES.txt",
        "Licenses/LICENSE",
    ];

    /// <summary>All texts, each under a "=== name ===" header. Throws if a resource is missing (build error).</summary>
    public static string Load()
    {
        var assembly = typeof(LicenseTexts).Assembly;
        var text = new StringBuilder();
        foreach (var name in ResourceNames)
        {
            using var stream = assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"License resource missing: {name}");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            text.Append("===== ").Append(name["Licenses/".Length..]).AppendLine(" =====").AppendLine();
            text.AppendLine(reader.ReadToEnd().TrimEnd()).AppendLine().AppendLine();
        }
        return text.ToString();
    }
}
