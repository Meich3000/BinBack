using System.Security.Principal;
using BinBack.Core.Platform;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Platform;

public class SessionUserTests
{
    private const string ProfileList = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
    private const string SessionSid = "S-1-5-21-1-2-3-1001";
    private const string AdminSid = "S-1-5-21-1-2-3-1002";
    private const string OtherSid = "S-1-5-21-1-2-3-1003";
    private const uint OwnSession = 2;
    private const uint ConsoleSession = 1;

    private readonly FakeRegistryView _reg = new();
    private readonly FakeSource _source = new();

    public SessionUserTests()
    {
        _source.Current = (AdminSid, @"PC\Admin");
        _source.CurrentProfile = @"C:\Users\Admin";
        _source.Sids[@"PC\anna"] = SessionSid;
        _source.Sids[@"PC\Admin"] = AdminSid;
        _source.Sids[@"PC\Other"] = OtherSid;
        _reg.SetValue(ProfileList, "ProfilesDirectory", @"C:\Users")
            .SetValue($@"{ProfileList}\{SessionSid}", "ProfileImagePath", @"C:\Users\anna")
            .SetValue($@"{ProfileList}\{AdminSid}", "ProfileImagePath", @"C:\Users\Admin")
            .SetValue($@"{ProfileList}\{OtherSid}", "ProfileImagePath", @"C:\Users\Other");
    }

    private SessionUser Detect() => SessionUser.Detect(_reg, _source);

    [Fact]
    public void Session_user_other_than_process_user_is_foreign_admin_case()
    {
        _source.OwnSession = OwnSession;
        _source.Accounts[OwnSession] = @"PC\anna";

        Assert.Equal(new SessionUser(SessionSid, @"PC\anna", @"C:\Users\anna", IsForeignAdmin: true), Detect());
    }

    [Fact]
    public void Session_user_equal_to_process_user_is_not_foreign_admin_case()
    {
        _source.OwnSession = OwnSession;
        _source.Accounts[OwnSession] = @"PC\Admin";

        Assert.Equal(new SessionUser(AdminSid, @"PC\Admin", @"C:\Users\Admin", IsForeignAdmin: false), Detect());
    }

    [Fact]
    public void Own_session_is_preferred_over_console_session()
    {
        // RDP / fast user switching: the tool runs in session 2 (anna), someone else is at the console (session 1).
        _source.OwnSession = OwnSession;
        _source.ConsoleSession = ConsoleSession;
        _source.Accounts[OwnSession] = @"PC\anna";
        _source.Accounts[ConsoleSession] = @"PC\Other";

        Assert.Equal(SessionSid, Detect().Sid);
    }

    [Theory]
    [InlineData(null)] // ProcessIdToSessionId failed
    [InlineData(0u)] // session 0 (service context)
    [InlineData(OwnSession)] // own session has no logged-on user
    public void Console_session_is_used_if_own_session_is_unusable(uint? ownSession)
    {
        _source.OwnSession = ownSession;
        _source.ConsoleSession = ConsoleSession;
        _source.Accounts[0] = @"PC\Admin";
        _source.Accounts[ConsoleSession] = @"PC\anna";

        var user = Detect();

        Assert.Equal(SessionSid, user.Sid);
        Assert.True(user.IsForeignAdmin);
    }

    [Fact]
    public void Sid_comparison_ignores_case()
    {
        _source.OwnSession = OwnSession;
        _source.Accounts[OwnSession] = @"PC\Admin";
        _source.Sids[@"PC\Admin"] = AdminSid.ToLowerInvariant();

        Assert.False(Detect().IsForeignAdmin);
    }

    [Fact]
    public void Profile_path_expands_machine_variables()
    {
        _source.OwnSession = OwnSession;
        _source.Accounts[OwnSession] = @"PC\anna";
        _reg.SetValue($@"{ProfileList}\{SessionSid}", "ProfileImagePath", @"%SystemDrive%\Users\anna");

        var expected = Environment.ExpandEnvironmentVariables(@"%SystemDrive%\Users\anna");
        Assert.Equal(expected, Detect().ProfilePath, ignoreCase: true);
    }

    [Theory]
    [InlineData(null)] // no session user at all (service context, nobody logged on)
    [InlineData(@"PC\Unknown")] // account cannot be translated to a SID
    public void Without_session_user_falls_back_to_process_identity(string? account)
    {
        _source.OwnSession = OwnSession;
        _source.ConsoleSession = ConsoleSession;
        if (account is not null)
            _source.Accounts[OwnSession] = account;

        Assert.Equal(new SessionUser(AdminSid, @"PC\Admin", @"C:\Users\Admin", IsForeignAdmin: false), Detect());
    }

    [Fact]
    public void Fallback_uses_process_profile_if_profile_list_has_none()
    {
        var user = SessionUser.Detect(new FakeRegistryView(), _source);

        Assert.Equal(new SessionUser(AdminSid, @"PC\Admin", @"C:\Users\Admin", IsForeignAdmin: false), user);
    }

    [Theory]
    [InlineData(true)] // ProfileList\<SID> exists but cannot be read
    [InlineData(false)] // ProfileList\<SID> missing
    public void Unreadable_profile_of_foreign_session_user_is_unknown_and_not_guessed(bool keyExists)
    {
        // R29: ProfilesDirectory (C:\Users) + user name is NOT used; foreign-admin case stays detected (R28).
        _source.OwnSession = OwnSession;
        _source.Accounts[OwnSession] = @"PC\anna";
        var reg = new FakeRegistryView().SetValue(ProfileList, "ProfilesDirectory", @"C:\Users");
        if (keyExists)
            reg.AddUnreadableKey($@"{ProfileList}\{SessionSid}");

        Assert.Equal(new SessionUser(SessionSid, @"PC\anna", "", IsForeignAdmin: true), SessionUser.Detect(reg, _source));
    }

    [Fact]
    public void Unreadable_profile_of_process_user_uses_process_profile()
    {
        _source.OwnSession = OwnSession;
        _source.Accounts[OwnSession] = @"PC\Admin";
        _source.CurrentProfile = @"C:\Users\Admin.PC";
        _reg.AddUnreadableKey($@"{ProfileList}\{AdminSid}");

        Assert.Equal(new SessionUser(AdminSid, @"PC\Admin", @"C:\Users\Admin.PC", IsForeignAdmin: false), Detect());
    }

    [Fact]
    public void Detect_on_this_machine_returns_a_session_user()
    {
        var user = SessionUser.Detect(new WindowsRegistryView());

        Assert.StartsWith("S-1-", user.Sid, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(user.AccountName));
        Assert.True(Path.IsPathFullyQualified(user.ProfilePath));
        if (!user.IsForeignAdmin)
            Assert.Equal(WindowsIdentity.GetCurrent().User!.Value, user.Sid, ignoreCase: true);
    }

    private sealed class FakeSource : ISessionUserSource
    {
        public uint? OwnSession { get; set; }

        public uint? ConsoleSession { get; set; }

        public Dictionary<uint, string> Accounts { get; } = [];

        public Dictionary<string, string> Sids { get; } = new(StringComparer.OrdinalIgnoreCase);

        public (string Sid, string AccountName) Current { get; set; }

        public string CurrentProfile { get; set; } = "";

        public uint? GetOwnSessionId() => OwnSession;

        public uint? GetActiveConsoleSessionId() => ConsoleSession;

        public string? GetSessionAccountName(uint sessionId) => Accounts.GetValueOrDefault(sessionId);

        public string? TranslateToSid(string accountName) => Sids.GetValueOrDefault(accountName);

        public (string Sid, string AccountName) GetCurrentIdentity() => Current;

        public string GetCurrentProfilePath() => CurrentProfile;
    }
}
