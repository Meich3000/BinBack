using BinBack.Core.Model;
using BinBack.Core.Platform;

namespace BinBack.App.Services;

/// <summary>Findings to review on the leftovers page.</summary>
/// <param name="ProgramName">Name for the backup folder and the page title.</param>
/// <param name="Items">The scan or forced-removal findings.</param>
/// <param name="User">Session user the findings were scanned for.</param>
/// <param name="RebootRequired">The uninstall/forced removal already requires a restart (shown with the results).</param>
public sealed record LeftoverReviewRequest(string ProgramName, IReadOnlyList<Leftover> Items, SessionUser User,
    bool RebootRequired);

/// <summary>The leftover review (spec §7.3 "Darstellung"): select → back up → delete → results.</summary>
public interface ILeftoverReview
{
    /// <summary>A review was started and not finished yet.</summary>
    bool IsPending { get; }

    /// <summary>Shows the pending review again (e.g. after the user navigated away).</summary>
    void Show();

    /// <summary>Shows the findings; completes when the user closes the review (after deleting, or cancelled).</summary>
    Task ReviewAsync(LeftoverReviewRequest request);
}

/// <summary>Navigation between the program list and the leftovers page.</summary>
public interface IPageNavigator
{
    void ShowLeftovers();

    /// <summary>Back to the page the leftovers page was opened from.</summary>
    void ReturnFromLeftovers();
}
