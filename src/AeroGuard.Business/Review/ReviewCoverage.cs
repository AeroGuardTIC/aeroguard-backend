using AeroGuard.Models.Enums;

namespace AeroGuard.Business.Review;

/// <summary>
/// When a detection counts as human-reviewed, and the system-derived D13 flight milestones built on it
/// (OPS-G19, Thikal 2026-11-21: system-derived; Completed stays a manual Owner/SPHI step).
/// </summary>
public static class ReviewCoverage
{
    /// <summary>
    /// The effective verdict, or null while unresolved: no review yet, an open dispute, or an UNSURE verdict without
    /// an SPHI resolution (UNSURE blocks Inspection FINAL, report V1 choice 2026-11-21).
    /// </summary>
    public static DetectionVerdict? Effective(IReadOnlyCollection<DetectionVerdict> currentVerdicts, ReviewDisputeState? dispute, DetectionVerdict? resolvedVerdict)
    {
        if (dispute == ReviewDisputeState.Open)
            return null;
        if (dispute == ReviewDisputeState.Resolved)
            return resolvedVerdict;
        var distinct = currentVerdicts.Distinct().ToList();
        return distinct is [var only] && only != DetectionVerdict.Unsure ? only : null;
    }

    /// <summary>
    /// C-04 4.1: the effective decision on a no-box image/frame, or null while unresolved (no decision, UNSURE, or
    /// reviewers disagree). There is no SPHI resolution path for source disagreements yet (question 2 to Abi), so a
    /// disagreement clears only when the reviewers' current decisions agree.
    /// </summary>
    public static SourceVerdict? SourceEffective(IReadOnlyCollection<SourceVerdict> currentVerdicts)
    {
        var distinct = currentVerdicts.Distinct().ToList();
        return distinct is [var only] && only != SourceVerdict.Unsure ? only : null;
    }

    /// <summary>
    /// Planned → Uploaded (an accepted file) → Analyzed (every image and video frame has a successful current AI run)
    /// → Reviewed (every current detection has an effective verdict). Failed AI never advances; Completed is never touched.
    /// </summary>
    public static FlightState DeriveFlightState(FlightState current, bool hasMedia, bool allAnalysed, bool allReviewed) =>
        current == FlightState.Completed ? FlightState.Completed
        : !hasMedia ? FlightState.Planned
        : !allAnalysed ? FlightState.Uploaded
        : !allReviewed ? FlightState.Analyzed
        : FlightState.Reviewed;
}
