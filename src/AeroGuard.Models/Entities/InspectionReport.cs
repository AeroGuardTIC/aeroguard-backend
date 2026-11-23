using AeroGuard.Models.Enums;

namespace AeroGuard.Models.Entities;

/// <summary>
/// One immutable Inspection report version (S10 §10.3/§10.6) of one mission, covering all its flights (V1, Thikal 2026-11-21).
/// The PDF is stored privately; SourceJson freezes what was included. A later review creates a new version, never an edit.
/// </summary>
public class InspectionReport
{
    public Guid Id { get; set; }
    public Guid MissionId { get; set; }
    public Guid OrganizationUnitId { get; set; }
    public int VersionNo { get; set; }
    public required string Code { get; set; }
    public ReportKind Kind { get; set; }
    public Guid CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public required string StorageKey { get; set; }
    public long SizeBytes { get; set; }
    public required byte[] Sha256 { get; set; }

    /// <summary>True when any included AI result is MOCK (synthetic): the PDF carries a MOCK watermark on every page.</summary>
    public bool ContainsMock { get; set; }
    public required string SourceJson { get; set; }
}
