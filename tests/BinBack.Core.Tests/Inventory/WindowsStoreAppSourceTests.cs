using System.Security.Principal;
using BinBack.Core.Inventory;
using BinBack.Core.Model;

namespace BinBack.Core.Tests.Inventory;

/// <summary>Read-only checks against the live PackageManager. RemoveAsync is never called from tests.</summary>
public class WindowsStoreAppSourceTests
{
    [Fact]
    public void List_for_current_user_maps_packages_to_store_programs()
    {
        var sid = WindowsIdentity.GetCurrent().User!.Value;

        var programs = new WindowsStoreAppSource().List(sid);

        Assert.All(programs, p =>
        {
            Assert.Equal(ProgramKind.Store, p.Kind);
            Assert.Equal(ProgramScope.User, p.Scope);
            Assert.Equal($"Store|{p.PackageFullName}", p.Id);
            Assert.False(string.IsNullOrWhiteSpace(p.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(p.PackageFamilyName));
            Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", p.Version);
            Assert.Equal("", p.RegistryKeyPath);
            Assert.False(p.IsBroken);
        });
        Assert.All(
            programs.Where(p => p.PackageFullName!.StartsWith("Microsoft.VCLibs.", StringComparison.OrdinalIgnoreCase)),
            p => Assert.True(p.IsSystemComponent));
    }

    [Fact]
    public void List_for_invalid_sid_returns_empty_instead_of_throwing()
    {
        Assert.Empty(new WindowsStoreAppSource().List("not-a-sid"));
    }
}
