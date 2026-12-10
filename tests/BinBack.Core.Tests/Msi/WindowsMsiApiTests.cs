using BinBack.Core.Msi;

namespace BinBack.Core.Tests.Msi;

/// <summary>Read-only checks against the live msi.dll. ConfigureProductAbsent is never called from tests.</summary>
public class WindowsMsiApiTests
{
    [Fact]
    public void QueryProductState_for_unknown_product_returns_Unknown()
    {
        var code = Guid.NewGuid().ToString("B").ToUpperInvariant();

        Assert.Equal(MsiProductState.Unknown, new WindowsMsiApi().QueryProductState(code));
    }

    [Fact]
    public void GetLocalPackage_for_unknown_product_returns_null()
    {
        var code = Guid.NewGuid().ToString("B").ToUpperInvariant();

        Assert.Null(new WindowsMsiApi().GetLocalPackage(code));
    }

    private static string CurrentSid => System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;

    [Fact]
    public void User_context_queries_for_unknown_product_return_Unknown_and_null()
    {
        var code = Guid.NewGuid().ToString("B").ToUpperInvariant();
        var api = new WindowsMsiApi();

        Assert.Equal(MsiProductState.Unknown, api.QueryUserProductState(code, CurrentSid));
        Assert.Null(api.GetUserLocalPackage(code, CurrentSid));
    }

    [Fact]
    public void User_context_query_never_reports_a_machine_product_C1()
    {
        // A machine-wide MSI on this PC (e.g. a VC++ runtime) is Installed for QueryProductState, but not in the
        // per-user contexts of the current user.
        var api = new WindowsMsiApi();
        using var uninstall = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine,
            Microsoft.Win32.RegistryView.Registry64).OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
        var machineProduct = (uninstall?.GetSubKeyNames() ?? [])
            .Where(name => MsiGuid.TryNormalize(name, out _))
            .FirstOrDefault(name => api.QueryProductState(name) == MsiProductState.Installed
                                    && api.GetLocalPackage(name) is not null);
        if (machineProduct is null)
            return; // no machine MSI on this PC: nothing to discriminate

        Assert.Equal(MsiProductState.Unknown, api.QueryUserProductState(machineProduct, CurrentSid));
        Assert.Null(api.GetUserLocalPackage(machineProduct, CurrentSid));
    }
}
