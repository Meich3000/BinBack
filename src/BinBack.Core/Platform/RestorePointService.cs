using System.Runtime.InteropServices;

namespace BinBack.Core.Platform;

/// <summary>Outcome of <see cref="RestorePointService.TryCreate"/>.</summary>
public enum RestorePointResult
{
    /// <summary>A restore point with a higher sequence number than before exists.</summary>
    Created,

    /// <summary>Windows reported success but created no point (one per 24 h, <c>SystemRestorePointCreationFrequency</c>).</summary>
    SkippedFrequencyLimit,

    /// <summary>System Restore (System Protection) is turned off — hint, not an error (spec §7.2 step 2).</summary>
    ProtectionOff,

    /// <summary>Anything else, including timeout and cancellation; details in <see cref="RestorePointService.LastError"/>.</summary>
    Failed,
}

/// <summary>
/// Optional restore point before uninstall/forced removal (spec §7.2 step 2) via WMI
/// <c>root\default:SystemRestore.CreateRestorePoint</c>. Never throws.
/// </summary>
/// <remarks>
/// <para>Flow (R52: the call is always attempted, there is no pre-check): (1) Read the highest existing
/// <c>SequenceNumber</c> (unreadable → remembered as unknown). (2) <c>CreateRestorePoint(description, RestorePointType
/// 1 = APPLICATION_UNINSTALL (R53), EventType 100 = BEGIN_SYSTEM_CHANGE)</c>. (3) Return value 0 → read the sequence
/// numbers again: higher → <see cref="RestorePointResult.Created"/>, not higher →
/// <see cref="RestorePointResult.SkippedFrequencyLimit"/> (since Windows 8 the call reports success but skips the point
/// within 24 h of the last one); before or after unreadable → <see cref="RestorePointResult.Failed"/> (not verifiable).
/// (4) Failure: return value or exception HRESULT 1058 / 0x80070422 (ERROR_SERVICE_DISABLED) →
/// <see cref="RestorePointResult.ProtectionOff"/>; any other failure → <see cref="RestorePointResult.ProtectionOff"/>
/// if <c>SystemRestoreConfig.RPSessionInterval</c> = 0 (used only to explain a failure), else
/// <see cref="RestorePointResult.Failed"/>.</para>
/// <para>Single call, no END_SYSTEM_CHANGE (101): the WMI method takes no sequence number, so an END call cannot be
/// paired with this BEGIN; <c>Checkpoint-Computer</c> uses the same single BEGIN_SYSTEM_CHANGE call and Windows
/// completes the point itself [assumption, verified in the Sandbox check, task 17].</para>
/// <para>The WMI work runs on the thread pool and is capped at <see cref="Timeout"/> (default 3 minutes); on timeout or
/// cancellation the result is <see cref="RestorePointResult.Failed"/> and the abandoned WMI call may still finish (and
/// create a point) in the background. <c>SystemRestorePointCreationFrequency</c> is never changed.</para>
/// </remarks>
public sealed class RestorePointService
{
    /// <summary>R53: RestorePointType APPLICATION_UNINSTALL.</summary>
    public const uint ApplicationUninstall = 1;
    public const uint BeginSystemChange = 100;
    public const string DefaultDescription = "BinBack";

    /// <summary>MAX_DESC_W (256 WCHAR incl. terminator) of SRSetRestorePoint.</summary>
    public const int MaxDescriptionLength = 255;

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(3);

    private const uint ErrorServiceDisabled = 1058;
    private const uint HResultServiceDisabled = 0x80070422;

    private readonly ISystemRestore _api;
    private volatile string? _lastError;

    public RestorePointService() : this(new WindowsSystemRestore())
    {
    }

    public RestorePointService(ISystemRestore api)
    {
        ArgumentNullException.ThrowIfNull(api);
        _api = api;
    }

    /// <summary>Cap for the whole WMI sequence.</summary>
    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    /// <summary>Reason/note of the last call that did not end in <see cref="RestorePointResult.Created"/>; null otherwise.</summary>
    public string? LastError => _lastError;

    /// <summary>Synchronous wrapper of <see cref="TryCreateAsync"/> (blocks up to <see cref="Timeout"/>).</summary>
    public RestorePointResult TryCreate(string description) =>
        TryCreateAsync(description, CancellationToken.None).GetAwaiter().GetResult();

    public async Task<RestorePointResult> TryCreateAsync(string description, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested)
                return Finish(RestorePointResult.Failed, "Cancelled before the restore point was requested.");

            var text = NormalizeDescription(description);
            var work = Task.Run(() => CreateCore(text), CancellationToken.None);
            using var stopDelay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var finished = await Task.WhenAny(work, Task.Delay(Timeout, stopDelay.Token)).ConfigureAwait(false);
            if (finished != work)
            {
                _ = work.ContinueWith(t => t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default); // observe a late failure of the abandoned call
                return Finish(RestorePointResult.Failed, cancellationToken.IsCancellationRequested
                    ? "Cancelled while waiting for System Restore; a point may still be created."
                    : $"System Restore did not answer within {Timeout.TotalSeconds:0} s (timeout); a point may still be created.");
            }

            await stopDelay.CancelAsync().ConfigureAwait(false);
            var (result, error) = await work.ConfigureAwait(false);
            return Finish(result, error);
        }
        catch (Exception ex)
        {
            return Finish(RestorePointResult.Failed, ex.Message);
        }
    }

    private (RestorePointResult, string?) CreateCore(string description)
    {
        uint? before = null;
        string? beforeError = null;
        try
        {
            before = _api.GetMaxSequenceNumber();
        }
        catch (Exception ex)
        {
            beforeError = ex.Message; // R52: still attempt the call; a disabled service is reported by the call itself
        }

        uint returnValue;
        try
        {
            returnValue = _api.CreateRestorePoint(description, ApplicationUninstall, BeginSystemChange);
        }
        catch (Exception ex)
        {
            var hresult = unchecked((uint)(ex is COMException com ? com.ErrorCode : ex.HResult));
            return IsServiceDisabled(hresult)
                ? (RestorePointResult.ProtectionOff, $"System Restore is turned off: {ex.Message}")
                : ExplainFailure($"CreateRestorePoint failed: {ex.Message}");
        }

        if (IsServiceDisabled(returnValue))
            return (RestorePointResult.ProtectionOff, $"System Restore is turned off (0x{returnValue:X8}).");
        if (returnValue != 0)
            return ExplainFailure($"CreateRestorePoint returned 0x{returnValue:X8}.");

        if (before is null)
            return (RestorePointResult.Failed,
                $"Restore point could not be verified: existing points were not readable ({beforeError}).");
        try
        {
            return _api.GetMaxSequenceNumber() > before
                ? (RestorePointResult.Created, null)
                : (RestorePointResult.SkippedFrequencyLimit,
                    "Windows reported success but created no new restore point (limit: one per 24 hours).");
        }
        catch (Exception ex)
        {
            return (RestorePointResult.Failed, $"Restore point could not be verified: {ex.Message}");
        }
    }

    private static bool IsServiceDisabled(uint code) => code is ErrorServiceDisabled or HResultServiceDisabled;

    /// <summary>R52: RPSessionInterval only explains a failed call (0 → protection off); never skips the attempt.</summary>
    private (RestorePointResult, string?) ExplainFailure(string error)
    {
        try
        {
            if (_api.IsProtectionEnabled() == false)
                return (RestorePointResult.ProtectionOff, $"System Restore is turned off (RPSessionInterval = 0). {error}");
        }
        catch (Exception)
        {
            // configuration not readable: report the original failure
        }
        return (RestorePointResult.Failed, error);
    }

    private RestorePointResult Finish(RestorePointResult result, string? error)
    {
        _lastError = result == RestorePointResult.Created ? null : error;
        return result;
    }

    private static string NormalizeDescription(string? description)
    {
        var text = description?.Trim();
        if (string.IsNullOrEmpty(text))
            return DefaultDescription;
        if (text.Length <= MaxDescriptionLength)
            return text;
        var cut = char.IsHighSurrogate(text[MaxDescriptionLength - 1]) ? MaxDescriptionLength - 1 : MaxDescriptionLength;
        return text[..cut];
    }
}
