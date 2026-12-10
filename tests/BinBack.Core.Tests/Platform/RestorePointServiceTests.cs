using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using BinBack.Core.Platform;
using BinBack.Core.Tests.Fakes;

namespace BinBack.Core.Tests.Platform;

/// <summary>
/// Decision logic over <see cref="FakeSystemRestore"/>. The real WMI path never creates a restore point here (Sandbox
/// check, task 17); <see cref="Real_wmi_reads_are_read_only_smoke"/> only queries.
/// </summary>
public class RestorePointServiceTests
{
    private readonly FakeSystemRestore _api = new();

    [Fact]
    public void New_point_with_higher_sequence_number_is_Created()
    {
        _api.SequenceNumbers.AddRange([40, 41]);

        var result = new RestorePointService(_api).TryCreate("BinBack: 7-Zip");

        Assert.Equal(RestorePointResult.Created, result);
        Assert.Equal([("BinBack: 7-Zip", RestorePointService.ApplicationUninstall, RestorePointService.BeginSystemChange)],
            _api.Created);
        Assert.Equal(1u, RestorePointService.ApplicationUninstall); // R53
        Assert.Equal(100u, RestorePointService.BeginSystemChange);
    }

    [Fact]
    public void First_point_ever_is_Created()
    {
        Assert.Equal(RestorePointResult.Created, new RestorePointService(_api).TryCreate("x"));
    }

    [Fact]
    public void Success_without_new_point_is_SkippedFrequencyLimit()
    {
        _api.SequenceNumbers.Add(41);
        _api.FrequencyLimited = true;

        var service = new RestorePointService(_api);

        Assert.Equal(RestorePointResult.SkippedFrequencyLimit, service.TryCreate("x"));
        Assert.NotNull(service.LastError);
    }

    [Fact]
    public void RPSessionInterval_zero_never_skips_the_attempt()
    {
        _api.ProtectionEnabled = false; // R52: no pre-check

        Assert.Equal(RestorePointResult.Created, new RestorePointService(_api).TryCreate("x"));
        Assert.Single(_api.Created);
    }

    [Fact]
    public void Other_failure_with_RPSessionInterval_zero_is_ProtectionOff()
    {
        _api.ProtectionEnabled = false;
        _api.CreateReturnValue = 0x80004005;

        var service = new RestorePointService(_api);

        Assert.Equal(RestorePointResult.ProtectionOff, service.TryCreate("x"));
        Assert.Contains("RPSessionInterval", service.LastError);
        Assert.Contains("0x80004005", service.LastError);
    }

    [Fact]
    public void Exception_with_RPSessionInterval_zero_is_ProtectionOff()
    {
        _api.ProtectionEnabled = false;
        _api.CreateError = new ManagementException("generic failure");

        Assert.Equal(RestorePointResult.ProtectionOff, new RestorePointService(_api).TryCreate("x"));
    }

    [Fact]
    public void Failure_with_unreadable_configuration_is_Failed()
    {
        _api.ConfigError = new ManagementException("config not readable");
        _api.CreateReturnValue = 0x80004005;

        Assert.Equal(RestorePointResult.Failed, new RestorePointService(_api).TryCreate("x"));
    }

    [Theory]
    [InlineData(1058u)] // ERROR_SERVICE_DISABLED
    [InlineData(0x80070422u)] // HRESULT_FROM_WIN32(ERROR_SERVICE_DISABLED)
    public void Service_disabled_return_value_is_ProtectionOff(uint returnValue)
    {
        _api.CreateReturnValue = returnValue;

        Assert.Equal(RestorePointResult.ProtectionOff, new RestorePointService(_api).TryCreate("x"));
    }

    [Fact]
    public void Service_disabled_exception_is_ProtectionOff()
    {
        _api.CreateError = new COMException("disabled", unchecked((int)0x80070422));

        Assert.Equal(RestorePointResult.ProtectionOff, new RestorePointService(_api).TryCreate("x"));
    }

    [Fact]
    public void Other_return_value_is_Failed_with_code()
    {
        _api.CreateReturnValue = 0x80070005;

        var service = new RestorePointService(_api);

        Assert.Equal(RestorePointResult.Failed, service.TryCreate("x"));
        Assert.Contains("0x80070005", service.LastError);
    }

    [Fact]
    public void Exception_from_create_is_Failed_not_thrown()
    {
        _api.CreateError = new ManagementException("boom");

        var service = new RestorePointService(_api);

        Assert.Equal(RestorePointResult.Failed, service.TryCreate("x"));
        Assert.Contains("boom", service.LastError);
    }

    [Fact]
    public void Unreadable_points_before_still_attempts_but_is_not_verifiable()
    {
        _api.ListError = new UnauthorizedAccessException("denied");
        _api.ListErrorOnCall = 1;

        var service = new RestorePointService(_api);

        Assert.Equal(RestorePointResult.Failed, service.TryCreate("x"));
        Assert.Single(_api.Created); // R52
        Assert.Contains("denied", service.LastError);
    }

    [Fact]
    public void Unreadable_points_before_and_disabled_service_is_ProtectionOff()
    {
        _api.ListError = new ManagementException("not available");
        _api.CreateReturnValue = 1058;

        Assert.Equal(RestorePointResult.ProtectionOff, new RestorePointService(_api).TryCreate("x"));
    }

    [Fact]
    public void Unreadable_points_after_is_Failed()
    {
        _api.ListError = new ManagementException("gone");
        _api.ListErrorOnCall = 2;

        var service = new RestorePointService(_api);

        Assert.Equal(RestorePointResult.Failed, service.TryCreate("x"));
        Assert.Single(_api.Created);
        Assert.Contains("gone", service.LastError);
    }

    [Fact]
    public void Successful_call_clears_LastError()
    {
        var service = new RestorePointService(_api);
        _api.CreateReturnValue = 1;
        service.TryCreate("x");
        _api.CreateReturnValue = 0;

        Assert.Equal(RestorePointResult.Created, service.TryCreate("x"));
        Assert.Null(service.LastError);
    }

    [Fact]
    public void Description_is_trimmed_defaulted_and_capped()
    {
        var service = new RestorePointService(_api);

        service.TryCreate("   ");
        service.TryCreate(new string('a', 300));
        service.TryCreate(" BinBack: x ");

        Assert.Equal(RestorePointService.DefaultDescription, _api.Created[0].Description);
        Assert.Equal(RestorePointService.MaxDescriptionLength, _api.Created[1].Description.Length);
        Assert.Equal("BinBack: x", _api.Created[2].Description);
    }

    [Fact]
    public async Task Hanging_call_is_Failed_after_the_timeout()
    {
        using var gate = new ManualResetEventSlim(false);
        _api.CreateGate = gate;
        var service = new RestorePointService(_api) { Timeout = TimeSpan.FromMilliseconds(100) };

        try
        {
            Assert.Equal(RestorePointResult.Failed, await service.TryCreateAsync("x", CancellationToken.None));
            Assert.Contains("time", service.LastError, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public async Task Cancellation_is_Failed_not_thrown()
    {
        using var gate = new ManualResetEventSlim(false);
        _api.CreateGate = gate;
        using var cts = new CancellationTokenSource();
        var service = new RestorePointService(_api);

        try
        {
            var task = service.TryCreateAsync("x", cts.Token);
            await cts.CancelAsync();
            Assert.Equal(RestorePointResult.Failed, await task);
            Assert.Contains("cancel", service.LastError, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public async Task Already_cancelled_token_calls_nothing()
    {
        Assert.Equal(RestorePointResult.Failed,
            await new RestorePointService(_api).TryCreateAsync("x", new CancellationToken(canceled: true)));
        Assert.Empty(_api.Created);
    }

    [Fact]
    public void Default_timeout_is_three_minutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(3), RestorePointService.DefaultTimeout);
        Assert.Equal(RestorePointService.DefaultTimeout, new RestorePointService(_api).Timeout);
    }

    /// <summary>Read-only: queries the System Restore configuration and existing points; never creates one.</summary>
    [Fact]
    [Trait("Category", "DesktopSession")] // needs a real Windows 11 desktop (not the CI server runner)
    public void Real_wmi_reads_are_read_only_smoke()
    {
        var wmi = new WindowsSystemRestore();
        using var identity = WindowsIdentity.GetCurrent();
        var elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        try
        {
            _ = wmi.IsProtectionEnabled();
            _ = wmi.GetMaxSequenceNumber();
        }
        catch (Exception ex) when (!elevated && ex is ManagementException or UnauthorizedAccessException or COMException)
        {
            // non-elevated test run: the SystemRestore class needs administrator rights
        }
    }
}
