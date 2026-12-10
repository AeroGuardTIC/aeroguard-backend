using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AeroGuard.Business.Missions;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace AeroGuard.DataAccess.Reports;

/// <summary>
/// C06: one-mission analytics PDF, separate from the Inspection report. Rendered on demand from the same D66 analytics the
/// screen shows; the canonical analytics JSON is hashed (SHA-256) and printed, so the same source always gives the same
/// snapshot hash. Wording: AI findings are potential risks, never confirmed breeding sites. No storage keys or ids.
/// shortcut: not stored; versioned storage needs a migration (held while migration PR #52 is open, DEC-A3).
/// </summary>
internal static class AnalyticsPdf
{
    public const string TemplateId = "analytics-pdf-v1";
    private static readonly TimeSpan SriLanka = TimeSpan.FromHours(5.5);
    private const string Teal = "#0A6F6B", Muted = "#5F6B63", Line = "#C9D6CC", MockFg = "#B42318";

    public static string SnapshotJson(MissionAnalyticsDto a, double? reviewThreshold) => JsonSerializer.Serialize(new
    {
        template = TemplateId, a.MissionCode, a.Findings, a.Reviewed, a.Pending, a.Disputed, a.MockFindings, a.RealFindings,
        a.SourcesAnalysed, a.SourcesFailed,
        byClass = a.ByClass.OrderBy(k => k.Key, StringComparer.Ordinal).ToDictionary(),
        byFlight = a.ByFlight.OrderBy(k => k.Key, StringComparer.Ordinal).ToDictionary(),
        reviewThreshold,
    });

    public static string Sha256Hex(string json) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    public static byte[] Render(MissionAnalyticsDto a, double? reviewThreshold, string snapshotSha, DateTime generatedAtUtc, string generatedByUid)
    {
        var mock = a.MockFindings > 0;
        var local = generatedAtUtc.Add(SriLanka).ToString("dd MMM yyyy, HH:mm", CultureInfo.InvariantCulture);
        return Document.Create(doc => doc.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(36);
            page.DefaultTextStyle(t => t.FontSize(10));
            if (mock)
                page.Foreground().AlignCenter().AlignMiddle().Rotate(-30).Text("MOCK — SYNTHETIC AI OUTPUT").FontSize(40).FontColor(MockFg).Bold();
            page.Header().Column(c =>
            {
                c.Item().Text("AeroGuard — Mission analytics").FontSize(18).Bold().FontColor(Teal);
                c.Item().Text($"Mission {a.MissionCode} · generated {local} (Sri Lanka) by {generatedByUid}").FontColor(Muted);
                c.Item().PaddingTop(4).Text("AI findings are POTENTIAL mosquito breeding risks. They are not confirmed breeding sites until verified by a PHI.").Italic();
            });
            page.Content().PaddingVertical(12).Column(c =>
            {
                c.Spacing(10);
                if (mock)
                    c.Item().Text($"{a.MockFindings} of {a.Findings} findings come from MOCK (synthetic) AI output and are not real detections.").FontColor(MockFg).Bold();
                if (reviewThreshold is { } t)
                    c.Item().Text($"Test/demo review threshold {t:0.00} is active (D34; not an approved operational threshold). Boxes below it are not counted as findings.");
                c.Item().Element(e => Table(e, "Summary",
                [
                    ("Potential-risk findings", a.Findings), ("Reviewed by a human", a.Reviewed), ("Pending review", a.Pending),
                    ("Open disputes", a.Disputed), ("REAL AI findings", a.RealFindings), ("MOCK AI findings", a.MockFindings),
                    ("Images/frames analysed", a.SourcesAnalysed), ("Images/frames failed or blocked", a.SourcesFailed),
                ]));
                c.Item().Element(e => Table(e, "Findings by class (AI class; potential risk)", a.ByClass.Select(k => (k.Key, k.Value)).ToList()));
                c.Item().Element(e => Table(e, "Findings by flight", a.ByFlight.Select(k => (k.Key, k.Value)).ToList()));
            });
            page.Footer().Column(c =>
            {
                c.Item().Text($"Template {TemplateId} · source snapshot SHA-256 {snapshotSha}").FontSize(7.5f).FontColor(Muted);
                c.Item().AlignRight().Text(x => { x.CurrentPageNumber(); x.Span(" / "); x.TotalPages(); });
            });
        })).GeneratePdf();
    }

    private static void Table(IContainer container, string title, IReadOnlyList<(string Label, int Value)> rows) => container.Column(c =>
    {
        c.Item().Text(title).Bold().FontColor(Teal);
        if (rows.Count == 0) { c.Item().Text("None.").FontColor(Muted); return; }
        c.Item().Table(t =>
        {
            t.ColumnsDefinition(d => { d.RelativeColumn(3); d.RelativeColumn(1); });
            foreach (var (label, value) in rows)
            {
                t.Cell().BorderBottom(0.5f).BorderColor(Line).Padding(3).Text(label);
                t.Cell().BorderBottom(0.5f).BorderColor(Line).Padding(3).AlignRight().Text(value.ToString(CultureInfo.InvariantCulture));
            }
        });
    });
}
