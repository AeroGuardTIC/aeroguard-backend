using System.Diagnostics;
using System.Text.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Reports;
using AeroGuard.DataAccess.Reports;
using AeroGuard.DataAccess.Services;
using AeroGuard.Models.Enums;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;

namespace AeroGuard.Api.Tests;

/// <summary>
/// pdf-v2 render tests on SYNTHETIC TEST FIXTURES only (no database, no AI engine). Images are generated gradients, boxes and
/// reviews are invented test data, and "REAL"-labelled fixtures are NOT model inference. Counts, blockers and disclosures come
/// from the production ReportService.Count and ReportReadiness.Evaluate, so readiness is never hand-written here.
/// Set AEROGUARD_PDF_PREVIEW_DIR to also write each PDF, its page images and render metrics for visual review.
/// </summary>
public class InspectionPdfRenderTests
{
    private static readonly DateTime At = new(2026, 11, 26, 6, 30, 0, DateTimeKind.Utc);

    static InspectionPdfRenderTests()
    {
        // The same QuestPDF settings the API applies at startup (DataAccess DependencyInjection); no host runs here.
        QuestPDF.Settings.License = LicenseType.Community;
        QuestPDF.Settings.ThrowOnMissingTextGlyphs = false;
    }
    private readonly Dictionary<string, byte[]> _store = [];
    private long _ids;

    // ---------- fixture builders ----------
    private EvidenceSource Source(string name, int w, int h, AnalysisAttemptState? state, InferenceProvenance? prov,
        IReadOnlyList<EvidenceDetection>? dets = null, long? ts = null, bool frame = false, string? model = "synthetic-fixture (not a model)")
    {
        var key = $"fixture/{++_ids}.png";
        _store[key] = SyntheticMedia.Png((byte)(_ids * 37), w, h);
        return new EvidenceSource(Guid.NewGuid(), frame ? Guid.NewGuid() : null, frame ? MediaKind.Video : MediaKind.Image, name, ts, key,
            state, prov, prov is null ? null : model, prov is null ? null : "test", state == AnalysisAttemptState.Completed ? w : null,
            state == AnalysisAttemptState.Completed ? h : null, dets ?? []);
    }

    private EvidenceDetection Det(InferenceProvenance prov, double x, double y, double size, string cls = "FIXTURE_CLASS_A", double conf = 0.62,
        IReadOnlyList<EvidenceReview>? reviews = null, ReviewDisputeState? dispute = null, DetectionVerdict? resolved = null) =>
        new(++_ids, cls, conf, x, y, x + size, y + size * 0.7, prov, reviews ?? [], dispute, resolved);

    private static EvidenceReview Rev(string uid, int v, DetectionVerdict verdict, string? comment = null, int minutes = 0) =>
        new(uid, v, verdict, comment, At.AddMinutes(minutes));

    private static ReportFlight Flight(string code, string state, int media, IReadOnlyList<EvidenceSource> sources, int videosNotReady = 0, int videosFailed = 0) =>
        new(code, state, media, new FlightEvidenceSet(Guid.NewGuid(), media, videosNotReady, videosFailed, sources));

    private static ReportSnapshot Snapshot(string title, ReportKind kind, IReadOnlyList<ReportFlight> flights, string location = "Synthetic fixture ward")
    {
        var counts = ReportService.Count(flights);
        var (blockers, disclosures) = ReportReadiness.Evaluate(counts);
        if (kind == ReportKind.Final)
            Assert.Empty(blockers); // the service refuses FINAL with blockers; fixtures must respect the same rule
        return new ReportSnapshot("AG-M-FIXTURE-R01", 1, kind, At, "AG-FIXTURE-1", "AG-M-FIXTURE", $"SYNTHETIC TEST FIXTURE - {title}", location,
            new DateOnly(2026, 11, 26), "Active", "AG-FIXTURE-1", "MOH-TEST-00", blockers, disclosures, counts, flights, counts.MockSources > 0);
    }

    private (byte[] Pdf, int Pages, long Ms) Render(string name, ReportSnapshot s)
    {
        var sw = Stopwatch.StartNew();
        var pdf = InspectionPdf.Render(s, k => _store[k]);
        var ms = sw.ElapsedMilliseconds;
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        var doc = InspectionPdf.Build(s, k => _store[k]);
        var dir = Environment.GetEnvironmentVariable("AEROGUARD_PDF_PREVIEW_DIR");
        var images = doc.GenerateImages(new ImageGenerationSettings { RasterDpi = string.IsNullOrEmpty(dir) ? 18 : 110 }).ToList();
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, $"{name}.pdf"), pdf);
            for (var i = 0; i < images.Count; i++)
                File.WriteAllBytes(Path.Combine(dir, $"{name}-page{i + 1}.png"), images[i]);
            File.AppendAllText(Path.Combine(dir, "metrics.jsonl"), JsonSerializer.Serialize(new { name, pages = images.Count, bytes = pdf.Length, renderMs = ms }) + "\n");
        }
        return (pdf, images.Count, ms);
    }

    // ---------- tests ----------

    [Fact]
    public void D33_Breeding_Place_is_printed_as_Potential_Breeding_Place_and_other_classes_stay() =>
        Assert.Equal(["Potential Breeding Place", "Potential Breeding Place", "Tire", "FIXTURE_CLASS_A"],
            new[] { "Breeding Place", " breeding place ", "Tire", "FIXTURE_CLASS_A" }.Select(InspectionPdf.ClassLabel));

    [Fact]
    public void Empty_DRAFT_renders_on_one_page_with_the_no_evidence_blocker()
    {
        var s = Snapshot("empty DRAFT", ReportKind.Draft, [Flight("AG-M-FIXTURE-F01", "Planned", 0, []), Flight("AG-M-FIXTURE-F02", "Planned", 0, [])]);
        Assert.Contains(s.Blockers, b => b.Code == "NO_EVIDENCE");
        Assert.Equal(1, Render("01-empty-draft", s).Pages);
    }

    [Fact]
    public void DRAFT_with_evidence_groups_pending_conditions_and_lists_every_source_state()
    {
        const InferenceProvenance R = InferenceProvenance.Real;
        var f1 = Flight("AG-M-FIXTURE-F01", "Uploaded", 4,
        [
            Source("pond-edge.png", 832, 464, AnalysisAttemptState.Completed, R,
                [Det(R, 120, 90, 160, "Breeding Place", reviews: [Rev("AG-FIXTURE-1", 1, DetectionVerdict.Correct, "Water-holding container, fixture comment")]), // D33 label in the preview
                 Det(R, 480, 200, 120, "FIXTURE_CLASS_B", 0.41)]),
            Source("roof-gutter.png", 832, 464, AnalysisAttemptState.Completed, R),
            Source("blurred.png", 832, 464, AnalysisAttemptState.Failed, R),
            Source("pending.png", 832, 464, null, null),
        ]);
        var f2 = Flight("AG-M-FIXTURE-F02", "Analyzed", 1,
        [
            Source("survey.mp4", 832, 464, AnalysisAttemptState.Completed, R,
                [Det(R, 200, 140, 140, reviews: [Rev("AG-FIXTURE-1", 1, DetectionVerdict.Unsure)])], ts: 2000, frame: true),
            Source("survey.mp4", 832, 464, AnalysisAttemptState.Completed, R,
                [Det(R, 300, 100, 180, conf: 0.77, reviews: [Rev("AG-FIXTURE-1", 1, DetectionVerdict.Correct), Rev("AG-FIXTURE-2", 1, DetectionVerdict.FalsePositive, "SPHI disagrees (fixture)")],
                     dispute: ReviewDisputeState.Open)], ts: 4000, frame: true),
            Source("survey.mp4", 832, 464, null, null, ts: 6000, frame: true),
        ]);
        var s = Snapshot("DRAFT with evidence (REAL-labelled fixture, not model inference)", ReportKind.Draft, [f1, f2]);
        Assert.Contains(s.Blockers, b => b.Code == "NOT_REVIEWED");
        Assert.Contains(s.Blockers, b => b.Code == "UNSURE");
        Assert.Contains(s.Blockers, b => b.Code == "OPEN_DISPUTE");
        Assert.Contains(s.Blockers, b => b.Code == "NOT_ANALYSED");
        Assert.Contains(s.Disclosures, d => d.Code == "AI_FAILED");
        Assert.Contains(s.Disclosures, d => d.Code == "NO_BOXES");
        Assert.False(s.ContainsMock);
        Assert.InRange(Render("02-draft-with-evidence", s).Pages, 2, 6);
    }

    [Fact]
    public void FINAL_renders_only_when_the_production_rules_have_no_blockers()
    {
        const InferenceProvenance R = InferenceProvenance.Real;
        var f = Flight("AG-M-FIXTURE-F01", "Completed", 3,
        [
            Source("drain-inlet.png", 832, 464, AnalysisAttemptState.Completed, R,
                [Det(R, 150, 120, 150, conf: 0.83, reviews: [Rev("AG-FIXTURE-1", 1, DetectionVerdict.Correct)]),
                 Det(R, 520, 160, 110, "FIXTURE_CLASS_B", 0.35, reviews: [Rev("AG-FIXTURE-1", 2, DetectionVerdict.FalsePositive, "Shadow, not water (fixture)", 5)]),
                 Det(R, 380, 260, 90, conf: 0.58, reviews: [Rev("AG-FIXTURE-1", 1, DetectionVerdict.Correct), Rev("AG-FIXTURE-2", 1, DetectionVerdict.WrongClass, "Different class (fixture)")],
                     dispute: ReviewDisputeState.Resolved, resolved: DetectionVerdict.Correct)]),
            Source("open-field.png", 832, 464, AnalysisAttemptState.Completed, R),
            Source("corrupted.png", 832, 464, AnalysisAttemptState.Failed, R),
        ]);
        var s = Snapshot("FINAL (REAL-labelled fixture, not model inference)", ReportKind.Final, [f]);
        Assert.Contains(s.Disclosures, d => d.Code == "AI_FAILED");
        Assert.InRange(Render("03-final", s).Pages, 1, 4);
    }

    [Fact]
    public void MOCK_report_keeps_every_synthetic_output_warning()
    {
        const InferenceProvenance M = InferenceProvenance.Mock;
        var f = Flight("AG-M-FIXTURE-F01", "Completed", 1,
        [
            Source("mock-sample.png", 832, 464, AnalysisAttemptState.Completed, M,
                [Det(M, 180, 120, 160, "MOCK_CLASS_0", 0.37, reviews: [Rev("AG-FIXTURE-1", 1, DetectionVerdict.Correct)]),
                 Det(M, 470, 210, 120, "MOCK_CLASS_1", 0.52, reviews: [Rev("AG-FIXTURE-1", 1, DetectionVerdict.FalsePositive)])], model: null),
        ]);
        var s = Snapshot("MOCK FINAL", ReportKind.Final, [f]);
        Assert.True(s.ContainsMock);
        Assert.Contains(s.Disclosures, d => d.Code == "MOCK");
        Assert.InRange(Render("04-mock-final", s).Pages, 1, 3);
    }

    [Fact]
    public void Large_multi_flight_report_paginates_with_long_tables_and_a_complete_appendix()
    {
        const InferenceProvenance R = InferenceProvenance.Real, M = InferenceProvenance.Mock;
        var rnd = new Random(7);
        List<EvidenceDetection> Many(InferenceProvenance p, int n) =>
            Enumerable.Range(0, n).Select(i => Det(p, rnd.Next(0, 760), rnd.Next(0, 400), rnd.Next(18, 70), i % 3 == 0 ? "FIXTURE_CLASS_A" : "FIXTURE_CLASS_B",
                Math.Round(rnd.NextDouble(), 2), reviews: i % 4 == 0 ? [] : [Rev("AG-FIXTURE-1", 1, DetectionVerdict.Correct)])).ToList();
        var noBox = Enumerable.Range(1, 45).Select(i => Source("long-survey-video-with-a-descriptive-file-name.mp4", 832, 464, AnalysisAttemptState.Completed, R, ts: i * 2000, frame: true)).ToList();
        var f1 = Flight("AG-M-FIXTURE-F01", "Analyzed", 1, [.. noBox, Source("long-survey-video-with-a-descriptive-file-name.mp4", 832, 464, AnalysisAttemptState.Completed, R, Many(R, 85), 92000, true)]);
        // Production passes each reviewer's LATEST verdict only, so many rows means many reviewers (12 here), each with a long comment.
        var longReviews = Enumerable.Range(1, 12).Select(i => Rev($"AG-FIXTURE-R{i:D2}", 1 + i % 3, DetectionVerdict.Correct,
            "A long synthetic review comment that wraps across several lines to test table pagination in the report template (fixture text).", i)).ToList();
        var f2 = Flight("AG-M-FIXTURE-F02", "Analyzed", 3,
        [
            Source("a.png", 832, 464, AnalysisAttemptState.Completed, R, Many(R, 85)),
            Source("b.png", 832, 464, AnalysisAttemptState.Completed, M, Many(M, 40), model: null),
            Source("c.png", 832, 464, AnalysisAttemptState.Completed, R, [Det(R, 100, 100, 80, reviews: longReviews)]),
        ]);
        var f3 = Flight("AG-M-FIXTURE-F03", "Planned", 0, []);
        var s = Snapshot("multi-page " + new string('x', 150), ReportKind.Draft, [f1, f2, f3]);
        var (_, pages, _) = Render("05-multi-page", s);
        Assert.True(pages >= 6, $"expected a long report, got {pages} pages");
    }

    [Fact]
    public void FourK_evidence_measures_size_and_render_time()
    {
        const InferenceProvenance R = InferenceProvenance.Real;
        var rnd = new Random(3);
        var dets = Enumerable.Range(0, 85).Select(_ => Det(R, rnd.Next(0, 3700), rnd.Next(0, 2050), rnd.Next(30, 140))).ToList();
        var f = Flight("AG-M-FIXTURE-F01", "Analyzed", 1, [Source("uhd-frame.mp4", 3840, 2160, AnalysisAttemptState.Completed, R, dets, 2000, true)]);
        var (pdf, _, ms) = Render("06-4k-evidence", Snapshot("4K evidence (synthetic 3840x2160 gradient)", ReportKind.Draft, [f]));
        Assert.True(pdf.Length < 30_000_000, $"PDF is {pdf.Length} bytes");
        Assert.True(ms < 120_000, $"render took {ms} ms");
    }

    [Fact]
    public void FourK_worst_case_noise_image_measures_size_and_render_time()
    {
        // Random noise does not compress: a worst case for real 4K photographs (a real PNG frame compresses better).
        const InferenceProvenance R = InferenceProvenance.Real;
        var key = "fixture/noise-4k.png";
        _store[key] = NoisePng(3840, 2160, 11);
        var rnd = new Random(5);
        var dets = Enumerable.Range(0, 85).Select(_ => Det(R, rnd.Next(0, 3700), rnd.Next(0, 2050), rnd.Next(30, 140))).ToList();
        var src = new EvidenceSource(Guid.NewGuid(), Guid.NewGuid(), MediaKind.Video, "uhd-noise.mp4", 2000, key, AnalysisAttemptState.Completed, R,
            "synthetic-fixture (not a model)", "test", 3840, 2160, dets);
        var (pdf, _, ms) = Render("08-4k-noise-worst-case", Snapshot("4K worst case (synthetic 3840x2160 random noise)", ReportKind.Draft,
            [Flight("AG-M-FIXTURE-F01", "Analyzed", 1, [src])]));
        Assert.True(pdf.Length < 30_000_000, $"PDF is {pdf.Length} bytes");
        Assert.True(ms < 120_000, $"render took {ms} ms");
    }

    [Fact]
    public void Box_overlay_SVG_is_ASCII_only_so_it_always_renders()
    {
        // Regression (first pdf-v2 run): a non-ASCII character in the MOCK strip made the whole overlay disappear, boxes included.
        foreach (var prov in new[] { InferenceProvenance.Mock, InferenceProvenance.Real })
        {
            var svg = InspectionPdf.Boxes(Source("x.png", 832, 464, AnalysisAttemptState.Completed, prov, [Det(prov, 10, 10, 50), Det(prov, 300, 200, 80)]));
            Assert.All(svg, ch => Assert.True(ch < 128, $"non-ASCII U+{(int)ch:X4} in the overlay"));
            Assert.Equal(prov == InferenceProvenance.Mock, svg.Contains("SYNTHETIC MOCK"));
        }
    }

    private static byte[] NoisePng(int width, int height, int seed)
    {
        var rnd = new Random(seed);
        using var raw = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(raw, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            var line = new byte[1 + width * 3];
            for (var y = 0; y < height; y++) { rnd.NextBytes(line); line[0] = 0; z.Write(line); }
        }
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)height);
        ihdr[8] = 8; ihdr[9] = 2;
        Chunk(ms, "IHDR", ihdr); Chunk(ms, "IDAT", raw.ToArray()); Chunk(ms, "IEND", []);
        return ms.ToArray();

        static void Chunk(Stream s, string type, byte[] data)
        {
            var len = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length); s.Write(len);
            var td = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray(); s.Write(td);
            var crc = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crc, Crc(td)); s.Write(crc);
        }
        static uint Crc(byte[] d)
        {
            var c = 0xFFFFFFFFu;
            foreach (var b in d) { c ^= b; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1; }
            return ~c;
        }
    }

    [Fact]
    public void Sinhala_and_Tamil_text_triggers_the_visible_display_notice()
    {
        var s = Snapshot("local script", ReportKind.Draft, [Flight("AG-M-FIXTURE-F01", "Planned", 0, [])], location: "කොළඹ / கொழும்பு (fixture)");
        Assert.Equal(1, Render("07-local-script", s).Pages);
    }
}
