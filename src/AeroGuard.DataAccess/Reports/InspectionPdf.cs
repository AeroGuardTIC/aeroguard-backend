using System.Globalization;
using System.Text;
using AeroGuard.Business.Reports;
using AeroGuard.Business.Review;
using AeroGuard.DataAccess.Services;
using AeroGuard.Models.Enums;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace AeroGuard.DataAccess.Reports;

internal sealed record ReportFlight(string Code, string State, int MediaCount, FlightEvidenceSet Evidence);

internal sealed record ReportSnapshot(
    string ReportCode, int VersionNo, ReportKind Kind, DateTime GeneratedAtUtc, string GeneratedByUid,
    string MissionCode, string MissionName, string Location, DateOnly MissionDate, string MissionState, string OwnerUid, string UnitCode,
    IReadOnlyList<ReadinessItem> Blockers, IReadOnlyList<ReadinessItem> Disclosures, ReadinessCounts Counts,
    IReadOnlyList<ReportFlight> Flights, bool ContainsMock);

/// <summary>
/// D09 baseline elements (S10 §10.5): mission/flight metadata, original + annotated evidence pairs rendered in the PDF,
/// confidence, human verdicts and comments, pending/summary sections. Wording: potential risk, never a confirmed site.
/// Never prints storage keys, tokens or internal ids.
/// </summary>
internal static class InspectionPdf
{
    private const string Green = "#1F6B45";
    private const string Muted = "#5F6B63";

    public static byte[] Render(ReportSnapshot s, Func<string, byte[]> readStored)
    {
        var kind = s.Kind == ReportKind.Final ? "FINAL" : "DRAFT";
        return Document.Create(doc => doc.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(32);
            page.DefaultTextStyle(t => t.FontSize(9.5f));
            page.Header().Column(h =>
            {
                h.Item().Row(r =>
                {
                    r.RelativeItem().Text(t => { t.Span("AeroGuard").Bold().FontSize(16).FontColor(Green); t.Span("  Drone · AI-assisted · Public health").FontColor(Muted); });
                    r.AutoItem().AlignRight().Text($"Inspection - {kind}").Bold().FontSize(13).FontColor(s.Kind == ReportKind.Final ? Green : "#9A6A00");
                });
                h.Item().PaddingTop(2).LineHorizontal(2).LineColor(Green);
            });
            if (s.ContainsMock || s.Kind == ReportKind.Draft)
                page.Foreground().AlignCenter().AlignMiddle().Rotate(-35)
                    .Text(s.ContainsMock ? "SYNTHETIC MOCK\nNOT AI · NOT FOR OFFICIAL USE" : "DRAFT · NOT FINAL")
                    .AlignCenter().FontSize(26).Bold().FontColor(s.ContainsMock ? "#40C62828" : "#40B07A00");
            page.Footer().Row(r =>
            {
                r.RelativeItem().Text($"{s.ReportCode} · v{s.VersionNo} · generated {Utc(s.GeneratedAtUtc)} UTC by {s.GeneratedByUid}").FontSize(7.5f).FontColor(Muted);
                r.AutoItem().Text(t => { t.Span("Page ").FontSize(7.5f); t.CurrentPageNumber().FontSize(7.5f); t.Span(" / ").FontSize(7.5f); t.TotalPages().FontSize(7.5f); });
            });
            page.Content().PaddingVertical(8).Column(col =>
            {
                col.Spacing(8);
                col.Item().Text("Mosquito breeding-risk inspection (potential risks only)").Bold().FontSize(14);
                col.Item().Table(t =>
                {
                    t.ColumnsDefinition(c => { c.ConstantColumn(120); c.RelativeColumn(); });
                    void Row(string k, string v) { t.Cell().PaddingVertical(1).Text(k).FontColor(Muted); t.Cell().PaddingVertical(1).Text(v); }
                    Row("Mission", $"{s.MissionCode} - {s.MissionName}");
                    Row("Location (named)", s.Location);
                    Row("Mission date", s.MissionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    Row("Mission state at generation", s.MissionState);
                    Row("Owner / unit", $"{s.OwnerUid} / {s.UnitCode}");
                    Row("Report", $"{s.ReportCode}, version {s.VersionNo}, Inspection {kind}");
                    Row("Included flights", string.Join(", ", s.Flights.Select(f => $"{f.Code} ({f.State})")) is { Length: > 0 } fl ? fl : "none");
                });

                col.Item().Element(Section).Text("Readiness summary").Bold().FontSize(11);
                var c = s.Counts;
                col.Item().Text($"Images/frames: {c.Sources} · analysed {c.SourcesAnalysed} · failed {c.SourcesFailed} · not analysed {c.SourcesNotAnalysed + c.SourcesInProgress} · without AI box {c.SourcesWithoutBoxes}");
                col.Item().Text($"AI findings: {c.Detections} · human-reviewed {c.DetectionsResolved} · not reviewed {c.DetectionsNotReviewed} · UNSURE {c.DetectionsUnsure} · open disputes {c.OpenDisputes} · MOCK {c.MockDetections} · REAL {c.RealDetections}");
                if (s.Blockers.Count > 0)
                    col.Item().Background("#FFF4E5").Padding(6).Column(b =>
                    {
                        b.Item().Text("Pending before a FINAL report").Bold();
                        foreach (var x in s.Blockers) b.Item().Text($"- {x.Text}");
                    });
                col.Item().Background("#EEF3EF").Padding(6).Column(d =>
                {
                    d.Item().Text("Disclosures").Bold();
                    foreach (var x in s.Disclosures) d.Item().Text($"- {x.Text}");
                });
                col.Item().Text("AI marks possible mosquito breeding-risk environments for human checking. A finding is NOT a laboratory-confirmed breeding site, " +
                                "and drone GPS is the camera position, not the location of the target. 'No AI box' is not a certification of no risk.").Italic().FontColor(Muted);

                foreach (var f in s.Flights)
                {
                    col.Item().Element(Section).Text($"Flight {f.Code} · {f.State} · {f.MediaCount} uploaded file(s)").Bold().FontSize(11);
                    var ev = f.Evidence;
                    if (ev.Sources.Count == 0)
                        col.Item().Text(ev.VideosNotReady > 0 ? "Video frames are not available yet." : "No analysable evidence.").FontColor(Muted);
                    var quiet = ev.Sources.Where(x => x.Detections.Count == 0).ToList();
                    if (quiet.Count > 0)
                        col.Item().Text($"{quiet.Count} image(s)/frame(s) without AI box: " +
                                        string.Join(", ", quiet.Take(40).Select(x => $"{Label(x)} [{x.State?.ToString() ?? "not analysed"}]")) +
                                        (quiet.Count > 40 ? $" and {quiet.Count - 40} more" : "")).FontSize(8).FontColor(Muted);
                    foreach (var src in ev.Sources.Where(x => x.Detections.Count > 0))
                        col.Item().Element(e => Evidence(e, src, readStored));
                }

                col.Item().Element(Section).Text("Provenance").Bold().FontSize(11);
                col.Item().Text("Every AI result is labelled with its origin. MOCK is synthetic output of a test engine, never AI inference, and is never presented as REAL. " +
                                "Reviews or re-analysis after this point create a new report version; this version is never edited.").FontColor(Muted);
            });
        })).GeneratePdf();
    }

    private static IContainer Section(IContainer c) => c.PaddingTop(10).BorderBottom(1).BorderColor("#C9D6CC").PaddingBottom(2);

    private static string Label(EvidenceSource s) => s.FrameId is null ? s.Name : $"{s.Name} @ {TimeSpan.FromMilliseconds(s.TimestampMs ?? 0):mm\\:ss}";

    private static void Evidence(IContainer container, EvidenceSource src, Func<string, byte[]> readStored)
    {
        var bytes = readStored(src.StorageKey);
        var image = Image.FromBinaryData(bytes); // one object for both panels: embedded once
        container.PreventPageBreak().Column(col =>
        {
            col.Spacing(4);
            col.Item().PaddingTop(6).Text(t =>
            {
                t.Span(Label(src)).Bold();
                t.Span($"  · {(src.Provenance is { } p ? p.ToString().ToUpperInvariant() : "UNKNOWN")} · model {src.ModelName ?? "none (MOCK)"}").FontColor(Muted);
            });
            col.Item().Row(r =>
            {
                r.Spacing(6);
                r.RelativeItem().Column(c => { c.Item().Text("Original (immutable)").FontSize(7.5f).FontColor(Muted); c.Item().MaxHeight(210).Image(image).FitArea(); });
                r.RelativeItem().Column(c =>
                {
                    c.Item().Text("AI boxes (derived view)").FontSize(7.5f).FontColor(Muted);
                    c.Item().MaxHeight(210).Layers(l =>
                    {
                        l.PrimaryLayer().Image(image).FitArea();
                        if (src.Width is > 0 && src.Height is > 0)
                            l.Layer().Svg(Boxes(src));
                    });
                });
            });
            col.Item().Table(t =>
            {
                t.ColumnsDefinition(c => { c.ConstantColumn(18); c.RelativeColumn(1.3f); c.ConstantColumn(44); c.RelativeColumn(1.1f); c.RelativeColumn(3); });
                t.Header(h =>
                {
                    foreach (var x in new[] { "#", "AI class", "Conf.", "Outcome", "Human reviews (reviewer · version · verdict · comment)" })
                        h.Cell().Background("#EEF3EF").Padding(2).Text(x).Bold().FontSize(8);
                });
                var n = 0;
                foreach (var d in src.Detections)
                {
                    n++;
                    t.Cell().Padding(2).Text(n.ToString(CultureInfo.InvariantCulture)).FontSize(8);
                    t.Cell().Padding(2).Text(d.ClassName).FontSize(8);
                    t.Cell().Padding(2).Text(d.Confidence.ToString("0.00", CultureInfo.InvariantCulture)).FontSize(8);
                    t.Cell().Padding(2).Text(Outcome(d)).FontSize(8).Bold();
                    t.Cell().Padding(2).Text(d.Reviews.Count == 0 ? "No review yet"
                        : string.Join("\n", d.Reviews.Select(r => $"{r.ReviewerUid} · v{r.VersionNo} · {ReviewRules.Wire(r.Verdict)} · {Utc(r.AtUtc)}" +
                                                                  (string.IsNullOrWhiteSpace(r.Comment) ? "" : $" · \"{r.Comment}\"")))).FontSize(8);
                }
            });
        });
    }

    private static string Outcome(EvidenceDetection d) => d.Dispute switch
    {
        ReviewDisputeState.Open => "DISPUTED (open)",
        ReviewDisputeState.Resolved => $"{ReviewRules.Wire(d.ResolvedVerdict!.Value)} (SPHI resolution)",
        _ => d.Effective is { } v ? ReviewRules.Wire(v) : d.Reviews.Count == 0 ? "NOT REVIEWED" : "UNSURE / pending",
    };

    /// <summary>Boxes in the stored file's own pixel grid (the same grid the AI result uses), scaled with the image.</summary>
    private static string Boxes(EvidenceSource src)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {src.Width} {src.Height}\">");
        var stroke = Math.Max(1.5, src.Width!.Value / 220.0);
        var font = Math.Max(6, src.Width!.Value / 28.0);
        var n = 0;
        foreach (var d in src.Detections)
        {
            n++;
            sb.Append(CultureInfo.InvariantCulture,
                $"<rect x=\"{d.XMin:0.#}\" y=\"{d.YMin:0.#}\" width=\"{d.XMax - d.XMin:0.#}\" height=\"{d.YMax - d.YMin:0.#}\" fill=\"none\" stroke=\"#FFD400\" stroke-width=\"{stroke:0.#}\"/>");
            sb.Append(CultureInfo.InvariantCulture,
                $"<text x=\"{d.XMin + stroke:0.#}\" y=\"{d.YMin + font:0.#}\" font-size=\"{font:0.#}\" font-family=\"Arial\" font-weight=\"bold\" fill=\"#FFD400\">{n}</text>");
        }
        return sb.Append("</svg>").ToString();
    }

    private static string Utc(DateTime t) => t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
