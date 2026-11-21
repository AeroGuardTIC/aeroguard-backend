using AeroGuard.Business.Common;
using AeroGuard.Business.Missions;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using AeroGuard.Models.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AeroGuard.DataAccess.Services;

/// <summary>
/// S06 §06.3 mission sharing: the owner or supervising SPHI grants Editor/Viewer to an active PHI of the mission's unit.
/// Cross-unit sharing is impossible; Editor/Viewer can never share or revoke (D15). Every change is audited.
/// </summary>
public class ShareService(AeroGuardDbContext db, TimeProvider clock) : IShareService
{
    public async Task<ServiceResult<IReadOnlyList<ShareRowDto>>> ListAsync(Guid actorId, string missionCode, CancellationToken ct = default)
    {
        var (_, mission, _, fail) = await LoadAsync<IReadOnlyList<ShareRowDto>>(actorId, missionCode, manage: false, ct);
        if (fail is not null)
            return fail;
        var owner = await db.Users.Where(u => u.Id == mission!.CreatedByUserId).Select(u => new ShareRowDto(u.PublicUid, u.FullName, "OWNER", "ACTIVE")).SingleAsync(ct);
        var grants = await (from s in db.MissionShares
                            join u in db.Users on s.UserId equals u.Id
                            where s.MissionId == mission!.Id && s.RevokedAtUtc == null
                            orderby u.PublicUid
                            select new { u.PublicUid, u.FullName, s.Grant, u.AccountStatus }).ToListAsync(ct);
        return ServiceResult<IReadOnlyList<ShareRowDto>>.Ok([owner, .. grants.Select(g =>
            new ShareRowDto(g.PublicUid, g.FullName, g.Grant.ToString().ToUpperInvariant(), g.AccountStatus == AccountStatus.Active ? "ACTIVE" : "DISABLED"))]);
    }

    public async Task<ServiceResult<IReadOnlyList<ShareCandidateDto>>> CandidatesAsync(Guid actorId, string missionCode, CancellationToken ct = default)
    {
        var (_, mission, _, fail) = await LoadAsync<IReadOnlyList<ShareCandidateDto>>(actorId, missionCode, manage: true, ct);
        if (fail is not null)
            return fail;
        var rows = await Phis(mission!).OrderBy(u => u.PublicUid).Select(u => new ShareCandidateDto(u.PublicUid, u.FullName)).ToListAsync(ct);
        return ServiceResult<IReadOnlyList<ShareCandidateDto>>.Ok(rows);
    }

    public async Task<ServiceResult<ShareRowDto>> GrantAsync(Guid actorId, string missionCode, string? uid, string? grant, CancellationToken ct = default)
    {
        ShareGrant? g = grant?.Trim().ToUpperInvariant() switch { "EDITOR" => ShareGrant.Editor, "VIEWER" => ShareGrant.Viewer, _ => null };
        if (g is null)
            return ServiceResult<ShareRowDto>.Fail(ServiceError.Validation, "grant must be EDITOR or VIEWER.");
        var (actor, mission, _, fail) = await LoadAsync<ShareRowDto>(actorId, missionCode, manage: true, ct);
        if (fail is not null)
            return fail;
        if (mission!.State == MissionState.Archived)
            return ServiceResult<ShareRowDto>.Fail(ServiceError.InvalidState, "An archived mission cannot be shared.");
        var target = PublicUid.IsValid(uid) ? await Phis(mission).SingleOrDefaultAsync(u => u.PublicUid == uid, ct) : null;
        if (target is null)
            return ServiceResult<ShareRowDto>.Fail(ServiceError.Validation, "Choose an active PHI of this mission's unit (not the owner).");

        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"UPDATE dbo.MissionFlightCounters SET LastFlightNo = LastFlightNo WHERE MissionId = {mission.Id}", ct);
        var current = await db.MissionShares.SingleOrDefaultAsync(s => s.MissionId == mission.Id && s.UserId == target.Id && s.RevokedAtUtc == null, ct);
        if (current?.Grant == g)
            return ServiceResult<ShareRowDto>.Fail(ServiceError.InvalidState, $"{target.PublicUid} is already a {g.Value.ToString().ToUpperInvariant()}.");
        if (current is not null)
        {
            // Upgrade/downgrade: close the old grant and open a new one, so the history shows both.
            current.RevokedAtUtc = now;
            current.RevokedByUserId = actor!.Id;
            await db.SaveChangesAsync(ct);
        }
        db.MissionShares.Add(new MissionShare
        {
            Id = Guid.NewGuid(), MissionId = mission.Id, UserId = target.Id, Grant = g.Value, GrantedByUserId = actor!.Id, GrantedAtUtc = now,
        });
        var wire = g.Value.ToString().ToUpperInvariant();
        Audit(mission, current is null ? "MISSION_SHARED" : "MISSION_SHARE_CHANGED", actor.Id, $"{target.PublicUid} {wire}", now);
        Notifier.Add(db, [target.Id], "MISSION", $"Mission {mission.Code} was shared with you as {wire}.", $"/missions/{mission.Code}", mission.Id, now);
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return ServiceResult<ShareRowDto>.Fail(ServiceError.Conflict, "This grant changed at the same time. Reload and retry.");
        }
        return ServiceResult<ShareRowDto>.Ok(new ShareRowDto(target.PublicUid, target.FullName, wire, "ACTIVE"));
    }

    public async Task<ServiceResult> RevokeAsync(Guid actorId, string missionCode, string uid, CancellationToken ct = default)
    {
        var (actor, mission, _, fail) = await LoadAsync<object>(actorId, missionCode, manage: true, ct);
        if (fail is not null)
            return ServiceResult.Fail(fail.Error, fail.Detail);
        var share = await (from s in db.MissionShares
                           join u in db.Users on s.UserId equals u.Id
                           where s.MissionId == mission!.Id && u.PublicUid == uid && s.RevokedAtUtc == null
                           select s).SingleOrDefaultAsync(ct);
        if (share is null)
            return ServiceResult.Fail(ServiceError.NotFound);
        var now = clock.GetUtcNow().UtcDateTime;
        share.RevokedAtUtc = now;
        share.RevokedByUserId = actor!.Id;
        Audit(mission!, "MISSION_SHARE_REVOKED", actor.Id, uid, now);
        // No mission link: the former grantee can no longer open it (and the row hides once the mission is invisible).
        Notifier.Add(db, [share.UserId], "MISSION", $"Your access to mission {mission!.Code} was removed.", "/missions", null, now);
        await db.SaveChangesAsync(ct);
        return ServiceResult.Ok();
    }

    /// <summary>Active PHIs of the mission's unit, excluding the owner: the only accounts a mission may be shared with.</summary>
    private IQueryable<Identity.ApplicationUser> Phis(Mission m) =>
        from u in db.Users
        join ur in db.UserRoles on u.Id equals ur.UserId
        join r in db.Roles on ur.RoleId equals r.Id
        where r.Name == RoleKeys.Phi && u.AccountStatus == AccountStatus.Active && u.OrganizationUnitId == m.OrganizationUnitId && u.Id != m.CreatedByUserId
        select u;

    private async Task<(OperationalActor?, Mission?, MissionAccess, ServiceResult<T>?)> LoadAsync<T>(Guid actorId, string code, bool manage, CancellationToken ct)
    {
        var actor = await OperationalScope.LoadActorAsync(db, actorId, ct);
        if (actor is null)
            return (null, null, MissionAccess.None, ServiceResult<T>.Fail(ServiceError.Forbidden));
        var mission = OperationalCodes.IsMissionCode(code)
            ? await OperationalScope.VisibleMissions(db, actor).AsNoTracking().SingleOrDefaultAsync(m => m.Code == code, ct)
            : null;
        if (mission is null)
            return (actor, null, MissionAccess.None, ServiceResult<T>.Fail(ServiceError.NotFound));
        var access = await OperationalScope.AccessAsync(db, actor, mission.Id, ct);
        return manage && !OperationalScope.CanManage(access)
            ? (actor, null, access, ServiceResult<T>.Fail(ServiceError.Forbidden))
            : (actor, mission, access, null);
    }

    private void Audit(Mission m, string action, Guid actorId, string detail, DateTime now) =>
        db.OperationalAuditEvents.Add(new OperationalAuditEvent
        {
            OrganizationUnitId = m.OrganizationUnitId, MissionId = m.Id, Action = action, ActorUserId = actorId, Detail = detail, OccurredAtUtc = now,
        });
}

/// <summary>Adds in-app notification rows to the caller's unit of work, so they commit with the change that caused them.</summary>
internal static class Notifier
{
    public static void Add(AeroGuardDbContext db, IEnumerable<Guid> recipients, string category, string text, string link, Guid? missionId, DateTime now)
    {
        foreach (var r in recipients.Distinct())
            db.Notifications.Add(new Notification
            {
                Id = Guid.NewGuid(), RecipientUserId = r, Category = category, Text = text.Length > 300 ? text[..300] : text,
                Link = link, MissionId = missionId, CreatedAtUtc = now,
            });
    }
}
