namespace AeroGuard.Models.Entities;

/// <summary>MOH office / team boundary used for data isolation (ABI-M1: MOH-office-only V1).</summary>
public class OrganizationUnit
{
    public Guid Id { get; set; }
    public required string Code { get; set; }
    public required string Name { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
