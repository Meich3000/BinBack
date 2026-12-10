using BinBack.Core.Msi;

namespace BinBack.Core.Tests.Msi;

public class MsiGuidTests
{
    // Live values read on 2026-12-09 (development PC) from HKLM\SOFTWARE\Classes\Installer\Products.
    [Theory]
    [InlineData("{91E79414-DB41-4030-9A13-E133EE30F1D5}", "41497E1914BD0304A9311E33EE031F5D")]
    [InlineData("{CA5A01D0-63E0-4FE2-9947-427039A9DEBF}", "0D10A5AC0E362EF499742407939AEDFB")]
    [InlineData("{DF3680A9-B4C6-48D1-ACEF-0FF004446314}", "9A0863FD6C4B1D84CAFEF00F40443641")]
    public void Pack_matches_live_values(string productCode, string packed)
    {
        Assert.Equal(packed, MsiGuid.Pack(productCode));
        Assert.Equal(productCode, MsiGuid.Unpack(packed));
        Assert.Equal(productCode, MsiGuid.Unpack(MsiGuid.Pack(productCode)));
    }

    [Theory]
    [InlineData("91e79414-db41-4030-9a13-e133ee30f1d5")]
    [InlineData("{91e79414-DB41-4030-9a13-E133EE30F1D5}")]
    public void Pack_accepts_codes_without_braces_and_any_case(string productCode) =>
        Assert.Equal("41497E1914BD0304A9311E33EE031F5D", MsiGuid.Pack(productCode));

    [Fact]
    public void Unpack_accepts_lowercase_and_returns_uppercase_with_braces() =>
        Assert.Equal("{91E79414-DB41-4030-9A13-E133EE30F1D5}", MsiGuid.Unpack("41497e1914bd0304a9311e33ee031f5d"));

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("{91E79414-DB41-4030-9A13-E133EE30F1D5")]
    [InlineData("91E79414DB4140309A13E133EE30F1D5")]
    [InlineData("{91E79414-DB41-4030-9A13-E133EE30F1DZ}")]
    public void Pack_rejects_invalid_codes(string productCode) =>
        Assert.Throws<ArgumentException>(() => MsiGuid.Pack(productCode));

    [Theory]
    [InlineData("")]
    [InlineData("41497E1914BD0304A9311E33EE031F5")]
    [InlineData("41497E1914BD0304A9311E33EE031F5D0")]
    [InlineData("41497E1914BD0304A9311E33EE031F5Z")]
    [InlineData("{91E79414-DB41-4030-9A13-E133EE30F1D5}")]
    public void Unpack_rejects_invalid_packed_codes(string packed) =>
        Assert.Throws<ArgumentException>(() => MsiGuid.Unpack(packed));

    [Fact]
    public void Null_input_throws_ArgumentException()
    {
        Assert.ThrowsAny<ArgumentException>(() => MsiGuid.Pack(null!));
        Assert.ThrowsAny<ArgumentException>(() => MsiGuid.Unpack(null!));
    }

    [Theory]
    [InlineData("{ca5a01d0-63e0-4fe2-9947-427039a9debf}", true, "{CA5A01D0-63E0-4FE2-9947-427039A9DEBF}")]
    [InlineData("ca5a01d0-63e0-4fe2-9947-427039a9debf", true, "{CA5A01D0-63E0-4FE2-9947-427039A9DEBF}")]
    [InlineData("CA5A01D063E04FE29947427039A9DEBF", false, null)]
    [InlineData("Microsoft.VCRedist", false, null)]
    [InlineData(null, false, null)]
    public void TryNormalize_accepts_braced_or_dashed_guids_only(string? code, bool ok, string? expected)
    {
        Assert.Equal(ok, MsiGuid.TryNormalize(code, out var normalized));
        Assert.Equal(expected, normalized);
    }
}
