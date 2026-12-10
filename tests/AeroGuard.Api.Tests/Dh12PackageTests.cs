using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AeroGuard.Business.Analysis;

namespace AeroGuard.Api.Tests;

// Pure checks (no host, no database) of the DH12 package reader, on SYNTHETIC packages only: no byte of Kayal's DH12
// package is used here (its custody decision is pending).
public class Dh12PackageTests
{
    const string Header = "raw_detection_id,frame_index,class_id,class_name,confidence,xMin,yMin,xMax,yMax,timestamp_seconds,track_id,tracked_xMin,tracked_yMin,tracked_xMax,tracked_yMax,tracking_status";

    public sealed class Pkg
    {
        public readonly Dictionary<string, byte[]> Files = new()
        {
            ["media/v.mp4"] = Encoding.ASCII.GetBytes("synthetic video"),
            ["evidence_frames/original/EVT-001-001_F0001.png"] = [1],
            ["evidence_frames/annotated/EVT-001-001_F0001.png"] = [2],
            ["evidence_frames/cropped/EVT-001-001_F0001.png"] = [3],
            ["data/tracked_detections.csv"] = Encoding.UTF8.GetBytes(Header + "\n"
                + "1,1,1,Breeding Place,0.6,1,2,30,40,0.0167,1,1,2,30,40,ASSOCIATED_EXPERIMENTAL\n"
                + "2,2,1,Breeding Place,0.4,2,2,31,41,0.0333,1,2,2,31,41,ASSOCIATED_EXPERIMENTAL\n"),
            ["data/unassigned_detections.csv"] = Encoding.UTF8.GetBytes(Header + "\n"
                + "0,1,0,Artificial Container,0.3,50,50,70,70,0.0167,,,,,,NO_CONFIRMED_TRACK\n"),
        };
        public readonly JsonObject Doc;
        public Action<Dictionary<string, byte[]>>? AfterManifest;

        public Pkg()
        {
            JsonObject Ev(string kind) => new() { ["path"] = $"evidence_frames/{kind}/EVT-001-001_F0001.png", ["sha256"] = Sha(Files[$"evidence_frames/{kind}/EVT-001-001_F0001.png"]) };
            Doc = new JsonObject
            {
                ["schema_version"] = "0.1-experimental",
                ["model"] = new JsonObject { ["name"] = "synthetic", ["version"] = "test", ["sha256"] = new string('a', 64) },
                ["video"] = new JsonObject { ["path"] = "media/v.mp4", ["sha256"] = Sha(Files["media/v.mp4"]), ["source_sha256"] = new string('b', 64), ["fps"] = 60.0, ["frame_count"] = 3, ["duration_seconds"] = 0.05 },
                ["summary"] = new JsonObject { ["raw_detections"] = 3, ["associated_detections"] = 2, ["unassigned_detections"] = 1, ["candidate_tracking_ids"] = 1, ["highlight_events"] = 1, ["confirmed_unique_objects"] = null, ["confirmed_breeding_sites"] = null },
                ["configuration"] = new JsonObject { ["detection_confidence"] = 0.25, ["nms_iou"] = 0.7, ["event_gap_tolerance_frames"] = 5 },
                ["events"] = new JsonArray(new JsonObject
                {
                    ["event_id"] = "EVT-001-001", ["candidate_id"] = "OBJ-001", ["track_id"] = 1, ["first_frame"] = 1, ["last_frame"] = 2,
                    ["start_time_seconds"] = 0.0167, ["end_time_seconds"] = 0.05, ["seek_time_seconds"] = 0.02, ["detection_count"] = 2,
                    ["observed_classes"] = new JsonObject { ["Breeding Place"] = 2 }, ["maximum_confidence"] = 0.6, ["mean_confidence"] = 0.5,
                    ["raw_detection_ids"] = new JsonArray(1, 2), ["review_flags"] = new JsonArray("CONTAINS_DETECTION_GAPS"),
                    ["review_status"] = "PENDING_HUMAN_VALIDATION", ["review_category"] = "GENERAL_REVIEW",
                    ["confirmed_breeding_site"] = null, ["gps"] = null,
                    ["representative_detection"] = new JsonObject { ["raw_detection_id"] = 1 },
                    ["evidence"] = new JsonObject { ["original_image"] = Ev("original"), ["annotated_image"] = Ev("annotated"), ["cropped_image"] = Ev("cropped") },
                }),
            };
        }

        public JsonObject Event => Doc["events"]![0]!.AsObject();

        public MemoryStream Zip()
        {
            var files = new Dictionary<string, byte[]>(Files);
            files.TryAdd("highlight_events.json", Encoding.UTF8.GetBytes(Doc.ToJsonString()));   // a test may put its own bytes in Files
            var manifest = new JsonArray(files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Key, ["bytes"] = f.Value.Length, ["sha256"] = Sha(f.Value) }).ToArray());
            files["SHA256_Manifest.json"] = Encoding.UTF8.GetBytes(manifest.ToJsonString());
            AfterManifest?.Invoke(files);
            var ms = new MemoryStream();
            using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var (path, bytes) in files) { using var s = z.CreateEntry(path).Open(); s.Write(bytes); }
            ms.Position = 0;
            return ms;
        }
    }

    static string Sha(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));

    [Fact]
    public void A_consistent_package_is_read_with_every_raw_detection_kept()
    {
        var p = Dh12PackageReader.Read(new Pkg().Zip());

        Assert.Equal("0.1-experimental", p.SchemaVersion);
        Assert.Equal(new string('a', 64), p.ModelSha256);
        Assert.Equal("media/v.mp4", p.VideoPath);
        Assert.Equal(0.25, p.DetectionConfidence);
        var e = Assert.Single(p.Events);
        Assert.Equal(("EVT-001-001", 0.02, 1L), (e.EventId, e.SeekSeconds, e.RepresentativeDetectionId));
        Assert.Equal("evidence_frames/cropped/EVT-001-001_F0001.png", e.Cropped.Path);
        Assert.Equal(3, p.Detections.Count);
        var unassigned = Assert.Single(p.Detections, d => d.TrackId is null);
        Assert.Equal((0L, "Artificial Container"), (unassigned.RawDetectionId, unassigned.ClassName));
        Assert.Equal(7, p.FileSha256.Count);
        Assert.Matches("^[0-9a-f]{64}$", p.ManifestSha256);
    }

    public static TheoryData<string, Action<Pkg>> Refusals => new()
    {
        { "PACKAGE_HASH_MISMATCH", k => k.AfterManifest = f => f["media/v.mp4"] = Encoding.ASCII.GetBytes("tampered video!") },
        { "PACKAGE_UNLISTED_FILE", k => k.AfterManifest = f => f["extra.txt"] = [9] },
        { "PACKAGE_UNSAFE_PATH", k => k.AfterManifest = f => f["../escape.txt"] = [9] },
        { "PACKAGE_MANIFEST_MISSING", k => k.AfterManifest = f => f.Remove("SHA256_Manifest.json") },
        { "PACKAGE_MISSING_FILE", k => k.AfterManifest = f => f.Remove("evidence_frames/cropped/EVT-001-001_F0001.png") },
        { "PACKAGE_SCHEMA_UNSUPPORTED", k => k.Doc["schema_version"] = "0.2-experimental" },
        { "PACKAGE_CLAIMS_CONFIRMATION", k => k.Event["confirmed_breeding_site"] = true },
        { "PACKAGE_CLAIMS_CONFIRMATION", k => k.Doc["summary"]!["confirmed_breeding_sites"] = 1 },
        { "PACKAGE_INCONSISTENT", k => k.Doc["summary"]!["raw_detections"] = 4 },
        { "PACKAGE_INCONSISTENT", k => k.Event["raw_detection_ids"] = new JsonArray(0, 1) },   // 0 is unassigned
        { "PACKAGE_INCONSISTENT", k => k.Event["raw_detection_ids"] = new JsonArray(1, 1) },
        { "PACKAGE_INCONSISTENT", k => k.Event["detection_count"] = 99 },
        { "PACKAGE_INCONSISTENT", k => k.Event["track_id"] = 2 },                               // 1 and 2 belong to track 1
        { "PACKAGE_INCONSISTENT", k => k.Event["seek_time_seconds"] = 0.05 },                  // end is exclusive
        { "PACKAGE_INCONSISTENT", k => k.Doc["video"]!["sha256"] = new string('c', 64) },
        { "PACKAGE_INCONSISTENT", k => k.Event["evidence"]!["original_image"]!["path"] = "media/v.mp4" },
        { "PACKAGE_MALFORMED", k => k.Files["data/unassigned_detections.csv"] = Encoding.UTF8.GetBytes(Header + "\n0,1,0,Artificial Container,0.3,50,50,70,70,0.0167,7,,,,,NO_CONFIRMED_TRACK\n") },
        { "PACKAGE_MALFORMED", k => k.Files["data/tracked_detections.csv"] = Encoding.UTF8.GetBytes(Header + "\n1,1,1,Breeding Place,0.6\n") },
        { "PACKAGE_MALFORMED", k => k.Files["highlight_events.json"] = Encoding.UTF8.GetBytes("{") },
        { "PACKAGE_MALFORMED", k => k.Doc["events"] = new JsonArray((JsonNode?)null) },
        { "PACKAGE_MALFORMED", k => k.AfterManifest = f => f["SHA256_Manifest.json"] = "[null]"u8.ToArray() },
        { "PACKAGE_MALFORMED", k => k.Doc["model"]!["sha256"] = new string('z', 64) },
        { "PACKAGE_MALFORMED", k => k.Files["data/unassigned_detections.csv"] = Encoding.UTF8.GetBytes(Header + "\n0,1,0,Artificial Container,Infinity,50,50,70,70,0.0167,,,,,,NO_CONFIRMED_TRACK\n") },
        { "PACKAGE_MALFORMED", k => k.Files["data/unassigned_detections.csv"] = Encoding.UTF8.GetBytes(Header + "\n0,9000000000,0,Artificial Container,0.3,50,50,70,70,0.0167,,,,,,NO_CONFIRMED_TRACK\n") },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void An_unsafe_tampered_or_inconsistent_package_is_refused(string code, Action<Pkg> change)
    {
        var k = new Pkg();
        change(k);
        Assert.Equal(code, Assert.Throws<Dh12PackageException>(() => Dh12PackageReader.Read(k.Zip())).Code);
    }

    [Fact]
    public void A_stream_that_is_not_a_zip_is_refused()
    {
        var ex = Assert.Throws<Dh12PackageException>(() => Dh12PackageReader.Read(new MemoryStream(Encoding.ASCII.GetBytes("not a zip"))));
        Assert.Equal("PACKAGE_MALFORMED", ex.Code);
    }
}
