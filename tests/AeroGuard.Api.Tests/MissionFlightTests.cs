using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Missions;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Enums;
using AeroGuard.Models.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AeroGuard.Api.Tests;

/// <summary>BE-2 missions and flights against the real SQL Server database (synthetic, test-owned data).</summary>
public class MissionFlightTests(AeroGuardApiFactory factory) : IClassFixture<AeroGuardApiFactory>
{
    private sealed record MissionPage(List<MissionDto> Items, int Page, int PageSize, int TotalCount);

    private readonly HttpClient _client = factory.NewClient();

    private async Task<Session> LoginAsync(TestUser user)
    {
        var (_, session) = await Session.LoginAsync(_client, user.PublicUid, user.Password);
        return session!;
    }

    private async Task<HttpResponseMessage> SendAsync(Session s, HttpMethod method, string url, object? body = null, string? idempotencyKey = null)
    {
        var request = s.Request(method, url, body);
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await _client.SendAsync(request);
    }

    private static object NewMission(string? name = null, string? date = null) =>
        new { name = name ?? AeroGuardApiFactory.UniqueName("Synthetic drain survey"), locationName = "Synthetic ward 3",
              missionDate = date ?? AeroGuardApiFactory.FutureMissionDate, notes = "test-owned" };

    private async Task<MissionDto> CreateMissionAsync(Session s, string? name = null)
    {
        var response = await SendAsync(s, HttpMethod.Post, "/api/v1/missions", NewMission(name));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MissionDto>())!;
    }

    private async Task<MissionDto> TransitionAsync(Session s, MissionDto m, string target, string? reason = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{m.Code}/transitions",
            new { targetState = target, reason, expectedVersion = m.Version });
        Assert.Equal(expected, response.StatusCode);
        return response.IsSuccessStatusCode ? (await response.Content.ReadFromJsonAsync<MissionDto>())! : m;
    }

    private async Task<MissionDto> GetMissionAsync(Session s, string code) =>
        (await (await SendAsync(s, HttpMethod.Get, $"/api/v1/missions/{code}")).Content.ReadFromJsonAsync<MissionDto>())!;

    private async Task<FlightDto> CreateFlightAsync(Session s, string missionCode)
    {
        var response = await SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{missionCode}/flights", new { notes = "planned" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<FlightDto>())!;
    }

    [Fact]
    public async Task Phi_creates_mission_with_server_generated_code_creator_unit_and_draft_state()
    {
        await factory.EnsureSeededAsync();
        var phi = await factory.CreateUserAsync(RoleKeys.Phi);
        var s = await LoginAsync(phi);

        var mission = await CreateMissionAsync(s);

        Assert.True(OperationalCodes.IsMissionCode(mission.Code));
        Assert.Equal("Draft", mission.State);
        Assert.Equal(phi.PublicUid, mission.CreatedByPublicUid);
        Assert.Equal(AeroGuardApiFactory.Unit, mission.OrganizationUnitCode);
        Assert.True(mission.IsOwner);
        Assert.Equal(0, mission.FlightCount);
    }

    [Fact]
    public async Task Sphi_creates_and_owns_a_top_level_mission_in_its_unit_and_adds_a_flight() // C-01
    {
        await factory.EnsureSeededAsync();
        var sphiUser = await factory.CreateUserAsync(RoleKeys.Sphi);
        var sphi = await LoginAsync(sphiUser);

        var mission = await CreateMissionAsync(sphi);

        Assert.Equal("Draft", mission.State);
        Assert.Equal(sphiUser.PublicUid, mission.CreatedByPublicUid);
        Assert.Equal(AeroGuardApiFactory.Unit, mission.OrganizationUnitCode);
        Assert.True(mission.IsOwner);
        var active = await TransitionAsync(sphi, mission, "Active");
        await CreateFlightAsync(sphi, active.Code);
        Assert.Equal(1, (await GetMissionAsync(sphi, mission.Code)).FlightCount);
    }

    [Fact]
    public async Task Super_admin_cannot_create_missions_and_has_no_operational_access()
    {
        await factory.EnsureSeededAsync();
        var sa = await LoginAsync(await factory.CreateUserAsync(RoleKeys.SuperAdmin));

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(sa, HttpMethod.Post, "/api/v1/missions", NewMission())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(sa, HttpMethod.Get, "/api/v1/missions")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/v1/missions")).StatusCode);
    }

    [Fact]
    public async Task Invalid_input_returns_400_problem()
    {
        await factory.EnsureSeededAsync();
        var s = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Phi));

        var missingName = await SendAsync(s, HttpMethod.Post, "/api/v1/missions", new { locationName = "x", missionDate = "2026-11-10" });
        var badDate = await SendAsync(s, HttpMethod.Post, "/api/v1/missions", new { name = "x", locationName = "x", missionDate = "1999-01-01" });
        var badPage = await SendAsync(s, HttpMethod.Get, "/api/v1/missions?pageSize=7");
        var badKey = await SendAsync(s, HttpMethod.Post, "/api/v1/missions", NewMission(), idempotencyKey: "bad key!");

        foreach (var r in new[] { missingName, badDate, badPage, badKey })
        {
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal("VALIDATION_FAILED", await AuthEndpointTests.CodeAsync(r));
        }
    }

    [Fact]
    public async Task Moh_and_mission_isolation_hide_other_units_and_other_owners_with_404()
    {
        await factory.EnsureSeededAsync();
        var otherUnit = await factory.CreateUnitAsync();
        var owner = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Phi));
        var samePhi = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Phi));
        var sameSphi = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Sphi));
        var foreignSphi = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Sphi, unitCode: otherUnit));
        var mission = await CreateMissionAsync(owner);

        // Supervising SPHI of the same unit sees it; a foreign unit SPHI and a non-owner PHI get the unknown-ID 404.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(sameSphi, HttpMethod.Get, $"/api/v1/missions/{mission.Code}")).StatusCode);
        foreach (var outsider in new[] { foreignSphi, samePhi })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(outsider, HttpMethod.Get, $"/api/v1/missions/{mission.Code}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(outsider, HttpMethod.Patch, $"/api/v1/missions/{mission.Code}",
                new { name = "hijack", locationName = "x", missionDate = "2026-11-10", expectedVersion = mission.Version })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(outsider, HttpMethod.Get, $"/api/v1/missions/{mission.Code}/flights")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(foreignSphi, HttpMethod.Get, "/api/v1/missions/AG-M-999999999")).StatusCode);

        var foreignList = await (await SendAsync(foreignSphi, HttpMethod.Get, "/api/v1/missions?pageSize=100")).Content.ReadFromJsonAsync<MissionPage>();
        Assert.DoesNotContain(foreignList!.Items, m => m.Code == mission.Code);
        var peerList = await (await SendAsync(samePhi, HttpMethod.Get, $"/api/v1/missions?search={mission.Code}")).Content.ReadFromJsonAsync<MissionPage>();
        Assert.Equal(0, peerList!.TotalCount);
        var sphiList = await (await SendAsync(sameSphi, HttpMethod.Get, $"/api/v1/missions?search={mission.Code}")).Content.ReadFromJsonAsync<MissionPage>();
        Assert.Single(sphiList!.Items);
    }

    [Fact]
    public async Task Lifecycle_follows_D13_D60_D61_rules()
    {
        await factory.EnsureSeededAsync();
        var owner = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Phi));
        var sphi = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Sphi));
        var mission = await CreateMissionAsync(owner);

        // Flights only on an Active mission.
        var early = await SendAsync(owner, HttpMethod.Post, $"/api/v1/missions/{mission.Code}/flights", new { notes = "x" });
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Equal("INVALID_STATE", await AuthEndpointTests.CodeAsync(early));

        mission = await TransitionAsync(owner, mission, "Active");
        var flight = await CreateFlightAsync(owner, mission.Code);
        Assert.Equal($"{mission.Code}-F01", flight.Code);
        Assert.Equal("Planned", flight.State);
        Assert.Null(flight.CapturedAtUtc); // never fabricated

        // Evidence-driven flight edges are not user transitions (OPS-G19).
        var manual = await SendAsync(owner, HttpMethod.Post, $"/api/v1/flights/{flight.Code}/transitions",
            new { targetState = "Uploaded", expectedVersion = flight.Version });
        Assert.Equal("INVALID_STATE", await AuthEndpointTests.CodeAsync(manual));

        // Completion checklist: all flights must be Completed.
        mission = await GetMissionAsync(owner, mission.Code);
        await TransitionAsync(owner, mission, "Completed", expected: HttpStatusCode.Conflict);

        await factory.SetFlightStateAsync(flight.Code, FlightState.Reviewed);
        flight = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/flights/{flight.Code}")).Content.ReadFromJsonAsync<FlightDto>())!;
        // A stored Reviewed without reviewed evidence is refused: completion re-checks the evidence itself.
        // (Completion with real evidence: FlightProgressTests.)
        var completeFlight = await SendAsync(owner, HttpMethod.Post, $"/api/v1/flights/{flight.Code}/transitions",
            new { targetState = "Completed", expectedVersion = flight.Version });
        Assert.Equal("INVALID_STATE", await AuthEndpointTests.CodeAsync(completeFlight));
        await factory.SetFlightStateAsync(flight.Code, FlightState.Completed);
        flight = (await (await SendAsync(owner, HttpMethod.Get, $"/api/v1/flights/{flight.Code}")).Content.ReadFromJsonAsync<FlightDto>())!;

        mission = await TransitionAsync(owner, await GetMissionAsync(owner, mission.Code), "Completed");

        // D61: no flight reopen while the parent is Completed; completed mission is read-only.
        var reopenFlight = await SendAsync(owner, HttpMethod.Post, $"/api/v1/flights/{flight.Code}/transitions",
            new { targetState = "Reviewed", reason = "recheck", expectedVersion = flight.Version });
        Assert.Equal("INVALID_STATE", await AuthEndpointTests.CodeAsync(reopenFlight));
        var editCompleted = await SendAsync(owner, HttpMethod.Patch, $"/api/v1/missions/{mission.Code}",
            new { name = "x", locationName = "x", missionDate = "2026-11-10", expectedVersion = mission.Version });
        Assert.Equal("INVALID_STATE", await AuthEndpointTests.CodeAsync(editCompleted));

        // D60: reopen needs a reason, then the flight can be reopened under an Active parent.
        await TransitionAsync(owner, mission, "Active", expected: HttpStatusCode.BadRequest);
        mission = await TransitionAsync(owner, mission, "Active", reason: "Additional evidence required");
        var reopened = await SendAsync(owner, HttpMethod.Post, $"/api/v1/flights/{flight.Code}/transitions",
            new { targetState = "Reviewed", reason = "recheck", expectedVersion = flight.Version });
        Assert.Equal(HttpStatusCode.OK, reopened.StatusCode);
        flight = (await reopened.Content.ReadFromJsonAsync<FlightDto>())!;
        // The reopened state is re-derived from evidence (OPS-G19); this flight has none, so it is Planned again.
        Assert.Equal("Planned", flight.State);
        await factory.SetFlightStateAsync(flight.Code, FlightState.Completed);

        // Archive is a SPHI decision; owner cannot execute it.
        mission = await TransitionAsync(owner, await GetMissionAsync(owner, mission.Code), "Completed");
        await TransitionAsync(owner, mission, "Archived", reason: "done", expected: HttpStatusCode.Forbidden);
        mission = await TransitionAsync(sphi, mission, "Archived", reason: "Mission closed by supervisor");
        Assert.Equal("Archived", mission.State);
        await TransitionAsync(sphi, mission, "Active", reason: "restore", expected: HttpStatusCode.Conflict); // restore undecided
    }

    [Fact]
    public async Task Concurrent_updates_with_the_same_version_have_one_winner_and_a_409_with_current_version()
    {
        await factory.EnsureSeededAsync();
        var s = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Phi));
        var mission = await CreateMissionAsync(s);

        var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(i =>
            SendAsync(s, HttpMethod.Patch, $"/api/v1/missions/{mission.Code}",
                new { name = AeroGuardApiFactory.UniqueName($"Edit {i}"), locationName = "Ward", missionDate = "2026-11-11", expectedVersion = mission.Version })));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        var loser = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal("VERSION_CONFLICT", await AuthEndpointTests.CodeAsync(loser));
        var problem = System.Text.Json.JsonDocument.Parse(await loser.Content.ReadAsStringAsync()).RootElement;
        var current = await GetMissionAsync(s, mission.Code);
        Assert.Equal(current.Version, problem.GetProperty("currentVersion").GetString());
        Assert.NotEqual(mission.Version, current.Version);
    }

    [Fact]
    public async Task Concurrent_flight_creation_allocates_unique_sequential_flight_numbers()
    {
        await factory.EnsureSeededAsync();
        var s = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Phi));
        var mission = await TransitionAsync(s, await CreateMissionAsync(s), "Active");

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{mission.Code}/flights", new { notes = "parallel" })));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        var codes = (await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<FlightDto>()))).Select(f => f!.FlightNo).OrderBy(n => n).ToList();
        Assert.Equal(Enumerable.Range(1, 10), codes);
    }

    [Fact]
    public async Task Idempotency_key_replays_same_request_and_rejects_a_different_one()
    {
        await factory.EnsureSeededAsync();
        var s = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Phi));
        var key = $"k-{Guid.NewGuid():N}";
        var name = AeroGuardApiFactory.UniqueName("Idempotent mission");

        var first = await SendAsync(s, HttpMethod.Post, "/api/v1/missions", NewMission(name), key);
        var replay = await SendAsync(s, HttpMethod.Post, "/api/v1/missions", NewMission(name), key);
        var different = await SendAsync(s, HttpMethod.Post, "/api/v1/missions", NewMission(AeroGuardApiFactory.UniqueName("Different body")), key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal((await first.Content.ReadFromJsonAsync<MissionDto>())!.Code, (await replay.Content.ReadFromJsonAsync<MissionDto>())!.Code);
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
        Assert.Equal("IDEMPOTENCY_CONFLICT", await AuthEndpointTests.CodeAsync(different));

        // Concurrent duplicates with one key create exactly one mission.
        var raceKey = $"r-{Guid.NewGuid():N}";
        var raceName = AeroGuardApiFactory.UniqueName("Race mission"); // same key + same name: replayed, never a duplicate-name 409
        var race = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            SendAsync(s, HttpMethod.Post, "/api/v1/missions", NewMission(raceName), raceKey)));
        Assert.All(race, r => Assert.True(r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK));
        var raceCodes = (await Task.WhenAll(race.Select(r => r.Content.ReadFromJsonAsync<MissionDto>()))).Select(m => m!.Code).Distinct().ToList();
        Assert.Single(raceCodes);
    }

    [Fact]
    public async Task Mission_completion_racing_flight_creation_never_leaves_an_open_flight_in_a_completed_mission()
    {
        await factory.EnsureSeededAsync();
        var s = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Phi));
        var mission = await TransitionAsync(s, await CreateMissionAsync(s), "Active");
        var flight = await CreateFlightAsync(s, mission.Code);
        await factory.SetFlightStateAsync(flight.Code, FlightState.Completed);
        mission = await GetMissionAsync(s, mission.Code);

        await Task.WhenAll(
            SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{mission.Code}/transitions", new { targetState = "Completed", expectedVersion = mission.Version }),
            SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{mission.Code}/flights", new { notes = "late flight" }));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        var stored = await db.Missions.SingleAsync(m => m.Code == mission.Code);
        var openFlights = await db.Flights.CountAsync(f => f.MissionId == stored.Id && f.State != FlightState.Completed);
        Assert.False(stored.State == MissionState.Completed && openFlights > 0, "Completed mission must not contain open flights (OPS-23).");
    }

    [Fact]
    public async Task Changes_write_append_only_operational_audit_in_the_same_transaction()
    {
        await factory.EnsureSeededAsync();
        var s = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Phi));
        var mission = await TransitionAsync(s, await CreateMissionAsync(s), "Active");
        await CreateFlightAsync(s, mission.Code);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        var missionId = await db.Missions.Where(m => m.Code == mission.Code).Select(m => m.Id).SingleAsync();
        var actions = await db.OperationalAuditEvents.Where(e => e.MissionId == missionId).OrderBy(e => e.Id).Select(e => e.Action).ToListAsync();
        Assert.Equal(["MISSION_CREATED", "MISSION_STATE_CHANGED", "FLIGHT_CREATED"], actions);

        var delete = await Assert.ThrowsAnyAsync<Exception>(() =>
            db.Database.ExecuteSqlAsync($"DELETE FROM dbo.OperationalAuditEvents WHERE MissionId = {missionId}"));
        Assert.Contains("append-only", delete.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- 24 Nov 2026, Abi's approved UI/UX items 6-8 ----

    private static string SriLankaToday() => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330)).ToString("yyyy-MM-dd");

    [Fact]
    public async Task New_mission_date_must_be_today_or_later_in_Sri_Lanka_but_old_missions_stay_editable()
    {
        await factory.EnsureSeededAsync();
        var s = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Phi));
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330).AddDays(-1)).ToString("yyyy-MM-dd");

        var past = await SendAsync(s, HttpMethod.Post, "/api/v1/missions", NewMission(date: yesterday));
        Assert.Equal(HttpStatusCode.BadRequest, past.StatusCode);
        Assert.Equal("VALIDATION_FAILED", await AuthEndpointTests.CodeAsync(past));
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(s, HttpMethod.Post, "/api/v1/missions", NewMission(date: SriLankaToday()))).StatusCode);

        // A mission whose date is already history can still be edited, keeping that date.
        var mission = await CreateMissionAsync(s);
        await factory.SetMissionLegacyAsync(mission.Code, date: new DateOnly(2026, 11, 1));
        mission = await GetMissionAsync(s, mission.Code);
        var edit = await SendAsync(s, HttpMethod.Patch, $"/api/v1/missions/{mission.Code}",
            new { name = mission.Name, locationName = "Ward 9", missionDate = "2026-11-01", notes = "edited later", expectedVersion = mission.Version });
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        Assert.Equal(new DateOnly(2026, 11, 1), (await edit.Content.ReadFromJsonAsync<MissionDto>())!.MissionDate);
    }

    [Fact]
    public async Task Mission_names_are_unique_system_wide_ignoring_case_and_extra_spaces_on_create_and_rename()
    {
        await factory.EnsureSeededAsync();
        var otherUnit = await factory.CreateUnitAsync();
        var owner = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Phi));
        var stranger = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Phi, unitCode: otherUnit));
        var name = AeroGuardApiFactory.UniqueName("Canal survey");
        var first = await CreateMissionAsync(owner, "  " + name.Replace(" ", "   ") + " ");
        Assert.Equal(name, first.Name); // stored trimmed, inner spaces collapsed

        // Another unit, other case, extra spaces: still the same name.
        var dup = await SendAsync(stranger, HttpMethod.Post, "/api/v1/missions", NewMission(" " + name.ToUpperInvariant().Replace(" ", "  ")));
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
        Assert.Equal("CONFLICT", await AuthEndpointTests.CodeAsync(dup));

        // Archived missions count too.
        await factory.SetMissionStateAsync(first.Code, MissionState.Archived);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(owner, HttpMethod.Post, "/api/v1/missions", NewMission(name))).StatusCode);

        // Rename onto a taken name is refused; a case-only change of the own name is allowed.
        var second = await CreateMissionAsync(owner);
        var rename = await SendAsync(owner, HttpMethod.Patch, $"/api/v1/missions/{second.Code}",
            new { name = name.ToLowerInvariant(), locationName = "x", missionDate = second.MissionDate, expectedVersion = second.Version });
        Assert.Equal(HttpStatusCode.Conflict, rename.StatusCode);
        Assert.Equal("CONFLICT", await AuthEndpointTests.CodeAsync(rename));
        var recase = await SendAsync(owner, HttpMethod.Patch, $"/api/v1/missions/{second.Code}",
            new { name = second.Name.ToUpperInvariant(), locationName = "x", missionDate = second.MissionDate, expectedVersion = second.Version });
        Assert.Equal(HttpStatusCode.OK, recase.StatusCode);

        // A legacy duplicate (created before the rule) keeps its data and stays editable under its own name.
        var legacy = await CreateMissionAsync(owner);
        await factory.SetMissionLegacyAsync(legacy.Code, name: name);
        legacy = await GetMissionAsync(owner, legacy.Code);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, HttpMethod.Patch, $"/api/v1/missions/{legacy.Code}",
            new { name = legacy.Name, locationName = "Legacy ward", missionDate = legacy.MissionDate, expectedVersion = legacy.Version })).StatusCode);
    }

    [Fact]
    public async Task Flight_name_is_optional_trimmed_limited_to_100_and_may_repeat()
    {
        await factory.EnsureSeededAsync();
        var s = await LoginAsync(await factory.CreateUserAsync(RoleKeys.Phi));
        var mission = await TransitionAsync(s, await CreateMissionAsync(s), "Active");
        async Task<HttpResponseMessage> Create(object body) => await SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{mission.Code}/flights", body);

        var named = await Create(new { name = "  Morning canal run ", notes = "n" });
        var again = await Create(new { name = "Morning canal run" });
        var unnamed = await Create(new { notes = "no name" });
        var tooLong = await Create(new { name = new string('x', 101) });

        Assert.Equal(HttpStatusCode.Created, named.StatusCode);
        Assert.Equal(HttpStatusCode.Created, again.StatusCode); // duplicate flight names are allowed
        Assert.Equal(HttpStatusCode.Created, unnamed.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        var flights = (await (await SendAsync(s, HttpMethod.Get, $"/api/v1/missions/{mission.Code}/flights")).Content.ReadFromJsonAsync<List<FlightDto>>())!;
        Assert.Equal(["Morning canal run", "Morning canal run", null], flights.Select(f => f.Name));
        Assert.Equal(3, flights.Select(f => f.Code).Distinct().Count()); // the code stays the unique identity

        // The details PATCH sets the name like the notes.
        var f1 = flights[0];
        var patched = await SendAsync(s, HttpMethod.Patch, $"/api/v1/flights/{f1.Code}", new { name = "Evening run", notes = "n", expectedVersion = f1.Version });
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        Assert.Equal("Evening run", (await patched.Content.ReadFromJsonAsync<FlightDto>())!.Name);
    }
}
