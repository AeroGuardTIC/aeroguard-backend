namespace AeroGuard.Models.Constants;

/// <summary>
/// Technical role keys persisted in the new AeroGuard schema.
/// Values follow B1 v1.2 D-01 and S05 R3 (technical "SPH" key preserved; "SPHI – Supervising
/// Public Health Inspector" is display text only). Do not rename without an approved migration.
/// </summary>
public static class RoleKeys
{
    public const string SuperAdmin = "SUPER_ADMIN";
    public const string Sphi = "SPH";
    public const string Phi = "PHI";

    public static readonly IReadOnlyList<string> All = [SuperAdmin, Sphi, Phi];
}
