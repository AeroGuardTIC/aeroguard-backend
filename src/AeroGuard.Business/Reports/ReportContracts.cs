using AeroGuard.Business.Common;
using AeroGuard.Business.Media;
using AeroGuard.Models.Enums;

namespace AeroGuard.Business.Reports;

/// <summary>Evidence counts of one mission (all flights, V1). Built by DataAccess from the current run per image/frame.</summary>
public record ReadinessCounts(
    int Flights, int FlightsWithoutEvidence,
    int Sources, int SourcesAnalysed, int SourcesFailed, int SourcesInProgress, int SourcesNotAnalysed, int SourcesWithoutBoxes,
    int VideosExtracting, int VideosExtractionFailed,
    int Detections, int DetectionsResolved, int DetectionsNotReviewed, int DetectionsUnsure, int OpenDisputes,
    int MockDetections, int RealDetections, int MockSources,
    int NoBoxNotReviewed = 0, int NoBoxUnresolved = 0, int NoBoxMissedRisk = 0,
    int BelowReviewThreshold = 0, double? ReviewThreshold = null,
    int MissedRiskRecorded = 0); // R4c (D12.2 a): active missed-risk records on images/frames WITH AI boxes; disclosure only

public record ReadinessItem(string Code, string Text);

/// <summary><c>CanSignOffFinal</c>: the caller is an SPHI of the mission's unit who does not own it (C-04 4.4), whatever the evidence state.</summary>
public record ReportReadinessDto(
    string MissionCode, string MissionState, bool CanGenerate, bool CanGenerateDraft, bool CanGenerateFinal,
    IReadOnlyList<ReadinessItem> Blockers, IReadOnlyList<ReadinessItem> Disclosures, ReadinessCounts Counts, bool CanSignOffFinal);

public record ReportDto(
    Guid Id, string Code, string MissionCode, int VersionNo, string Kind, DateTime CreatedAtUtc, string CreatedByPublicUid,
    long SizeBytes, string Sha256, bool ContainsMock);

public interface IReportService
{
    Task<ServiceResult<ReportReadinessDto>> ReadinessAsync(Guid actorId, string missionCode, CancellationToken ct = default);
    Task<ServiceResult<IReadOnlyList<ReportDto>>> ListAsync(Guid actorId, string missionCode, CancellationToken ct = default);
    Task<ServiceResult<ReportDto>> GenerateAsync(Guid actorId, string missionCode, string? kind, CancellationToken ct = default);
    Task<ServiceResult<MediaContent>> OpenPdfAsync(Guid actorId, Guid reportId, CancellationToken ct = default);
}

/// <summary>
/// Inspection readiness (S10 §10.3, report V1 choices of 2026-11-21, C-04 decisions 4.2/4.3 of 27 Nov). FINAL is blocked by
/// anything not yet analysed, an unreviewed or UNSURE detection, an open dispute, an AI or frame-extraction failure, a flight
/// without evidence, MOCK output (MOCK is DRAFT only), or an analysed image/frame without an AI box that has no definite human
/// decision (C-04 4.1 Option A, Abi 26 Nov).
/// </summary>
public static class ReportReadiness
{
    public static (IReadOnlyList<ReadinessItem> Blockers, IReadOnlyList<ReadinessItem> Disclosures) Evaluate(ReadinessCounts c)
    {
        var blockers = new List<ReadinessItem>();
        var disclosures = new List<ReadinessItem>();
        void Block(bool when, string code, string text) { if (when) blockers.Add(new(code, text)); }
        void Disclose(bool when, string code, string text) { if (when) disclosures.Add(new(code, text)); }

        Block(c.Sources == 0 && c.VideosExtracting == 0, "NO_EVIDENCE", "No analysable image or video frame in this mission yet.");
        Block(c.SourcesNotAnalysed > 0, "NOT_ANALYSED", $"{c.SourcesNotAnalysed} image(s)/frame(s) have no AI run yet.");
        Block(c.SourcesInProgress > 0, "ANALYSIS_RUNNING", $"{c.SourcesInProgress} image(s)/frame(s) are still being analysed.");
        Block(c.VideosExtracting > 0, "FRAMES_PENDING", $"{c.VideosExtracting} video(s) are still being split into frames.");
        Block(c.DetectionsNotReviewed > 0, "NOT_REVIEWED", $"{c.DetectionsNotReviewed} AI finding(s) have no human review.");
        Block(c.DetectionsUnsure > 0, "UNSURE", $"{c.DetectionsUnsure} finding(s) are marked UNSURE; the reviewer must record a definite verdict.");
        Block(c.OpenDisputes > 0, "OPEN_DISPUTE", $"{c.OpenDisputes} reviewer dispute(s) are waiting for an SPHI.");
        // C-04 4.1 Option A: every analysed image/frame without an AI box needs a human decision before an operational FINAL.
        Block(c.NoBoxNotReviewed > 0, "NO_BOX_NOT_REVIEWED", $"{c.NoBoxNotReviewed} analysed image(s)/frame(s) without an AI box have no human decision yet.");
        Block(c.NoBoxUnresolved > 0, "NO_BOX_UNRESOLVED", $"{c.NoBoxUnresolved} image(s)/frame(s) without an AI box are marked UNSURE or the reviewers disagree; a definite, agreed decision is needed.");

        // C-04 4.2 (Abi, 27 Nov): technical failures and flights without evidence block an operational FINAL.
        Block(c.SourcesFailed > 0, "AI_FAILED", $"{c.SourcesFailed} image(s)/frame(s) failed technical processing; re-run them successfully before a FINAL. A failure is not a 'no detection' result.");
        Block(c.VideosExtractionFailed > 0, "FRAMES_FAILED", $"{c.VideosExtractionFailed} video(s) could not be split into frames and were not analysed.");
        Block(c.FlightsWithoutEvidence > 0, "EMPTY_FLIGHT", $"{c.FlightsWithoutEvidence} flight(s) have no uploaded evidence.");
        // C-04 4.3: MOCK output never reaches FINAL; it allows only a watermarked DRAFT for demonstration.
        Block(c.MockSources > 0, "MOCK", "AI results are SYNTHETIC MOCK output, not AI inference: only a DRAFT (demonstration only) can be generated.");

        Disclose(c.SourcesWithoutBoxes > 0, "NO_BOXES", $"{c.SourcesWithoutBoxes} analysed image(s)/frame(s) had no AI box. This does not certify the absence of mosquito risk.");
        // D34: a test/demo review threshold is always disclosed, with how many raw boxes it hides (they stay stored unchanged).
        Disclose(c.ReviewThreshold is not null, "REVIEW_THRESHOLD", $"Test/demo review threshold {c.ReviewThreshold:0.00} is active (D34; not an approved operational threshold): " +
            $"{c.BelowReviewThreshold} raw AI box(es) below it are kept unchanged but are not findings and need no review.");
        Disclose(c.NoBoxMissedRisk > 0 || c.MissedRiskRecorded > 0, "MISSED_RISK", (c.NoBoxMissedRisk, c.MissedRiskRecorded) switch
        {
            (> 0, 0) => $"{c.NoBoxMissedRisk} image(s)/frame(s) without an AI box were marked by a reviewer as showing a potential risk the AI missed; they are listed in the flight sections.",
            (0, _) => $"{c.MissedRiskRecorded} potential risk(s) the AI missed were recorded by reviewers on image(s)/frame(s) that have other AI boxes (human-marked, not AI); they are listed in the flight sections.",
            _ => $"{c.NoBoxMissedRisk} image(s)/frame(s) without an AI box were marked by a reviewer as showing a potential risk the AI missed, and {c.MissedRiskRecorded} more were recorded on image(s)/frame(s) that have other AI boxes (human-marked, not AI); all are listed in the flight sections.",
        });
        return (blockers, disclosures);
    }

    /// <summary>RPT-G08 default: reports are generated only while the mission is Active (reopen a Completed mission to regenerate).</summary>
    public static bool MissionAllowsGeneration(MissionState state) => state == MissionState.Active;
}
