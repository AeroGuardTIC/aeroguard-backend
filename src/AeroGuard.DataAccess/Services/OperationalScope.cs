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

/// <summary>The actor's relation to one mission (S06 §06.3). Viewer reads only; Editor edits evidence; Owner/Supervisor manage.</summary>
internal enum MissionAccess { None, Viewer, Editor, Owner, Supervisor }

/// <summary>
/// Single source of operational visibility (S06 §06.1, S07 §07.1). PHI: own missions plus missions currently shared with it,
/// both in its current unit (a transferred PHI loses access). SPH: missions of its unit. SUPER_ADMIN and unit-less accounts: nothing.
/// Visibility is READ access only: every write also checks <see cref="AccessAsync"/>.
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
        : db.Missions.Where(m => m.OrganizationUnitId == a.UnitId
                                 && (m.CreatedByUserId == a.Id
                                     || db.MissionShares.Any(s => s.MissionId == m.Id && s.UserId == a.Id && s.RevokedAtUtc == null)));

    public static IQueryable<Flight> VisibleFlights(AeroGuardDbContext db, OperationalActor a) =>
        from f in db.Flights join m in VisibleMissions(db, a) on f.MissionId equals m.Id select f;

    public static async Task<MissionAccess> AccessAsync(AeroGuardDbContext db, OperationalActor a, Guid missionId, CancellationToken ct)
    {
        var owner = await db.Missions.Where(m => m.Id == missionId && m.OrganizationUnitId == a.UnitId)
            .Select(m => (Guid?)m.CreatedByUserId).SingleOrDefaultAsync(ct);
        if (owner is null)
            return MissionAccess.None;
        if (a.IsSphi)
            return MissionAccess.Supervisor;
        if (owner == a.Id)
            return MissionAccess.Owner;
        var grant = await db.MissionShares.Where(s => s.MissionId == missionId && s.UserId == a.Id && s.RevokedAtUtc == null)
            .Select(s => (ShareGrant?)s.Grant).SingleOrDefaultAsync(ct);
        return grant switch { ShareGrant.Editor => MissionAccess.Editor, ShareGrant.Viewer => MissionAccess.Viewer, _ => MissionAccess.None };
    }

    /// <summary>Edit metadata, add/edit flights, upload, run AI, review (S06 §06.3–06.5): not a Viewer.</summary>
    public static bool CanEdit(MissionAccess x) => x is MissionAccess.Editor or MissionAccess.Owner or MissionAccess.Supervisor;

    /// <summary>Share, change mission/flight state, generate Inspection reports: Owner or supervising SPHI only.</summary>
    public static bool CanManage(MissionAccess x) => x is MissionAccess.Owner or MissionAccess.Supervisor;

    public static string Wire(MissionAccess x) => x.ToString().ToUpperInvariant();
}
