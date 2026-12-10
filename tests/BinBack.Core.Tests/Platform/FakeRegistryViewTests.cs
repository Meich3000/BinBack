using Microsoft.Win32;
using BinBack.Core.Model;
using BinBack.Core.Platform;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Platform;

public class FakeRegistryViewTests
{
    [Fact]
    public void FakeRegistryView_returns_values_case_insensitive()
    {
        var reg = new FakeRegistryView();
        reg.SetValue(@"HKLM\SOFTWARE\X", "Name", "Wert");

        var values = reg.GetValues(@"hklm\software\x", RegArch.X64);

        Assert.Equal("Wert", values["Name"]);
        Assert.Equal("Wert", values["name"]);
    }

    [Fact]
    public void FakeRegistryView_keeps_views_separate()
    {
        var reg = new FakeRegistryView();
        reg.SetValue(@"HKLM\SOFTWARE\X", "Name", "64", RegArch.X64);
        reg.SetValue(@"HKLM\SOFTWARE\X", "Name", "32", RegArch.X86);

        Assert.Equal("64", reg.GetValues(@"HKLM\SOFTWARE\X", RegArch.X64)["Name"]);
        Assert.Equal("32", reg.GetValues(@"HKLM\SOFTWARE\X", RegArch.X86)["Name"]);

        reg.AddKey(@"HKLM\SOFTWARE\OnlyX86", RegArch.X86);
        Assert.True(reg.KeyExists(@"HKLM\SOFTWARE\OnlyX86", RegArch.X86));
        Assert.False(reg.KeyExists(@"HKLM\SOFTWARE\OnlyX86", RegArch.X64));
    }

    [Fact]
    public void FakeRegistryView_lists_direct_subkeys_and_creates_parents()
    {
        var reg = new FakeRegistryView();
        reg.SetValue(@"HKLM\SOFTWARE\Uninstall\A", "DisplayName", "A");
        reg.AddKey(@"HKLM\SOFTWARE\Uninstall\B\Deep");

        Assert.True(reg.KeyExists(@"HKLM\SOFTWARE\Uninstall\B", RegArch.X64));
        Assert.Equal(["A", "B"], reg.GetSubKeyNames(@"hklm\software\uninstall", RegArch.X64).Order());
    }

    [Fact]
    public void FakeRegistryView_missing_key_returns_empty()
    {
        var reg = new FakeRegistryView();

        Assert.False(reg.KeyExists(@"HKLM\SOFTWARE\Missing", RegArch.X64));
        Assert.Empty(reg.GetSubKeyNames(@"HKLM\SOFTWARE\Missing", RegArch.X64));
        Assert.Empty(reg.GetValues(@"HKLM\SOFTWARE\Missing", RegArch.X64));
    }

    [Fact]
    public void FakeRegistryView_default_value_uses_empty_name()
    {
        var reg = new FakeRegistryView();
        reg.SetValue(@"HKCR\Foo", "", "Standard");

        Assert.Equal("Standard", reg.GetValues(@"HKCR\Foo", RegArch.X64)[""]);
    }

    [Fact]
    public void FakeRegistryView_DeleteKeyTree_removes_key_and_descendants_only()
    {
        var reg = new FakeRegistryView();
        reg.SetValue(@"HKLM\SOFTWARE\Vendor\App", "V", 1);
        reg.AddKey(@"HKLM\SOFTWARE\Vendor\App\Sub");
        reg.AddKey(@"HKLM\SOFTWARE\Vendor\AppOther");

        reg.DeleteKeyTree(@"hklm\software\vendor\app", RegArch.X64);

        Assert.False(reg.KeyExists(@"HKLM\SOFTWARE\Vendor\App", RegArch.X64));
        Assert.False(reg.KeyExists(@"HKLM\SOFTWARE\Vendor\App\Sub", RegArch.X64));
        Assert.True(reg.KeyExists(@"HKLM\SOFTWARE\Vendor\AppOther", RegArch.X64));
        Assert.Equal(["AppOther"], reg.GetSubKeyNames(@"HKLM\SOFTWARE\Vendor", RegArch.X64));

        reg.DeleteKeyTree(@"HKLM\SOFTWARE\Missing", RegArch.X64);
    }

    [Fact]
    public void CanRead_false_for_unreadable_key_and_reads_empty()
    {
        var reg = new FakeRegistryView();
        reg.AddUnreadableKey(@"HKLM\SOFTWARE\Locked");

        Assert.True(reg.KeyExists(@"hklm\software\locked", RegArch.X64));
        Assert.False(reg.CanRead(@"hklm\software\locked", RegArch.X64));
        Assert.Empty(reg.GetValues(@"HKLM\SOFTWARE\Locked", RegArch.X64));
        Assert.Empty(reg.GetSubKeyNames(@"HKLM\SOFTWARE\Locked", RegArch.X64));
        Assert.Equal(["Locked"], reg.GetSubKeyNames(@"HKLM\SOFTWARE", RegArch.X64));
        Assert.False(reg.KeyExists(@"HKLM\SOFTWARE\Locked", RegArch.X86));
        Assert.False(reg.CanRead(@"HKLM\SOFTWARE\Missing", RegArch.X64));
    }

    [Fact]
    public void CanRead_true_for_readable_empty_key()
    {
        var reg = new FakeRegistryView();
        reg.AddKey(@"HKCU\Software\Empty");

        Assert.True(reg.CanRead(@"HKCU\Software\Empty", RegArch.X64));
        Assert.Empty(reg.GetValues(@"HKCU\Software\Empty", RegArch.X64));
        Assert.Empty(reg.GetSubKeyNames(@"HKCU\Software\Empty", RegArch.X64));
    }

    [Fact]
    public void Fake_rejects_unknown_hive_prefix()
    {
        var reg = new FakeRegistryView();

        Assert.Throws<ArgumentException>(() => reg.AddKey(@"HKXX\Software"));
        Assert.Throws<ArgumentException>(() => reg.SetValue(@"SOFTWARE\X", "N", "v"));
        Assert.Throws<ArgumentException>(() => reg.KeyExists(@"HKEY_LOCAL_MACHINE\Software", RegArch.X64));
        Assert.Throws<ArgumentException>(() => reg.GetValues(@"HKXX\Software", RegArch.X64));
        reg.AddKey(@"hku\S-1-5-21-1\Software");
        reg.AddKey(@"HKCR\.txt");
    }

    [Fact]
    public void Fake_refuses_deleting_hive_root()
    {
        var reg = new FakeRegistryView();
        reg.AddKey(@"HKCU\Software\X");

        Assert.Throws<ArgumentException>(() => reg.DeleteKeyTree("HKCU", RegArch.X64));
        Assert.Throws<ArgumentException>(() => reg.DeleteKeyTree(@"hkcu\", RegArch.X64));
        Assert.True(reg.KeyExists(@"HKCU\Software\X", RegArch.X64));
    }

    [Fact]
    public void FakeRegistryView_DeleteValue_removes_only_that_value()
    {
        var reg = new FakeRegistryView();
        reg.SetValue(@"HKCU\Software\Run", "App", "app.exe");
        reg.SetValue(@"HKCU\Software\Run", "Other", "other.exe");

        reg.DeleteValue(@"hkcu\software\run", "app", RegArch.X64);
        reg.DeleteValue(@"HKCU\Software\Run", "Missing", RegArch.X64);
        reg.DeleteValue(@"HKCU\Software\MissingKey", "App", RegArch.X64);

        var values = reg.GetValues(@"HKCU\Software\Run", RegArch.X64);
        Assert.False(values.ContainsKey("App"));
        Assert.Equal("other.exe", values["Other"]);
    }

    [Fact]
    public void Fake_deletes_like_the_real_registry_and_reports_links()
    {
        var reg = new FakeRegistryView();
        reg.SetValue(@"HKLM\SOFTWARE\Vendor\App", "V", 1);
        reg.AddUnreadableKey(@"HKLM\SOFTWARE\Vendor\App\Denied");
        reg.AddKey(@"HKLM\SOFTWARE\Empty");
        reg.AddLink(@"HKU\S-1-5-21-1\Software\Link");

        Assert.Throws<UnauthorizedAccessException>(() => reg.DeleteKeyTree(@"HKLM\SOFTWARE\Vendor", RegArch.X64));
        Assert.Throws<UnauthorizedAccessException>(() => reg.DeleteValue(@"HKLM\SOFTWARE\Vendor\App\Denied", "X", RegArch.X64));
        Assert.Throws<IOException>(() => reg.DeleteKey(@"HKLM\SOFTWARE\Vendor\App", RegArch.X64)); // has subkeys
        Assert.True(reg.KeyExists(@"HKLM\SOFTWARE\Vendor\App", RegArch.X64));

        reg.DeleteKey(@"HKLM\SOFTWARE\Empty", RegArch.X64);
        Assert.False(reg.KeyExists(@"HKLM\SOFTWARE\Empty", RegArch.X64));
        Assert.True(reg.IsLink(@"hku\s-1-5-21-1\software\link", RegArch.X64));
        Assert.False(reg.IsLink(@"HKU\S-1-5-21-1\Software", RegArch.X64));
        reg.FailLinkCheck(@"HKU\S-1-5-21-1\Software");
        Assert.Throws<IOException>(() => reg.IsLink(@"HKU\S-1-5-21-1\Software", RegArch.X64));
    }

    [Fact]
    public void Fake_typed_values_infer_or_keep_kind_and_writes_need_an_existing_readable_key()
    {
        var reg = new FakeRegistryView();
        reg.SetValue(@"HKCU\Software\X", "S", "text");
        reg.SetValue(@"HKCU\Software\X", "D", 1);
        reg.SetValue(@"HKCU\Software\X", "Null", null);
        reg.SetValue(@"HKCU\Software\X", "E", RegistryValueKind.ExpandString, "%A%", RegArch.X64);

        var typed = reg.GetTypedValues(@"hkcu\software\x", RegArch.X64);

        Assert.Equal(new RegistryValueData(RegistryValueKind.String, "text"), typed["s"]);
        Assert.Equal(new RegistryValueData(RegistryValueKind.DWord, 1), typed["D"]);
        Assert.Equal(new RegistryValueData(RegistryValueKind.Unknown, null), typed["Null"]);
        Assert.Equal(new RegistryValueData(RegistryValueKind.ExpandString, "%A%"), typed["E"]);
        Assert.Equal("%A%", reg.GetValues(@"HKCU\Software\X", RegArch.X64)["E"]);

        Assert.Throws<IOException>(() => reg.SetValue(@"HKCU\Software\Missing", "V", RegistryValueKind.String, "v", RegArch.X64));
        Assert.Throws<ArgumentException>(() => reg.SetValue(@"HKCU\Software\X", "V", RegistryValueKind.DWord, "v", RegArch.X64));
        reg.AddUnreadableKey(@"HKCU\Software\Denied");
        Assert.Throws<UnauthorizedAccessException>(() => reg.SetValue(@"HKCU\Software\Denied", "V", RegistryValueKind.String, "v", RegArch.X64));
        Assert.Throws<UnauthorizedAccessException>(() => reg.GetTypedValues(@"HKCU\Software\Denied", RegArch.X64)); // M2
        Assert.Empty(reg.GetTypedValues(@"HKCU\Software\Missing", RegArch.X64));
        reg.FailValueReads(@"HKCU\Software\Broken");
        Assert.True(reg.CanRead(@"HKCU\Software\Broken", RegArch.X64));
        Assert.Throws<IOException>(() => reg.GetTypedValues(@"HKCU\Software\Broken", RegArch.X64));
        reg.AddKey(@"HKCU\Software\ Spaced ");
        Assert.True(reg.KeyExists(@"HKCU\Software\ Spaced ", RegArch.X64)); // M4: names are not trimmed
        Assert.False(reg.KeyExists(@"HKCU\Software\Spaced", RegArch.X64));

        reg.CreateKey(@"HKCU\Software\New\Deep", RegArch.X64);
        Assert.True(reg.KeyExists(@"HKCU\Software\New", RegArch.X64));
        Assert.False(reg.KeyExists(@"HKCU\Software\New\Deep", RegArch.X86));
    }
}
