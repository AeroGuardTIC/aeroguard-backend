using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace AeroGuard.DataAccess.Services;

/// <summary>Authenticated operational actor: an active SPH or PHI with a current organization unit.</summary>
internal sealed record OperationalActor(Guid Id, string RoleKey, Guid UnitId)
{
    public bool IsSphi => RoleKey == RoleKeys.Sphi;
}

/// <summary>
/// Single source of operational visibility (S06 §06.1, S07 §07.1). PHI: own missions in its current unit
/// (a transferred PHI loses access). SPH: missions of its unit. SUPER_ADMIN and unit-less accounts: nothing.
/// </summary>
internal static class OperationalScope
{
    public static async Task<OperationalActor?> LoadActorAsync(AeroGuardDbContext db, Guid userId, CancellationToken ct)
    {
        var rows = await (from u in db.Users
                          where u.Id == userId && u.AccountStatus == AccountStatus.Active
                          join ur in db.UserRoles on u.Id equals ur.UserId
                          join r in db.Roles on ur.RoleId equals r.Id
                          select new { u.Id, Role = r.Name, u.OrganizationUnitId }).ToListAsync(ct);
        if (rows.Count != 1 || rows[0].OrganizationUnitId is null || rows[0].Role is not (RoleKeys.Phi or RoleKeys.Sphi))
            return null;
        return new OperationalActor(rows[0].Id, rows[0].Role!, rows[0].OrganizationUnitId!.Value);
    }

    public static IQueryable<Mission> VisibleMissions(AeroGuardDbContext db, OperationalActor a) => a.IsSphi
        ? db.Missions.Where(m => m.OrganizationUnitId == a.UnitId)
        : db.Missions.Where(m => m.CreatedByUserId == a.Id && m.OrganizationUnitId == a.UnitId);

    public static IQueryable<Flight> VisibleFlights(AeroGuardDbContext db, OperationalActor a) =>
        from f in db.Flights join m in VisibleMissions(db, a) on f.MissionId equals m.Id select f;
}
