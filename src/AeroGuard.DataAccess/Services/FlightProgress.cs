using AeroGuard.Business.Review;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AeroGuard.DataAccess.Services;

/// <summary>
/// Keeps the D13 flight state in step with its evidence (OPS-G19: system-derived). Called after the change that
/// triggered it has committed, in its own short transaction, so it never holds the caller's locks.
/// </summary>
public class FlightProgress(AeroGuardDbContext db, TimeProvider clock, ILogger<FlightProgress> log, Microsoft.Extensions.Options.IOptions<AeroGuard.Business.Analysis.AiInferenceOptions> ai)
{
    public async Task RecalculateAsync(Guid flightId, Guid actorId, CancellationToken ct = default)
    {
        OperationalAuditEvent? audit = null;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // One recalculation per flight at a time; each one then reads everything committed before it.
            await db.Database.ExecuteSqlAsync($@"DECLARE @r int;
EXEC @r = sp_getapplock @Resource = {"flight-progress:" + flightId}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
IF @r < 0 THROW 50001, 'flight-progress lock not granted', 1;", ct);

            var flight = await (from f in db.Flights join m in db.Missions on f.MissionId equals m.Id
                                where f.Id == flightId
                                select new { f.State, f.MissionId, f.Code, MissionCode = m.Code, m.OrganizationUnitId, Owner = m.CreatedByUserId }).AsNoTracking().SingleOrDefaultAsync(ct);
            if (flight is null || flight.State == FlightState.Completed)
                return;
            var ev = (await FlightEvidence.LoadAsync(db, [flightId], ct, ai.Value.ReviewConfidenceThreshold))[flightId];
            var target = ReviewCoverage.DeriveFlightState(flight.State, ev.MediaCount > 0, ev.AllAnalysed, ev.AllReviewed);
            if (target == flight.State)
                return;

            var now = clock.GetUtcNow().UtcDateTime;
            // Compare-and-set: a manual Reviewed→Completed that committed meanwhile wins.
            var changed = await db.Flights.Where(f => f.Id == flightId && f.State == flight.State).ExecuteUpdateAsync(s => s
                .SetProperty(f => f.State, target).SetProperty(f => f.StateChangedAtUtc, now).SetProperty(f => f.UpdatedAtUtc, now), ct);
            if (changed != 1)
                return;
            audit = new OperationalAuditEvent
            {
                OrganizationUnitId = flight.OrganizationUnitId, MissionId = flight.MissionId, FlightId = flightId,
                Action = "FLIGHT_STATE_DERIVED", ActorUserId = actorId, Detail = $"{flight.State}->{target}", OccurredAtUtc = now,
            };
            db.OperationalAuditEvents.Add(audit);
            if (target == FlightState.Reviewed)
                Notifier.Add(db, [flight.Owner], "FLIGHT", $"Flight {flight.Code} is fully reviewed and can be marked completed.",
                    $"/missions/{flight.MissionCode}/flights", flight.MissionId, now);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The triggering change is already committed; a stale state is corrected by the next trigger.
            if (audit is not null)
                db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList().ForEach(e => e.State = EntityState.Detached);
            log.LogError(ex, "Flight state recalculation failed for flight {FlightId}", flightId);
        }
    }

    /// <summary>Flights that got evidence before states were derived (2026-11-21) are still Planned: bring them up to date once.</summary>
    public async Task<int> BackfillAsync(CancellationToken ct = default)
    {
        var stale = await db.Flights.Where(f => f.State == FlightState.Planned && db.MediaAssets.Any(a => a.FlightId == f.Id))
            .Select(f => new { f.Id, f.CreatedByUserId }).ToListAsync(ct);
        foreach (var f in stale)
            await RecalculateAsync(f.Id, f.CreatedByUserId, ct);
        return stale.Count;
    }
}
