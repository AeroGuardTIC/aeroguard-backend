using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace AeroGuard.Business.Analysis;

/// <summary>
/// Output package of DH12 (Kayal's experimental Duplicate Handling and Video Highlights module), schema 0.1-experimental.
/// Treated as supporting evidence only (Abi's Decision E): never counted in
/// FINAL readiness, blockers or report counts, never merged with the Step188 2 s frame detections. Events are candidate
/// tracks, not confirmed objects or breeding sites.
/// </summary>
public record Dh12Package(
    string SchemaVersion, string ManifestSha256, string? ModelName, string? ModelVersion, string ModelSha256,
    string VideoPath, string VideoSha256, string SourceVideoSha256, double Fps, int FrameCount, double DurationSeconds,
    double DetectionConfidence, double NmsIou, int EventGapToleranceFrames,
    IReadOnlyList<Dh12Event> Events, IReadOnlyList<Dh12Detection> Detections, IReadOnlyDictionary<string, string> FileSha256);

public record Dh12Evidence(string Path, string Sha256);

/// <summary>End time is exclusive; overlapping events are valid. IDs are scoped to this package only.</summary>
public record Dh12Event(
    string EventId, string CandidateId, int TrackId, int FirstFrame, int LastFrame, double StartSeconds, double EndSeconds,
    double SeekSeconds, int DetectionCount, IReadOnlyDictionary<string, int> ObservedClasses, double MaximumConfidence,
    double MeanConfidence, IReadOnlyList<long> RawDetectionIds, IReadOnlyList<string> ReviewFlags, string ReviewStatus,
    string ReviewCategory, long RepresentativeDetectionId, Dh12Evidence Original, Dh12Evidence Annotated, Dh12Evidence Cropped);

/// <summary>A raw DH12 detection. TrackId null = unassigned: kept for audit, never dropped.</summary>
public record Dh12Detection(
    long RawDetectionId, int FrameIndex, int ClassId, string ClassName, double Confidence,
    double XMin, double YMin, double XMax, double YMax, double TimestampSeconds, int? TrackId);

/// <summary>The package was refused. Code is stable; the message names a package-relative path at most.</summary>
public class Dh12PackageException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Reads a DH12 package ZIP without extracting it: every file must be listed in SHA256_Manifest.json with matching size
/// and SHA-256, no unlisted or unsafe path is accepted, and the events, detections and summary counts must agree.
/// </summary>
public static class Dh12PackageReader
{
    public const string SupportedSchema = "0.1-experimental";
    public const string ManifestPath = "SHA256_Manifest.json";
    const string EventsPath = "highlight_events.json", TrackedPath = "data/tracked_detections.csv", UnassignedPath = "data/unassigned_detections.csv";
    const string DetectionHeader = "raw_detection_id,frame_index,class_id,class_name,confidence,xMin,yMin,xMax,yMax,timestamp_seconds,track_id,tracked_xMin,tracked_yMin,tracked_xMax,tracked_yMax,tracking_status";
    // shortcut: fixed caps; move them to options when Kayal's processing contract (A3) states real package limits.
    public const int MaxEntries = 10_000;
    public const long MaxTotalBytes = 4L << 30;

    public static Dh12Package Read(Stream zip)
    {
        try { return ReadArchive(zip); }
        catch (InvalidDataException) { throw Fail("PACKAGE_MALFORMED", "the ZIP archive or one of its entries is corrupt"); }
    }

    static Dh12Package ReadArchive(Stream zip)
    {
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true))
        {
            var files = archive.Entries.Where(e => e.Name.Length > 0).ToList();
            if (files.Count > MaxEntries || files.Sum(e => e.Length) > MaxTotalBytes) throw Fail("PACKAGE_TOO_LARGE", "package exceeds the entry or size limit");
            var byPath = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in files)
            {
                var p = SafePath(e.FullName);
                if (!byPath.TryAdd(p, e)) throw Fail("PACKAGE_UNSAFE_PATH", $"duplicate entry {p}");
            }

            if (!byPath.TryGetValue(ManifestPath, out var manifestEntry)) throw Fail("PACKAGE_MANIFEST_MISSING", $"{ManifestPath} is missing");
            var manifestSha = Sha(manifestEntry);
            var listed = Json<List<ManifestItem?>>(manifestEntry, ManifestPath);
            var sha = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in listed)
            {
                if (item is null) throw Fail("PACKAGE_MALFORMED", "manifest contains an empty file record");
                var p = SafePath(item.path ?? "");
                if (!sha.TryAdd(p, (item.sha256 ?? "").ToLowerInvariant())) throw Fail("PACKAGE_MALFORMED", $"manifest lists {p} twice");
                if (!byPath.TryGetValue(p, out var e)) throw Fail("PACKAGE_MISSING_FILE", $"{p} is listed but missing");
                if (e.Length != item.bytes || Sha(e) != sha[p]) throw Fail("PACKAGE_HASH_MISMATCH", $"{p} does not match the manifest");
            }
            var unlisted = byPath.Keys.FirstOrDefault(p => p != ManifestPath && !sha.ContainsKey(p));
            if (unlisted is not null) throw Fail("PACKAGE_UNLISTED_FILE", $"{unlisted} is not in the manifest");

            var doc = Json<EventsDoc>(Listed(byPath, sha, EventsPath), EventsPath);
            if (doc.schema_version != SupportedSchema) throw Fail("PACKAGE_SCHEMA_UNSUPPORTED", $"schema {doc.schema_version} is not {SupportedSchema}");
            if (doc.model?.sha256 is not { Length: 64 } modelHash || !modelHash.All(Uri.IsHexDigit)
                || doc.video is null || doc.summary is null || doc.configuration is null || doc.events is null)
                throw Fail("PACKAGE_MALFORMED", $"{EventsPath} lacks a valid model hash, video, summary, configuration or events");
            if (Set(doc.summary.confirmed_breeding_sites) || Set(doc.summary.confirmed_unique_objects) || doc.events.Any(x => Set(x?.confirmed_breeding_site)))
                throw Fail("PACKAGE_CLAIMS_CONFIRMATION", "an AI package cannot confirm objects or breeding sites");
            var videoPath = SafePath(doc.video.path ?? "");
            if (!sha.TryGetValue(videoPath, out var videoSha) || videoSha != doc.video.sha256?.ToLowerInvariant())
                throw Fail("PACKAGE_INCONSISTENT", "the video is not the manifest-listed file");

            var tracked = Detections(Listed(byPath, sha, TrackedPath), TrackedPath, assigned: true);
            var unassigned = Detections(Listed(byPath, sha, UnassignedPath), UnassignedPath, assigned: false);
            var all = tracked.Concat(unassigned).ToList();
            if (all.Select(d => d.RawDetectionId).Distinct().Count() != all.Count) throw Fail("PACKAGE_INCONSISTENT", "a raw detection ID repeats");
            var trackOf = tracked.ToDictionary(d => d.RawDetectionId, d => d.TrackId!.Value);
            if (doc.summary.raw_detections != all.Count || doc.summary.associated_detections != tracked.Count
                || doc.summary.unassigned_detections != unassigned.Count || doc.summary.highlight_events != doc.events.Count)
                throw Fail("PACKAGE_INCONSISTENT", "the summary counts do not match the detections and events");

            var events = doc.events.Select(x => ToEvent(x ?? throw Fail("PACKAGE_MALFORMED", "package contains an empty event"), sha, trackOf)).ToList();
            if (events.Select(x => x.EventId).Distinct().Count() != events.Count) throw Fail("PACKAGE_INCONSISTENT", "an event ID repeats");

            return new Dh12Package(doc.schema_version!, manifestSha, doc.model.name, doc.model.version, doc.model.sha256.ToLowerInvariant(),
                videoPath, videoSha, doc.video.source_sha256?.ToLowerInvariant() ?? "", doc.video.fps, doc.video.frame_count,
                doc.video.duration_seconds, doc.configuration.detection_confidence, doc.configuration.nms_iou,
                doc.configuration.event_gap_tolerance_frames, events, all, sha);
        }
    }

    static Dh12Event ToEvent(EventItem x, Dictionary<string, string> sha, Dictionary<long, int> trackOf)
    {
        var id = x.event_id ?? "";
        if (id.Length == 0 || x.raw_detection_ids is null || x.representative_detection is null || x.evidence is null)
            throw Fail("PACKAGE_MALFORMED", $"event {id} lacks IDs, detections or evidence");
        if (x.raw_detection_ids.Count != x.detection_count || x.raw_detection_ids.Distinct().Count() != x.detection_count)
            throw Fail("PACKAGE_INCONSISTENT", $"event {id} does not list its declared number of distinct detections");
        if (x.raw_detection_ids.Any(r => !trackOf.TryGetValue(r, out var t) || t != x.track_id) || !x.raw_detection_ids.Contains(x.representative_detection.raw_detection_id))
            throw Fail("PACKAGE_INCONSISTENT", $"event {id} names a detection that is not associated with its track {x.track_id}");
        if (!(x.start_time_seconds <= x.seek_time_seconds && x.seek_time_seconds < x.end_time_seconds))
            throw Fail("PACKAGE_INCONSISTENT", $"event {id} has a seek time outside [start, end)");
        Dh12Evidence Ev(EvidenceItem? e, string kind)
        {
            var p = SafePath(e?.path ?? "");
            if (!sha.TryGetValue(p, out var h) || h != e!.sha256?.ToLowerInvariant()) throw Fail("PACKAGE_INCONSISTENT", $"event {id} {kind} evidence is not a manifest-listed file");
            return new Dh12Evidence(p, h);
        }
        return new Dh12Event(id, x.candidate_id ?? "", x.track_id, x.first_frame, x.last_frame, x.start_time_seconds, x.end_time_seconds,
            x.seek_time_seconds, x.detection_count, x.observed_classes ?? new(), x.maximum_confidence, x.mean_confidence,
            x.raw_detection_ids, x.review_flags ?? [], x.review_status ?? "", x.review_category ?? "",
            x.representative_detection.raw_detection_id, Ev(x.evidence.original_image, "original"),
            Ev(x.evidence.annotated_image, "annotated"), Ev(x.evidence.cropped_image, "cropped"));
    }

    static List<Dh12Detection> Detections(ZipArchiveEntry entry, string path, bool assigned)
    {
        using var reader = new StreamReader(entry.Open());
        if (reader.ReadLine()?.Trim() != DetectionHeader) throw Fail("PACKAGE_MALFORMED", $"{path} has an unexpected header");
        var rows = new List<Dh12Detection>();
        for (var (line, n) = (reader.ReadLine(), 2); line is not null; line = reader.ReadLine(), n++)
        {
            if (line.Trim().Length == 0) continue;
            var f = line.Split(',');
            int? track = f.Length == 16 && f[10].Length > 0 && int.TryParse(f[10], NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : null;
            if (f.Length != 16 || f[3].Length == 0 || (track is not null) != assigned || (!assigned && f[10].Length > 0))
                throw Fail("PACKAGE_MALFORMED", $"{path} line {n} is malformed");
            try
            {
                rows.Add(new Dh12Detection(long.Parse(f[0], CultureInfo.InvariantCulture), int.Parse(f[1], CultureInfo.InvariantCulture),
                    int.Parse(f[2], CultureInfo.InvariantCulture), f[3], D(f[4]), D(f[5]), D(f[6]), D(f[7]), D(f[8]), D(f[9]), track));
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw Fail("PACKAGE_MALFORMED", $"{path} line {n} is malformed");
            }
        }
        return rows;
    }

    static bool Set(JsonElement? e) => e is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };

    static double D(string s)
    {
        var value = double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(value) ? value : throw new FormatException("Expected a finite detection value.");
    }

    static ZipArchiveEntry Listed(Dictionary<string, ZipArchiveEntry> byPath, Dictionary<string, string> sha, string path) =>
        sha.ContainsKey(path) ? byPath[path] : throw Fail("PACKAGE_MISSING_FILE", $"{path} is missing");

    /// <summary>Normalizes to forward slashes; refuses absolute, drive, empty, "." and ".." segments.</summary>
    static string SafePath(string raw)
    {
        var p = raw.Replace('\\', '/');
        if (p.Length == 0 || p.StartsWith('/') || p.Contains(':') || p.Split('/').Any(s => s is "" or "." or ".."))
            throw Fail("PACKAGE_UNSAFE_PATH", "the package holds an unsafe path");
        return p;
    }

    static string Sha(ZipArchiveEntry e)
    {
        using var s = e.Open();
        return Convert.ToHexStringLower(SHA256.HashData(s));
    }

    static T Json<T>(ZipArchiveEntry e, string path)
    {
        try
        {
            using var s = e.Open();
            return JsonSerializer.Deserialize<T>(s) ?? throw Fail("PACKAGE_MALFORMED", $"{path} is empty");
        }
        catch (JsonException) { throw Fail("PACKAGE_MALFORMED", $"{path} is not valid JSON of the expected shape"); }
    }

    static Dh12PackageException Fail(string code, string message) => new(code, message);

    // Wire shapes of schema 0.1-experimental, named exactly as Kayal's package writes them (snake_case).
    record ManifestItem(string? path, long bytes, string? sha256);
    record EventsDoc(string? schema_version, ModelItem? model, VideoItem? video, SummaryItem? summary, ConfigItem? configuration, List<EventItem?>? events);
    record ModelItem(string? name, string? version, string? sha256);
    record VideoItem(string? path, string? sha256, string? source_sha256, double fps, int frame_count, double duration_seconds);
    record SummaryItem(int raw_detections, int associated_detections, int unassigned_detections, int highlight_events,
        JsonElement? confirmed_unique_objects, JsonElement? confirmed_breeding_sites);
    record ConfigItem(double detection_confidence, double nms_iou, int event_gap_tolerance_frames);
    record EventItem(string? event_id, string? candidate_id, int track_id, int first_frame, int last_frame, double start_time_seconds,
        double end_time_seconds, double seek_time_seconds, int detection_count, Dictionary<string, int>? observed_classes,
        double maximum_confidence, double mean_confidence, List<long>? raw_detection_ids, List<string>? review_flags,
        string? review_status, string? review_category, JsonElement? confirmed_breeding_site, RepItem? representative_detection, EvidenceSet? evidence);
    record RepItem(long raw_detection_id);
    record EvidenceSet(EvidenceItem? original_image, EvidenceItem? annotated_image, EvidenceItem? cropped_image);
    record EvidenceItem(string? path, string? sha256);
}
