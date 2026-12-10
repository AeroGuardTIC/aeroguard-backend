using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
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
/// Inspection report PDF, template pdf-v2 (26 Nov 2026; Team Leader verbal approval confirmed by Thikal). Presentation only:
/// the content of v1 is kept (D09 baseline, S10 §10.5: mission/flight metadata, original + annotated evidence pairs,
/// confidence, human verdicts and comments, pending/summary sections). Wording: potential risk, never a confirmed site.
/// Never prints storage keys, tokens or internal ids. Readiness rules and wording come unchanged from ReportReadiness.
/// </summary>
/// <summary>One item of an R5 findings section: an AI box (D, numbered as in the evidence pairs) or a no-box image/frame (D null).</summary>
internal sealed record ReportItem(string Flight, EvidenceSource Src, int No, EvidenceDetection? D);

/// <summary>
/// R5 / S7 sections from the effective human verdicts (ReviewCoverage). False positives go only to the quality appendix;
/// anything without an effective verdict is Unresolved (FINAL is refused while any exists).
/// </summary>
internal sealed record ReportFindings(IReadOnlyList<ReportItem> Accepted, IReadOnlyList<ReportItem> Corrected, IReadOnlyList<ReportItem> Missed,
    IReadOnlyList<ReportItem> FalsePositives, IReadOnlyList<ReportItem> Unresolved)
{
    public int FindingCount => Accepted.Count + Corrected.Count + Missed.Count;

    public static ReportFindings From(IEnumerable<ReportFlight> flights)
    {
        List<ReportItem> acc = [], cor = [], mis = [], fp = [], unr = [];
        foreach (var f in flights)
            foreach (var src in f.Evidence.Sources)
            {
                var n = 0;
                foreach (var d in src.Detections)
                {
                    var item = new ReportItem(f.Code, src, ++n, d);
                    (d.Effective switch
                    {
                        DetectionVerdict.Correct => acc, DetectionVerdict.WrongClass => cor, DetectionVerdict.FalsePositive => fp, _ => unr,
                    }).Add(item);
                }
                if (src.Missed.Count > 0 && !src.NoBox) mis.Add(new(f.Code, src, 0, null)); // R4c: human-marked on a boxed image/frame
                if (!src.NoBox) continue;
                if (src.SourceEffective == SourceVerdict.Incorrect) mis.Add(new(f.Code, src, 0, null));
                else if (src.SourceEffective is null) unr.Add(new(f.Code, src, 0, null));
            }
        return new(acc, cor, mis, fp, unr);
    }
}

internal static class InspectionPdf
{
    public const string TemplateId = "pdf-v3";   // R5 (Abi V3, 8 Dec): findings-first order; older versions stay as stored

    private const string Ink = "#1F2A24";
    private const string Dark = "#0A2725";      // AG brand dark (G)
    private const string Teal = "#0A6F6B";      // AG brand teal (A)
    private const string Muted = "#5F6B63";
    private const string Line = "#C9D6CC";
    private const string Soft = "#EEF3EF";
    private const string DraftFg = "#8A5A00", DraftBg = "#FFF4E5", DraftRule = "#B07A00";
    private const string FinalFg = "#1F6B45", FinalBg = "#E8F3EC";
    private const string MockFg = "#B42318", MockBg = "#FDECEC";
    private const string RealFg = "#1F6B45";
    private const int ListCap = 40;             // inline list limit per list; the complete list goes to Appendix A
    private static readonly TimeSpan SriLanka = TimeSpan.FromHours(5.5);   // fixed offset: Sri Lanka has no DST
    private static readonly Regex LocalScript = new("[඀-෿஀-௿]");   // Sinhala, Tamil

    private static readonly Lazy<byte[]> Mark = new(() => Asset("ag-mark.png"));
    private static readonly Lazy<byte[]> Watermark = new(() => Asset("ag-watermark.png"));

    public static byte[] Render(ReportSnapshot s, Func<string, byte[]> readStored) => Build(s, readStored).GeneratePdf();

    /// <summary>
    /// D33 (Abi, 26 Nov): the AI class "Breeding Place" is printed as "Potential Breeding Place" (AI findings are potential risks only).
    /// Display only: the stored class name and ID stay as the model returned them. Same rule as the frontend's classLabel.
    /// </summary>
    internal static string ClassLabel(string name) =>
        string.Equals(name.Trim(), "Breeding Place", StringComparison.OrdinalIgnoreCase) ? "Potential Breeding Place" : name;

    /// <summary>The document itself (tests render it to PDF and to page images).</summary>
    public static IDocument Build(ReportSnapshot s, Func<string, byte[]> readStored)
    {
        var kind = s.Kind == ReportKind.Final ? "FINAL" : "DRAFT";    // the ONE status value for header, footer and body
        var (statusFg, statusBg, statusRule) = s.Kind == ReportKind.Final ? (FinalFg, FinalBg, Teal) : (DraftFg, DraftBg, DraftRule);
        var mark = Image.FromBinaryData(Mark.Value);
        var watermark = Image.FromBinaryData(Watermark.Value);
        var found = ReportFindings.From(s.Flights);

        return Document.Create(doc => doc.Page(page =>
        {
            var appendix = new List<(string Title, List<string> Items)>();   // per composition (a document may be composed more than once)
            page.Size(PageSizes.A4);
            page.Margin(32);
            page.DefaultTextStyle(t => t.FontSize(9.5f).FontColor(Ink));

            // Behind all content: the AG monogram (pre-faded to ~6.5% in the asset).
            page.Background().AlignCenter().AlignMiddle().Width(300).Image(watermark).FitWidth();
            // C-04 4.3: MOCK output gets an unmistakable diagonal watermark OVER the content, translucent so the content stays
            // readable; in the background, opaque panels hid it on the cover page (29 Nov visual check).
            if (s.ContainsMock)
                page.Foreground().AlignCenter().AlignMiddle().Rotate(-35)
                    .Text("DRAFT / DEMONSTRATION ONLY\nSYNTHETIC MOCK · NOT AI").AlignCenter().FontSize(26).Bold().FontColor("#40C62828");

            page.Header().Column(h =>
            {
                h.Item().Row(r =>
                {
                    r.ConstantItem(48).AlignMiddle().Image(mark).FitWidth();
                    r.ConstantItem(8);
                    r.RelativeItem().AlignMiddle().Column(c =>
                    {
                        c.Item().Text("AeroGuard").Bold().FontSize(15).FontColor(Dark);
                        c.Item().Text("Drone · AI-assisted · Public health").FontSize(8).FontColor(Muted);
                    });
                    r.AutoItem().AlignMiddle().Column(c =>
                    {
                        c.Item().AlignRight().Text("INSPECTION REPORT").Bold().FontSize(8).FontColor(Muted);
                        c.Item().PaddingTop(2).AlignRight().Row(rr =>
                        {
                            rr.AutoItem().Background(statusBg).Border(1).BorderColor(statusFg).PaddingVertical(1.5f).PaddingHorizontal(7)
                                .Text(kind).Bold().FontSize(9).FontColor(statusFg);
                            rr.AutoItem().PaddingLeft(6).AlignMiddle().Text($"{s.ReportCode} · v{s.VersionNo}").FontSize(8.5f).FontColor(Dark);
                        });
                    });
                });
                h.Item().PaddingTop(4).LineHorizontal(2).LineColor(statusRule);
                if (s.ContainsMock)
                    h.Item().PaddingTop(3).Background(MockFg).PaddingVertical(2.5f).PaddingHorizontal(6)
                        .Text("SYNTHETIC MOCK OUTPUT · NOT AI · NOT FOR OFFICIAL USE").Bold().FontSize(8.5f).FontColor(Colors.White);
            });

            page.Footer().Column(f =>
            {
                f.Item().LineHorizontal(0.5f).LineColor(Line);
                f.Item().PaddingTop(3).Row(r =>
                {
                    r.RelativeItem(4).Text(t =>
                    {
                        t.Span($"AeroGuard · {s.ReportCode} · v{s.VersionNo} · ").FontSize(7).FontColor(Muted);
                        t.Span(kind).FontSize(7).Bold().FontColor(statusFg);
                        if (s.ContainsMock) t.Span(" · MOCK").FontSize(7).Bold().FontColor(MockFg);
                    });
                    r.RelativeItem(6).AlignCenter().Text($"Generated {ShortStamp(s.GeneratedAtUtc)} by {s.GeneratedByUid}").FontSize(7).FontColor(Muted);
                    r.RelativeItem(2).AlignRight().Text(t =>
                    {
                        t.Span("Page ").FontSize(7).FontColor(Muted); t.CurrentPageNumber().FontSize(7).FontColor(Muted);
                        t.Span(" of ").FontSize(7).FontColor(Muted); t.TotalPages().FontSize(7).FontColor(Muted);
                    });
                });
            });

            page.Content().PaddingVertical(8).Column(col =>
            {
                col.Spacing(8);
                col.Item().Text("Mosquito breeding-risk inspection (potential risks only)").Bold().FontSize(15).FontColor(Dark);
                col.Item().Table(t =>
                {
                    t.ColumnsDefinition(c => { c.ConstantColumn(130); c.RelativeColumn(); });
                    void Row(string k, string v) { t.Cell().PaddingVertical(1.5f).Text(k).FontColor(Muted); t.Cell().PaddingVertical(1.5f).Text(v); }
                    Row("Mission", $"{s.MissionCode} - {s.MissionName}");
                    Row("Location (named)", s.Location);
                    Row("Mission date", s.MissionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    Row("Mission state at generation", s.MissionState);
                    Row("Owner / unit", $"{s.OwnerUid} / {s.UnitCode}");
                    Row("Report", $"{s.ReportCode}, version {s.VersionNo}, Inspection {kind}");
                    // C-04 4.4: only an SPHI of the unit who does not own the mission can generate a FINAL, so its generator is the signatory.
                    if (s.Kind == ReportKind.Final)
                        Row("SPHI sign-off", $"{Stamp(s.GeneratedAtUtc)} by {s.GeneratedByUid} (supervisory approval; not the mission owner)");
                    else
                        Row("Generated", $"{Stamp(s.GeneratedAtUtc)} by {s.GeneratedByUid}");
                    Row("Included flights", string.Join(", ", s.Flights.Select(f => $"{f.Code} ({f.State})")) is { Length: > 0 } fl ? fl : "none");
                });

                var cnt = s.Counts;
                var sources = s.Flights.SelectMany(f => f.Evidence.Sources).ToList();
                col.Item().Row(r =>
                {
                    r.Spacing(6);
                    Card(r.RelativeItem(), "FLIGHTS", $"{cnt.Flights}", $"{cnt.FlightsWithoutEvidence} without evidence");
                    Card(r.RelativeItem(), "EVIDENCE", $"{s.Flights.Sum(f => f.MediaCount)} file(s)",
                        $"{sources.Count(x => x.FrameId is null)} image(s) · {sources.Count(x => x.FrameId is not null)} frame(s)");
                    Card(r.RelativeItem(), "ANALYSIS", $"{cnt.SourcesAnalysed} / {cnt.Sources}", $"{cnt.SourcesFailed} failed · {cnt.SourcesNotAnalysed + cnt.SourcesInProgress} pending");
                    // S7: AI boxes are not findings; only human-verified items are counted as findings (false positives never are).
                    Card(r.RelativeItem(), "AI BOXES", $"{cnt.Detections}", $"REAL {cnt.RealDetections} · MOCK {cnt.MockDetections}");
                    Card(r.RelativeItem(), "FINDINGS", $"{found.FindingCount}", "human-verified only");
                    Card(r.RelativeItem(), "HUMAN REVIEW", $"{cnt.DetectionsResolved} / {cnt.Detections}", $"{cnt.OpenDisputes} open dispute(s) · {cnt.DetectionsUnsure} UNSURE");
                });

                if (s.Blockers.Count > 0)
                    col.Item().Background(DraftBg).BorderLeft(3).BorderColor(DraftRule).Padding(7).Column(b =>
                    {
                        b.Spacing(2);
                        b.Item().Text("Pending before a FINAL report").Bold().FontColor(DraftFg);
                        foreach (var g in s.Blockers.GroupBy(x => BlockerGroup(x.Code)).OrderBy(g => g.Key.Order))
                            b.Item().Row(r =>
                            {
                                r.ConstantItem(62).Text(g.Key.Name).Bold().FontSize(8.5f).FontColor(DraftFg);
                                r.RelativeItem().Column(i => { foreach (var x in g) i.Item().Text($"- {x.Text}"); });
                            });
                    });
                else
                    col.Item().Background(FinalBg).BorderLeft(3).BorderColor(FinalFg).Padding(7)
                        .Text("No pending conditions under the V1 readiness rules at the time of generation.").Bold().FontColor(FinalFg);   // Abi, T0-E 2c wording

                col.Item().Element(Section).Text("Detailed readiness counts").Bold().FontSize(11).FontColor(Dark);
                col.Item().Table(t =>
                {
                    t.ColumnsDefinition(x => { x.RelativeColumn(3); x.RelativeColumn(1); x.ConstantColumn(14); x.RelativeColumn(3); x.RelativeColumn(1); });
                    (string, int)[] left =
                    [
                        ("Flights", cnt.Flights), ("Flights without uploaded evidence", cnt.FlightsWithoutEvidence), ("Images/frames", cnt.Sources),
                        ("Analysed", cnt.SourcesAnalysed), ("Failed technical processing", cnt.SourcesFailed), ("Analysis in progress", cnt.SourcesInProgress),
                        ("Not analysed", cnt.SourcesNotAnalysed), ("Analysed without AI box", cnt.SourcesWithoutBoxes), ("Images/frames with MOCK results", cnt.MockSources),
                        ("No AI box: no human decision yet", cnt.NoBoxNotReviewed), ("No AI box: UNSURE or reviewers disagree", cnt.NoBoxUnresolved), // C-04 4.1
                    ];
                    (string, int)[] right =
                    [
                        ("Videos still being split into frames", cnt.VideosExtracting), ("Videos that could not be split", cnt.VideosExtractionFailed),
                        ("AI boxes (not findings)", cnt.Detections), ("Human-reviewed (definite verdict)", cnt.DetectionsResolved), ("Not reviewed", cnt.DetectionsNotReviewed),
                        ("UNSURE", cnt.DetectionsUnsure), ("Open disputes", cnt.OpenDisputes), ("MOCK AI boxes", cnt.MockDetections), ("REAL AI boxes", cnt.RealDetections),
                        ("No AI box: decided by a human", cnt.SourcesWithoutBoxes - cnt.NoBoxNotReviewed - cnt.NoBoxUnresolved), ("No AI box: potential risk missed by AI", cnt.NoBoxMissedRisk),
                        ("With AI boxes: missed risk recorded by a human", cnt.MissedRiskRecorded), // R4c
                    ];
                    for (var i = 0; i < Math.Max(left.Length, right.Length); i++)
                    {
                        var bg = i % 2 == 0 ? Soft : "#FFFFFF";
                        void Pair((string, int)[] side)
                        {
                            if (i >= side.Length) { t.Cell(); t.Cell(); return; }
                            t.Cell().Background(bg).PaddingVertical(1.5f).PaddingLeft(4).Text(side[i].Item1).FontSize(8.5f).FontColor(Muted);
                            t.Cell().Background(bg).PaddingVertical(1.5f).PaddingRight(4).AlignRight().Text($"{side[i].Item2}").FontSize(8.5f).Bold();
                        }
                        Pair(left);
                        t.Cell();
                        Pair(right);
                    }
                });

                col.Item().Background(Soft).Padding(7).Column(d =>
                {
                    d.Spacing(2);
                    d.Item().Text("Disclosures").Bold().FontColor(Dark);
                    foreach (var x in s.Disclosures) d.Item().Text($"- {x.Text}");
                });
                if (UsesLocalScript(s))
                    col.Item().Background(DraftBg).Padding(7).Text("Some text in this report uses Sinhala or Tamil script, which this report version cannot display; those characters may appear blank or as placeholder boxes. See the mission in AeroGuard for the original text.").FontColor(DraftFg);
                col.Item().Text("AI marks possible mosquito breeding-risk environments for human checking. A finding is NOT a laboratory-confirmed breeding site, " +
                                "and drone GPS is the camera position, not the location of the target. 'No AI box' is not a certification of no risk. " +
                                "Actual flight coverage is not recorded (no GPS evidence of the target).").Italic().FontColor(Muted);

                // R5 / S7 main body: human-verified findings first. False positives never appear here. Empty sections share one line.
                var empty = new List<string>();
                FindingTable(col, "Human-accepted findings", "AI boxes whose effective human verdict is Correct (reviewers agree, or an SPHI resolved a dispute).",
                    found.Accepted, x => x.D!.Dispute == ReviewDisputeState.Resolved ? "Correct (SPHI resolution)" : $"Correct ({x.D.Reviews.Count} reviewer(s))", empty);
                FindingTable(col, "Corrected-class findings", "Reviewers confirmed a potential risk but not the AI class. The corrected class is the structured class the reviewers (or a resolving SPHI) chose; older reviews without one show 'not recorded'.",
                    found.Corrected, x => "Wrong class, corrected to " + CorrectedClass(x.D!) + Notes(x.D!.Reviews.Where(r => r.Verdict == DetectionVerdict.WrongClass).Select(r => r.Comment)), empty);
                FindingTable(col, "Human-verified missed-by-AI risks", "Images/frames without an AI box where the reviewers agree that a potential risk is visible, and potential risks a reviewer recorded on images/frames that have other AI boxes. Human-marked, not AI.",
                    found.Missed, x => x.Src.NoBox
                        ? "Missed by AI" + Notes(x.Src.Decisions.Where(r => r.Verdict == SourceVerdict.Incorrect).Select(r => r.Comment))
                        : $"Missed by AI, recorded by a reviewer ({x.Src.Missed.Count}; human-marked, not AI)" + Notes(x.Src.Missed.Select(MissedNote)), empty);
                if (s.Kind != ReportKind.Final)   // FINAL is refused while any item is unresolved (ReportReadiness), so this list can only exist in a DRAFT
                    FindingTable(col, "Unresolved (DRAFT only; cannot reach FINAL)", "Not reviewed, UNSURE, disputed, or reviewers disagree. These are not findings yet.",
                        found.Unresolved, x => x.D is { } d ? Outcome(d) : x.Src.Decisions.Count == 0 ? "No decision yet (no AI box)" : "UNSURE or reviewers disagree (no AI box)", empty);

                if (found.FalsePositives.Count == 0) empty.Add("Quality appendix (AI false positives, not findings)");
                if (empty.Count > 0 && sources.Count > 0)   // nothing analysed yet: the readiness block already says so
                    col.Item().Text(t => { t.Span("No items in: ").Bold().FontColor(Dark); t.Span(string.Join("; ", empty) + ".").FontColor(Muted); });

                var sectionHeading = sources.Count > 0;
                foreach (var f in s.Flights)
                {
                    var ev = f.Evidence;
                    var withHeading = sectionHeading;
                    sectionHeading = false;
                    // UI-27: the section heading (first flight only), the flight heading and its summary line stay on one page;
                    // the flight's lists and evidence after them paginate normally.
                    col.Item().PreventPageBreak().Column(k =>
                    {
                        if (withHeading)
                            k.Item().Element(Section).Text("Evidence and review summary by flight").Bold().FontSize(11).FontColor(Dark);
                        k.Item().PaddingTop(6).Background(Soft).BorderLeft(3).BorderColor(Teal).PaddingVertical(4).PaddingHorizontal(6)
                            .Text($"Flight {f.Code} · {f.State} · {f.MediaCount} uploaded file(s)").Bold().FontSize(11).FontColor(Dark);
                        if (ev.Sources.Count == 0)
                            k.Item().Text(ev.VideosNotReady > 0 ? "Video frames are not available yet." : "No analysable evidence.").FontColor(Muted);
                        else
                        {
                            var analysed = ev.Sources.Count(x => x.State == AnalysisAttemptState.Completed);
                            k.Item().Text($"Images/frames {ev.Sources.Count} · analysed {analysed} · failed {ev.Sources.Count(Failed)} · in progress {ev.Sources.Count(Running)} · " +
                                          $"not analysed {ev.Sources.Count(x => x.State is null)} · with AI box {ev.Sources.Count(x => x.Detections.Count > 0)} · " +
                                          $"analysed without AI box {ev.Sources.Count(NoBox)}").FontSize(8.5f).FontColor(Muted);
                        }
                    });
                    var stillSplitting = ev.VideosNotReady - ev.VideosExtractionFailed;
                    if (ev.Sources.Count > 0 && stillSplitting > 0)
                        col.Item().Text($"{stillSplitting} video(s) are still being split into frames.").FontSize(8.5f).FontColor(Muted);
                    if (ev.VideosExtractionFailed > 0)
                        col.Item().Text($"{ev.VideosExtractionFailed} video(s) could not be split into frames and were not analysed.").FontSize(8.5f).FontColor(Muted);

                    // C-04 4.1: every reviewer report of a potential risk on a no-box image/frame stays printed in full (agreed ones are also in the main body).
                    var missed = ev.Sources.Where(x => x.NoBox && x.Decisions.Any(r => r.Verdict == SourceVerdict.Incorrect)).ToList();
                    if (missed.Count > 0)
                    {
                        col.Item().PaddingTop(4).Text($"Potential risk reported by a reviewer on an image/frame without an AI box ({missed.Count})").Bold().FontSize(9).FontColor(Dark);
                        foreach (var x in missed)
                            foreach (var r in x.Decisions.Where(r => r.Verdict == SourceVerdict.Incorrect))
                                col.Item().Text($"- {Label(x)} · reviewer {r.ReviewerUid} (v{r.VersionNo}): {r.Comment}"
                                                + (x.SourceEffective is null ? " · reviewers disagree (unresolved)" : "")).FontSize(8.5f);
                    }
                    // R4c (D12): each active missed-risk record on an image/frame that HAS AI boxes, printed in full.
                    var boxedMissed = ev.Sources.Where(x => !x.NoBox && x.Missed.Count > 0).ToList();
                    if (boxedMissed.Count > 0)
                    {
                        col.Item().PaddingTop(4).Text($"Potential risk the AI missed, recorded by a reviewer on an image/frame with AI boxes ({boxedMissed.Sum(x => x.Missed.Count)}; human-marked, not AI)").Bold().FontSize(9).FontColor(Dark);
                        foreach (var x in boxedMissed)
                            foreach (var r in x.Missed)
                                col.Item().Text($"- {Label(x)} · SHA-256 {x.FileSha256?[..12]}… · reviewer {r.ReviewerUid} · {Utc(r.AtUtc)} UTC · {MissedNote(r)}"
                                                + (r.XMin is { } bx ? $" · human box {bx:0}, {r.YMin:0} - {r.XMax:0}, {r.YMax:0} px (dashed in the evidence view)" : "")).FontSize(8.5f);
                    }
                    SourceList(col, appendix, f.Code, "Analysed, no AI box", ev.Sources.Where(NoBox).ToList(),
                        "An analysed image/frame without an AI box does not certify the absence of mosquito risk.");
                    SourceList(col, appendix, f.Code, "Failed technical processing", ev.Sources.Where(Failed).ToList(),
                        "A failure is not a 'no detection' result.");
                    SourceList(col, appendix, f.Code, "Not analysed yet", ev.Sources.Where(x => x.State is null || Running(x)).ToList(), null);

                    foreach (var src in ev.Sources.Where(x => x.Detections.Count > 0))
                        Evidence(col, f.Code, src, readStored);
                }

                var appendixEmpty = new List<string>();
                FindingTable(col, "Quality appendix: AI false positives rejected by reviewers (not findings)", "Kept for model-quality review only. These are NOT findings and are not counted as findings anywhere in this report.",
                    found.FalsePositives, x => "False positive" + Notes(x.D!.Reviews.Where(r => r.Verdict == DetectionVerdict.FalsePositive).Select(r => r.Comment)), appendixEmpty);


                col.Item().Element(Section).Text("Provenance").Bold().FontSize(11).FontColor(Dark);
                col.Item().Text("Every AI result is labelled with its origin. MOCK is synthetic output of a test engine, never AI inference, and is never presented as REAL. " +
                                "Reviews or re-analysis after this point create a new report version; this version is never edited.").FontColor(Muted);
                var models = sources.Where(x => x.Provenance is not null)
                    .Select(x => $"{Origin(x.Provenance)} · {Model(x)}" + (x.ClassMapSha256 is { Length: 64 } m ? $" · class map SHA-256 {m}" : ""))
                    .Distinct().Order(StringComparer.Ordinal).ToList();
                if (models.Count > 0)
                    col.Item().Text("Models in this report: " + string.Join("; ", models)).FontSize(8.5f).FontColor(Muted);

                var files = sources.Where(x => x.FileSha256 is not null).Select(x => $"{Label(x)}: {x.FileSha256}").Distinct().ToList();
                if (files.Count > 0)
                {
                    col.Item().PaddingTop(4).Text($"Evidence file SHA-256 ({files.Count}; image or extracted frame as stored)").Bold().FontSize(9);
                    foreach (var x in files) col.Item().Text(x).FontSize(7f).FontColor(Muted);
                }

                if (appendix.Count > 0)
                {
                    col.Item().PageBreak();
                    col.Item().Element(Section).Text("Appendix A · complete lists").Bold().FontSize(11).FontColor(Dark);
                    col.Item().Text($"Lists longer than {ListCap} items are shortened in the flight sections; they appear here in full.").FontSize(8.5f).FontColor(Muted);
                    foreach (var (title, items) in appendix)
                    {
                        col.Item().PaddingTop(4).Text($"{title} ({items.Count})").Bold().FontSize(9);
                        col.Item().Text(string.Join(" · ", items)).FontSize(7.5f);
                    }
                }
            });
        }))
        .WithMetadata(new DocumentMetadata
        {
            Title = $"AeroGuard inspection report {s.ReportCode} ({kind})",
            Author = "AeroGuard",
            Subject = "Mosquito breeding-risk inspection (potential risks only)",
            Creator = $"AeroGuard {TemplateId}",
            CreationDate = new DateTimeOffset(DateTime.SpecifyKind(s.GeneratedAtUtc, DateTimeKind.Utc)),
            ModifiedDate = new DateTimeOffset(DateTime.SpecifyKind(s.GeneratedAtUtc, DateTimeKind.Utc)),
        })
        .WithSettings(new DocumentSettings { ImageRasterDpi = 300, ImageCompressionQuality = ImageCompressionQuality.High });
    }

    private static void Card(IContainer c, string label, string value, string note) =>
        c.Border(1).BorderColor(Line).Background(Colors.White).PaddingVertical(5).PaddingHorizontal(6).Column(x =>
        {
            x.Item().Text(label).Bold().FontSize(7).FontColor(Muted);
            x.Item().Text(value).Bold().FontSize(14).FontColor(Dark);
            x.Item().Text(note).FontSize(7).FontColor(Muted);
        });

    /// <summary>Visual grouping of the existing blocker codes; the blocker texts are printed unchanged.</summary>
    private static (int Order, string Name) BlockerGroup(string code) => code switch
    {
        "NO_EVIDENCE" or "FRAMES_PENDING" => (1, "Evidence"),
        "NOT_ANALYSED" or "ANALYSIS_RUNNING" => (2, "Analysis"),
        "NOT_REVIEWED" or "UNSURE" or "OPEN_DISPUTE" or "NO_BOX_NOT_REVIEWED" or "NO_BOX_UNRESOLVED" => (3, "Review"),
        _ => (4, "Other"),
    };

    private static bool NoBox(EvidenceSource x) => x.State == AnalysisAttemptState.Completed && x.Detections.Count == 0;
    private static bool Failed(EvidenceSource x) => x.State is AnalysisAttemptState.Failed or AnalysisAttemptState.Blocked;
    private static bool Running(EvidenceSource x) => x.State is AnalysisAttemptState.Queued or AnalysisAttemptState.Processing;

    private static void SourceList(ColumnDescriptor col, List<(string, List<string>)> appendix, string flight, string title, List<EvidenceSource> items, string? note)
    {
        if (items.Count == 0)
            return;
        var labels = items.Select(x => $"{Label(x)} [{StateText(x.State)}]").ToList();
        var shown = string.Join(", ", labels.Take(ListCap));
        if (labels.Count > ListCap)
        {
            shown += $" … and {labels.Count - ListCap} more (complete list in Appendix A)";
            appendix.Add(($"Flight {flight} · {title}", labels));
        }
        col.Item().Text(t =>
        {
            t.Span($"{title} ({items.Count}): ").Bold().FontSize(8.5f);
            t.Span(shown).FontSize(8).FontColor(Muted);
            if (note is not null) t.Span($"  {note}").FontSize(8).Italic().FontColor(Muted);
        });
    }

    private static string StateText(AnalysisAttemptState? s) => s switch
    {
        null => "not analysed",
        AnalysisAttemptState.Queued or AnalysisAttemptState.Processing => "analysis in progress",
        _ => s.Value.ToString(),
    };

    private static IContainer Section(IContainer c) => c.PaddingTop(8).BorderBottom(1).BorderColor(Line).PaddingBottom(2);

    private static string Label(EvidenceSource s) => s.FrameId is null ? s.Name : $"{s.Name} @ {TimeSpan.FromMilliseconds(s.TimestampMs ?? 0):mm\\:ss}";

    /// <summary>Model name and version as recorded. Only MOCK may say "none (MOCK)"; a REAL result without a name says so plainly.</summary>
    private static string Model(EvidenceSource x) =>
        (x.ModelName ?? (x.Provenance == InferenceProvenance.Mock ? "none (MOCK)" : "not recorded")) +
        (x.ModelVersion is { Length: > 0 } v ? $" · version {v}" : "") +
        (x.CheckpointSha256 is { Length: 64 } c ? $" · checkpoint SHA-256 {c[..8]}…{c[^4..]}" : "");

    private static string Origin(InferenceProvenance? p) => p switch { InferenceProvenance.Real => "REAL", InferenceProvenance.Mock => "MOCK", _ => "UNKNOWN" };

    private static void Evidence(ColumnDescriptor col, string flight, EvidenceSource src, Func<string, byte[]> readStored)
    {
        var image = Image.FromBinaryData(readStored(src.StorageKey)); // one object for both panels: embedded once
        var origin = Origin(src.Provenance);
        var (badgeFg, badgeBg) = src.Provenance switch { InferenceProvenance.Real => (RealFg, FinalBg), InferenceProvenance.Mock => (MockFg, MockBg), _ => (Muted, Soft) };

        // Caption + image pair stay together; the detection table may continue on the next page with its header repeated.
        // The pair gets a FIXED height from the image's aspect ratio (max 200 pt): with only a maximum, a nearly full page
        // shrank the images instead of moving them to the next page (first test run).
        const float pairWidth = (531f - 8f) / 2f;
        var pairHeight = src.Width is > 0 && src.Height is > 0 ? Math.Min(200f, pairWidth * src.Height.Value / src.Width.Value) : 200f;
        col.Item().PaddingTop(6).PreventPageBreak().Column(c =>
        {
            c.Spacing(3);
            c.Item().Row(r =>
            {
                r.RelativeItem(3).Text($"{Label(src)} · flight {flight}").Bold();
                r.AutoItem().PaddingLeft(6).Background(badgeBg).Border(0.75f).BorderColor(badgeFg).PaddingHorizontal(4).Text(origin).Bold().FontSize(7.5f).FontColor(badgeFg);
                r.RelativeItem().PaddingLeft(6).Text($"model {Model(src)}").FontSize(8.5f).FontColor(Muted);
            });
            c.Item().Row(r =>
            {
                r.Spacing(8);
                r.RelativeItem().Column(p => { p.Item().Text("Original (immutable)").FontSize(7.5f).FontColor(Muted); p.Item().Height(pairHeight).Image(image).FitArea(); });
                r.RelativeItem().Column(p =>
                {
                    p.Item().Text("AI boxes (derived view)").FontSize(7.5f).FontColor(Muted);
                    p.Item().Height(pairHeight).Layers(l =>
                    {
                        l.PrimaryLayer().Image(image).FitArea();
                        if (src.Width is > 0 && src.Height is > 0)
                            l.Layer().Svg(Boxes(src));
                    });
                });
            });
        });
        col.Item().Table(t =>
        {
            t.ColumnsDefinition(c => { c.ConstantColumn(18); c.RelativeColumn(1.3f); c.ConstantColumn(34); c.ConstantColumn(36); c.RelativeColumn(1.2f); c.RelativeColumn(3.2f); });
            t.Header(h =>
            {
                foreach (var x in new[] { "#", "AI class", "Conf.", "Origin", "Outcome", "Each reviewer's latest verdict (reviewer · version · verdict · time UTC · comment)" })
                    h.Cell().Background(Soft).Padding(2).Text(x).Bold().FontSize(7.5f);
            });
            var n = 0;
            foreach (var d in src.Detections)
            {
                n++;
                var dOrigin = Origin(d.Provenance);
                t.Cell().BorderBottom(0.5f).BorderColor(Line).Padding(2).Text(n.ToString(CultureInfo.InvariantCulture)).FontSize(8);
                t.Cell().BorderBottom(0.5f).BorderColor(Line).Padding(2).Text(ClassLabel(d.ClassName)).FontSize(8);
                t.Cell().BorderBottom(0.5f).BorderColor(Line).Padding(2).Text(d.Confidence.ToString("0.00", CultureInfo.InvariantCulture)).FontSize(8);
                t.Cell().BorderBottom(0.5f).BorderColor(Line).Padding(2).Text(dOrigin).FontSize(7.5f).Bold().FontColor(d.Provenance == InferenceProvenance.Mock ? MockFg : RealFg);
                t.Cell().BorderBottom(0.5f).BorderColor(Line).Padding(2).Text(Outcome(d)).FontSize(8).Bold();
                t.Cell().BorderBottom(0.5f).BorderColor(Line).Padding(2).Text(d.Reviews.Count == 0 ? "No review yet"
                    : string.Join("\n", d.Reviews.Select(r => $"{r.ReviewerUid} · v{r.VersionNo} · {ReviewRules.Wire(r.Verdict)} · {Utc(r.AtUtc)}" +
                                                              (string.IsNullOrWhiteSpace(r.Comment) ? "" : $" · \"{r.Comment}\"")))).FontSize(8);
            }
        });
    }

    /// <summary>R5 table: one row per item of a findings section (flight, image/frame, box number as in the evidence pairs).</summary>
    private static void FindingTable(ColumnDescriptor col, string title, string note, IReadOnlyList<ReportItem> items, Func<ReportItem, string> outcome, List<string>? empty = null)
    {
        if (items.Count == 0) { empty?.Add(title); return; }
        // Reserve space for the heading, note, header and first row before breaking a long table over later pages.
        col.Item().EnsureSpace(105).Column(section =>
        {
            section.Spacing(3);
            section.Item().Element(Section).Text($"{title} ({items.Count})").Bold().FontSize(11).FontColor(Dark);
            section.Item().Text(note).FontSize(8.5f).FontColor(Muted);
            section.Item().Table(t =>
            {
                t.ColumnsDefinition(c => { c.RelativeColumn(1.1f); c.RelativeColumn(1.6f); c.ConstantColumn(22); c.RelativeColumn(1.2f); c.ConstantColumn(30); c.ConstantColumn(34); c.RelativeColumn(2.6f); });
                t.Header(h => { foreach (var x in new[] { "Flight", "Image/frame", "Box", "AI class", "Conf.", "Origin", "Human outcome" }) h.Cell().Background(Soft).Padding(2).Text(x).Bold().FontSize(7.5f); });
                foreach (var x in items)
                {
                    void Cell(string v) => t.Cell().BorderBottom(0.5f).BorderColor(Line).Padding(2).Text(v).FontSize(8);
                    Cell(x.Flight); Cell(Label(x.Src)); Cell(x.D is null ? "-" : $"{x.No}");
                    Cell(x.D is null ? "(no AI box)" : ClassLabel(x.D.ClassName));
                    Cell(x.D is null ? "-" : x.D.Confidence.ToString("0.00", CultureInfo.InvariantCulture));
                    Cell(Origin(x.D?.Provenance ?? x.Src.Provenance)); Cell(outcome(x));
                }
            });
        });
    }

    /// <summary>R4b: the SPHI's resolved class wins; otherwise the reviewers' structured classes (never inferred from comments, I-7.7).</summary>
    internal static string CorrectedClass(EvidenceDetection d) =>
        d.ResolvedCorrectedClassName is { } resolved ? $"{resolved} (SPHI resolution)"
        : string.Join(" / ", d.Reviews.Where(r => r.Verdict == DetectionVerdict.WrongClass).Select(r => r.CorrectedClassName ?? "not recorded").Distinct());

    private static string MissedNote(EvidenceMissedRisk r) => (r.RiskClass is { } c ? $"{(c == MissedRiskRules.Other ? "other" : c)}: " : "") + r.Comment;

    private static string Notes(IEnumerable<string?> comments) =>
        string.Join("; ", comments.Where(c => !string.IsNullOrWhiteSpace(c))) is { Length: > 0 } n ? $": {n}" : "";

    private static string Outcome(EvidenceDetection d) => d.Effective == DetectionVerdict.FalsePositive ? $"{OutcomeRaw(d)} (not a finding)" : OutcomeRaw(d);

    private static string OutcomeRaw(EvidenceDetection d) => d.Dispute switch
    {
        ReviewDisputeState.Open => "DISPUTED (open)",
        ReviewDisputeState.Resolved => $"{ReviewRules.Wire(d.ResolvedVerdict!.Value)} (SPHI resolution)",
        _ => d.Effective is { } v ? ReviewRules.Wire(v) : d.Reviews.Count == 0 ? "NOT REVIEWED" : "UNSURE / pending",
    };

    /// <summary>
    /// Boxes in the stored file's own pixel grid (the same grid the AI result uses), scaled with the image. Each box number sits
    /// on a dark label (white text) so it stays readable on any image. MOCK evidence carries a warning strip inside the view.
    /// </summary>
    internal static string Boxes(EvidenceSource src)
    {
        var w = src.Width!.Value; var h = src.Height!.Value;
        var unit = Math.Max(w, h);
        var stroke = unit / 220.0;
        var font = unit / 45.0;
        var chipH = font * 1.35;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {w} {h}\">");
        var n = 0;
        foreach (var d in src.Detections)
        {
            n++;
            sb.Append(CultureInfo.InvariantCulture,
                $"<rect x=\"{d.XMin:0.#}\" y=\"{d.YMin:0.#}\" width=\"{d.XMax - d.XMin:0.#}\" height=\"{d.YMax - d.YMin:0.#}\" fill=\"none\" stroke=\"#FFD400\" stroke-width=\"{stroke:0.##}\"/>");
        }
        n = 0;
        foreach (var d in src.Detections)
        {
            n++;
            var label = n.ToString(CultureInfo.InvariantCulture);
            var chipW = font * (0.62 * label.Length + 0.7);
            var y = d.YMin >= chipH ? d.YMin - chipH : d.YMin;
            sb.Append(CultureInfo.InvariantCulture,
                $"<rect x=\"{d.XMin:0.#}\" y=\"{y:0.#}\" width=\"{chipW:0.#}\" height=\"{chipH:0.#}\" fill=\"#0A2725\" fill-opacity=\"0.88\"/>");
            sb.Append(CultureInfo.InvariantCulture,
                $"<text x=\"{d.XMin + font * 0.35:0.#}\" y=\"{y + font * 1.05:0.#}\" font-size=\"{font:0.#}\" font-family=\"Lato\" font-weight=\"bold\" fill=\"#FFFFFF\">{label}</text>");
        }
        // R4c: human-marked missed-risk boxes are dashed and labelled, so they are never read as AI output.
        foreach (var m in src.Missed.Where(m => m.XMin is not null))
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"<rect x=\"{m.XMin:0.#}\" y=\"{m.YMin:0.#}\" width=\"{m.XMax - m.XMin:0.#}\" height=\"{m.YMax - m.YMin:0.#}\" fill=\"none\" stroke=\"#00B3FF\" stroke-width=\"{stroke:0.##}\" stroke-dasharray=\"{stroke * 4:0.##} {stroke * 3:0.##}\"/>");
            sb.Append(CultureInfo.InvariantCulture,
                $"<text x=\"{m.XMin + font * 0.2:0.#}\" y=\"{m.YMax - font * 0.3:0.#}\" font-size=\"{font * 0.8:0.#}\" font-family=\"Lato\" font-weight=\"bold\" fill=\"#00B3FF\">HUMAN - NOT AI</text>");
        }
        if (src.Provenance == InferenceProvenance.Mock)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<rect x=\"0\" y=\"{h - font * 1.7:0.#}\" width=\"{w}\" height=\"{font * 1.7:0.#}\" fill=\"#B42318\" fill-opacity=\"0.88\"/>");
            sb.Append(CultureInfo.InvariantCulture,
                // ASCII only: a non-ASCII character made the whole overlay (boxes included) fail to render in the first test run
                $"<text x=\"{font * 0.5:0.#}\" y=\"{h - font * 0.5:0.#}\" font-size=\"{font:0.#}\" font-family=\"Lato\" font-weight=\"bold\" fill=\"#FFFFFF\">SYNTHETIC MOCK - NOT AI</text>");
        }
        return sb.Append("</svg>").ToString();
    }

    private static bool UsesLocalScript(ReportSnapshot s) =>
        new[] { s.MissionName, s.Location, s.UnitCode, s.OwnerUid, s.GeneratedByUid }
            .Concat(s.Flights.SelectMany(f => f.Evidence.Sources.SelectMany(x =>
                new[] { x.Name, x.ModelName ?? "" }.Concat(x.Missed.Select(m => m.Comment)).Concat(x.Detections.SelectMany(d => new[] { d.ClassName }.Concat(d.Reviews.Select(r => r.Comment ?? "")))))))
            .Any(t => LocalScript.IsMatch(t ?? ""));

    private static string Utc(DateTime t) => t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>UTC stays the audit reference; Sri Lanka local time is shown next to it.</summary>
    private static string Stamp(DateTime utc) => $"{Utc(utc)} UTC ({Utc(utc + SriLanka)} Sri Lanka, UTC+05:30)";

    /// <summary>Footer form (one line): the local date is repeated only when it differs from the UTC date.</summary>
    private static string ShortStamp(DateTime utc)
    {
        var local = utc + SriLanka;
        var l = local.Date == utc.Date ? local.ToString("HH:mm", CultureInfo.InvariantCulture) : Utc(local);
        return $"{Utc(utc)} UTC ({l} Sri Lanka)";
    }

    private static byte[] Asset(string name)
    {
        using var s = typeof(InspectionPdf).Assembly.GetManifestResourceStream($"AeroGuard.Report.{name}")
                      ?? throw new InvalidOperationException($"Report asset {name} is not embedded.");
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }
}
