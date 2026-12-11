namespace AeroGuard.Models.Entities;

/// <summary>
/// C06: one immutable, versioned analytics PDF of one mission (separate from the Inspection report). SourceJson is the canonical
/// analytics snapshot; SnapshotSha256 is its hash, so the content can be re-verified. A later run creates a new version, never an edit.
/// </summary>
public class AnalyticsReport
{
    public Guid Id { get; set; }
    public Guid MissionId { get; set; }
    public Guid OrganizationUnitId { get; set; }
    public int VersionNo { get; set; }
    public required string Code { get; set; }
    public required string TemplateId { get; set; }
    public Guid CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public required string StorageKey { get; set; }
    public long SizeBytes { get; set; }
    /// <summary>SHA-256 of the stored PDF bytes.</summary>
    public required byte[] Sha256 { get; set; }
    /// <summary>Lower-case hex SHA-256 of SourceJson.</summary>
    public required string SnapshotSha256 { get; set; }
    public bool ContainsMock { get; set; }
    public required string SourceJson { get; set; }
}
