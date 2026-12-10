using BinBack.App.Resources;

namespace BinBack.App.Services;

/// <summary>
/// User texts of <c>Leftover.ReasonKey</c> and <c>BackupItem.FailureReason</c> values (spec §7.3 "Begründung"):
/// resource <c>Reason_&lt;key with '.' replaced by '_'&gt;</c>, e.g. <c>scan.inInstallFolder</c> →
/// <c>Reason_scan_inInstallFolder</c>.
/// </summary>
public static class ReasonTexts
{
    public static string ResourceKey(string reasonKey)
    {
        ArgumentNullException.ThrowIfNull(reasonKey);
        return "Reason_" + reasonKey.Replace('.', '_');
    }

    /// <summary>The text in the UI language; an unknown key is shown as is (never empty).</summary>
    public static string For(string? reasonKey)
    {
        if (string.IsNullOrWhiteSpace(reasonKey))
            return "";
        return Strings.ResourceManager.GetString(ResourceKey(reasonKey), Strings.Culture) is { Length: > 0 } text
            ? text
            : reasonKey;
    }
}
