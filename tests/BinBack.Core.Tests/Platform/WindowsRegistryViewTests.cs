using Microsoft.Win32;
using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.Core.Tests.Platform;

/// <summary>Round-trip against a throwaway key under HKCU\Software\BinBack.Tests, removed after each test.</summary>
public sealed class WindowsRegistryViewTests : IDisposable
{
    private const string Root = @"Software\BinBack.Tests";
    private readonly string _sub = $@"{Root}\{Guid.NewGuid():N}";
    private readonly WindowsRegistryView _reg = new();

    private readonly List<string> _links = [];

    private string FullPath => $@"HKCU\{_sub}";

    public void Dispose()
    {
        foreach (var link in _links)
            TestRegistryLink.Remove(link); // as links: .NET's DeleteSubKeyTree would follow them
        Registry.CurrentUser.DeleteSubKeyTree(_sub, throwOnMissingSubKey: false);
        using var root = Registry.CurrentUser.OpenSubKey(Root, writable: true);
        if (root is { SubKeyCount: 0, ValueCount: 0 })
            Registry.CurrentUser.DeleteSubKey(Root, throwOnMissingSubKey: false);
    }

    [Fact]
    public void GetValues_maps_registry_types_and_keeps_expand_sz_unexpanded()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(_sub))
        {
            key.SetValue("", "default");
            key.SetValue("Sz", "text", RegistryValueKind.String);
            key.SetValue("Expand", @"%ProgramFiles%\App", RegistryValueKind.ExpandString);
            key.SetValue("Dword", 42, RegistryValueKind.DWord);
            key.SetValue("Qword", 1L << 40, RegistryValueKind.QWord);
            key.SetValue("Bin", new byte[] { 1, 2, 3 }, RegistryValueKind.Binary);
            key.SetValue("Multi", new[] { "a", "b" }, RegistryValueKind.MultiString);
        }

        var values = _reg.GetValues(FullPath.ToLowerInvariant(), RegArch.X64);

        Assert.Equal("default", values[""]);
        Assert.Equal("text", values["sz"]);
        Assert.Equal(@"%ProgramFiles%\App", values["Expand"]);
        Assert.Equal(42, values["Dword"]);
        Assert.Equal(1L << 40, values["Qword"]);
        Assert.Equal(new byte[] { 1, 2, 3 }, values["Bin"]);
        Assert.Equal(new[] { "a", "b" }, values["Multi"]);
    }

    [Fact]
    public void Missing_key_is_empty_and_deletes_are_no_ops()
    {
        var missing = $@"{FullPath}\Missing";

        Assert.False(_reg.KeyExists(missing, RegArch.X64));
        Assert.Empty(_reg.GetSubKeyNames(missing, RegArch.X64));
        Assert.Empty(_reg.GetValues(missing, RegArch.X64));
        _reg.DeleteKeyTree(missing, RegArch.X64);
        _reg.DeleteValue(missing, "X", RegArch.X64);
    }

    [Fact]
    public void Lists_subkeys_and_deletes_value_and_key_tree()
    {
        using (var key = Registry.CurrentUser.CreateSubKey($@"{_sub}\Child\Grandchild"))
            key.SetValue("V", "x");
        using (var key = Registry.CurrentUser.CreateSubKey(_sub))
            key.SetValue("Keep", "y");

        Assert.Equal(["Child"], _reg.GetSubKeyNames(FullPath, RegArch.X64));

        _reg.DeleteValue($@"{FullPath}\Child\Grandchild", "v", RegArch.X64);
        Assert.Empty(_reg.GetValues($@"{FullPath}\Child\Grandchild", RegArch.X64));

        _reg.DeleteKeyTree($@"{FullPath}\Child", RegArch.X64);
        Assert.False(_reg.KeyExists($@"{FullPath}\Child", RegArch.X64));
        Assert.True(_reg.KeyExists(FullPath, RegArch.X64));
        Assert.Equal("y", _reg.GetValues(FullPath, RegArch.X64)["Keep"]);
    }

    [Fact]
    public void CanRead_true_for_existing_key_false_for_missing()
    {
        Registry.CurrentUser.CreateSubKey(_sub).Dispose();

        Assert.True(_reg.CanRead(FullPath, RegArch.X64));
        Assert.False(_reg.CanRead($@"{FullPath}\Missing", RegArch.X64));
    }

    [Fact]
    [Trait("Category", "DesktopSession")] // needs a real Windows 11 desktop (not the CI server runner)
    public void GetTypedValues_reports_kinds_of_system_values_read_only()
    {
        var current = _reg.GetTypedValues(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion", RegArch.X64);
        var session = _reg.GetTypedValues(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager", RegArch.X64);
        var environment = _reg.GetTypedValues(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment", RegArch.X64);

        Assert.Equal(RegistryValueKind.String, current["CurrentBuild"].Kind);
        Assert.IsType<string>(current["CurrentBuild"].Data);
        Assert.Equal(RegistryValueKind.DWord, current["CurrentMajorVersionNumber"].Kind);
        Assert.IsType<int>(current["CurrentMajorVersionNumber"].Data);
        Assert.Equal(RegistryValueKind.QWord, current["InstallTime"].Kind);
        Assert.IsType<long>(current["InstallTime"].Data);
        Assert.Equal(RegistryValueKind.Binary, current["DigitalProductId"].Kind);
        Assert.IsType<byte[]>(current["DigitalProductId"].Data);
        Assert.Equal(RegistryValueKind.MultiString, session["BootExecute"].Kind);
        Assert.IsType<string[]>(session["BootExecute"].Data);
        Assert.Equal(RegistryValueKind.ExpandString, environment["Path"].Kind);
        Assert.Contains("%", (string)environment["Path"].Data!); // not expanded
        Assert.Empty(_reg.GetTypedValues($@"{FullPath}\Missing", RegArch.X64));
    }

    [Fact]
    public void GetSubKeyNamesOrThrow_throws_for_an_unreadable_key_where_GetSubKeyNames_is_empty_read_only()
    {
        Assert.Contains("Windows", _reg.GetSubKeyNamesOrThrow(@"HKLM\SOFTWARE\Microsoft", RegArch.X64));
        Assert.Empty(_reg.GetSubKeyNamesOrThrow($@"{FullPath}\Missing", RegArch.X64));

        // HKLM\SECURITY: readable for SYSTEM only (also not for elevated administrators)
        Assert.True(_reg.KeyExists(@"HKLM\SECURITY", RegArch.X64));
        Assert.ThrowsAny<Exception>(() => _reg.GetSubKeyNamesOrThrow(@"HKLM\SECURITY", RegArch.X64));
        Assert.Empty(_reg.GetSubKeyNames(@"HKLM\SECURITY", RegArch.X64));
    }

    [Fact]
    public void SetValue_rejects_unknown_kind_and_missing_key_without_writing()
    {
        var missing = $@"{FullPath}\Missing";

        Assert.Throws<ArgumentException>(() => _reg.SetValue(missing, "V", RegistryValueKind.Unknown, "v", RegArch.X64));
        Assert.Throws<IOException>(() => _reg.SetValue(missing, "V", RegistryValueKind.String, "v", RegArch.X64));
        Assert.False(_reg.KeyExists(missing, RegArch.X64));
    }

    [Fact]
    public void Rejects_unknown_hive_and_hive_root_delete()
    {
        Assert.Throws<ArgumentException>(() => _reg.KeyExists(@"HKXX\Software", RegArch.X64));
        Assert.Throws<ArgumentException>(() => _reg.DeleteKeyTree("HKCU", RegArch.X64));
        Assert.Throws<ArgumentException>(() => _reg.DeleteKey("HKCU", RegArch.X64));
    }

    private void Link(string link, string target)
    {
        _links.Add($@"{_sub}\{link}");
        TestRegistryLink.Create($@"{_sub}\{link}", $@"{_sub}\{target}");
    }

    [Fact]
    public void Registry_links_are_reported_and_never_followed_when_deleting()
    {
        using (var target = Registry.CurrentUser.CreateSubKey($@"{_sub}\Target\Child"))
            target.SetValue("V", "keep");
        using (var tree = Registry.CurrentUser.CreateSubKey($@"{_sub}\Tree\Real"))
            tree.SetValue("R", 1);
        Link(@"Tree\Link", "Target");
        Link("ValueLink", @"Target\Child");
        Assert.Equal("keep", _reg.GetValues($@"{FullPath}\Tree\Link\Child", RegArch.X64)["V"]); // the link works

        Assert.True(_reg.IsLink($@"{FullPath}\Tree\Link", RegArch.X64));
        Assert.False(_reg.IsLink($@"{FullPath}\Tree", RegArch.X64));
        Assert.False(_reg.IsLink($@"{FullPath}\Missing", RegArch.X64));
        Assert.True(_reg.IsLink(@"HKLM\SYSTEM\CurrentControlSet", RegArch.X64)); // read-only: the system's own link
        Assert.False(_reg.IsLink(@"HKLM\SYSTEM\Select", RegArch.X64));

        Assert.Throws<IOException>(() => _reg.DeleteValue($@"{FullPath}\ValueLink", "V", RegArch.X64));
        _reg.DeleteKeyTree($@"{FullPath}\Tree", RegArch.X64);
        _reg.DeleteKeyTree($@"{FullPath}\ValueLink", RegArch.X64); // the link itself, not its target

        Assert.False(_reg.KeyExists($@"{FullPath}\Tree", RegArch.X64));
        Assert.False(_reg.IsLink($@"{FullPath}\ValueLink", RegArch.X64));
        Assert.Equal(["Target"], _reg.GetSubKeyNames(FullPath, RegArch.X64));
        Assert.Equal("keep", _reg.GetValues($@"{FullPath}\Target\Child", RegArch.X64)["V"]);
    }

    [Fact]
    public void DeleteKey_removes_only_a_key_without_subkeys()
    {
        using (var key = Registry.CurrentUser.CreateSubKey($@"{_sub}\Parent\Child"))
            key.SetValue("V", 1);

        Assert.Throws<IOException>(() => _reg.DeleteKey($@"{FullPath}\Parent", RegArch.X64));
        Assert.True(_reg.KeyExists($@"{FullPath}\Parent\Child", RegArch.X64));

        _reg.DeleteKey($@"{FullPath}\Parent\Child", RegArch.X64); // values go with the key
        _reg.DeleteKey($@"{FullPath}\Missing", RegArch.X64);

        Assert.False(_reg.KeyExists($@"{FullPath}\Parent\Child", RegArch.X64));
        Assert.True(_reg.KeyExists($@"{FullPath}\Parent", RegArch.X64));
    }
}
