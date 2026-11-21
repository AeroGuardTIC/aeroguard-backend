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
    int MockDetections, int RealDetections, int MockSources);

public record ReadinessItem(string Code, string Text);

public record ReportReadinessDto(
    string MissionCode, string MissionState, bool CanGenerate, bool CanGenerateDraft, bool CanGenerateFinal,
    IReadOnlyList<ReadinessItem> Blockers, IReadOnlyList<ReadinessItem> Disclosures, ReadinessCounts Counts);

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
/// Inspection readiness (S10 §10.3, report V1 choices of 2026-11-21). FINAL is blocked by anything not yet analysed,
/// an unreviewed or UNSURE detection, or an open dispute. A technical FAILURE is disclosed, not a blocker on its own
/// (§10.3 D35 row; "FAILED never means no detection"). V1 deviates from D35: there is no image-level review yet.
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

        Disclose(c.SourcesFailed > 0, "AI_FAILED", $"{c.SourcesFailed} image(s)/frame(s) failed technical processing. A failure is not a 'no detection' result.");
        Disclose(c.VideosExtractionFailed > 0, "FRAMES_FAILED", $"{c.VideosExtractionFailed} video(s) could not be split into frames and were not analysed.");
        Disclose(c.FlightsWithoutEvidence > 0, "EMPTY_FLIGHT", $"{c.FlightsWithoutEvidence} flight(s) have no uploaded evidence.");
        Disclose(c.SourcesWithoutBoxes > 0, "NO_BOXES", $"{c.SourcesWithoutBoxes} analysed image(s)/frame(s) had no AI box. This does not certify the absence of mosquito risk.");
        Disclose(c.MockSources > 0, "MOCK", "AI results are SYNTHETIC MOCK output, not AI inference. The report is watermarked and is not for official use.");
        disclosures.Add(new("D35_V1", "Image-level human review is not built yet: readiness checks detection-level reviews only (report V1)."));
        return (blockers, disclosures);
    }

    /// <summary>RPT-G08 default: reports are generated only while the mission is Active (reopen a Completed mission to regenerate).</summary>
    public static bool MissionAllowsGeneration(MissionState state) => state == MissionState.Active;
}
