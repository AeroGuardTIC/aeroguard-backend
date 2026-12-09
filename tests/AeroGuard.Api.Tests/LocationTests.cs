using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Missions;
using AeroGuard.Models.Constants;

namespace AeroGuard.Api.Tests;

/// <summary>Migration #9 / D1 (Abi, 26 Nov) and C-03: structured mission location and flight site, never drone GPS.</summary>
public class LocationTests(AeroGuardApiFactory factory) : IClassFixture<AeroGuardApiFactory>
{
    private readonly HttpClient _client = factory.NewClient();

    // Nallur Kandaswamy Temple (the prototype's example) and points around it.
    private static readonly object Nallur = new { placeName = "Nallur Kandaswamy Temple", address = "Kovil Road, Nallur, Jaffna District", lat = 9.6745683m, lon = 80.029664m, source = "GEOCODER", osmRef = "W454472584", dataVersion = "photon-lk-2026-11-22" };
    private static readonly object NearPin = new { lat = 9.66m, lon = 80.01m, source = "MAP_PIN" };          // about 3 km away
    private static readonly object FarPin = new { lat = 9.39m, lon = 80.40m, source = "MAP_PIN" };           // Kilinochchi, about 50 km

    private async Task<Session> LoginAsync()
    {
        await factory.EnsureSeededAsync();
        var phi = await factory.CreateUserAsync(RoleKeys.Phi);
        var (_, session) = await Session.LoginAsync(_client, phi.PublicUid, phi.Password);
        return session!;
    }

    private Task<HttpResponseMessage> SendAsync(Session s, HttpMethod method, string url, object? body = null) => _client.SendAsync(s.Request(method, url, body));

    private static object NewMission(object? location) => new
    {
        name = AeroGuardApiFactory.UniqueName("Synthetic location survey"), locationName = "Synthetic ward 9",
        missionDate = AeroGuardApiFactory.FutureMissionDate, location,
    };

    private async Task<MissionDto> CreateAsync(Session s, object? location)
    {
        var r = await SendAsync(s, HttpMethod.Post, "/api/v1/missions", NewMission(location));
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<MissionDto>())!;
    }

    private async Task<MissionDto> PatchAsync(Session s, MissionDto m, object? location)
    {
        var r = await SendAsync(s, HttpMethod.Patch, $"/api/v1/missions/{m.Code}",
            new { name = m.Name, locationName = m.LocationName, missionDate = m.MissionDate.ToString("yyyy-MM-dd"), expectedVersion = m.Version, location });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<MissionDto>())!;
    }

    private async Task<MissionDto> ActivateAsync(Session s, MissionDto m)
    {
        var r = await SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{m.Code}/transitions", new { targetState = "Active", expectedVersion = m.Version });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<MissionDto>())!;
    }

    [Fact]
    public async Task A_mission_stores_a_chosen_place_and_without_one_reports_location_unavailable()
    {
        var s = await LoginAsync();

        var withPlace = await CreateAsync(s, Nallur);
        Assert.NotNull(withPlace.Location);
        Assert.Equal(9.674568m, withPlace.Location!.Lat);                 // stored as decimal(9,6)
        Assert.Equal(80.029664m, withPlace.Location.Lon);
        Assert.Equal("GEOCODER", withPlace.Location.Source);
        Assert.Equal("W454472584", withPlace.Location.OsmRef);
        Assert.Equal("Synthetic ward 9", withPlace.LocationName);         // the typed name is kept as before
        var read = (await (await SendAsync(s, HttpMethod.Get, $"/api/v1/missions/{withPlace.Code}")).Content.ReadFromJsonAsync<MissionDto>())!;
        Assert.Equal(withPlace.Location, read.Location);

        var withoutPlace = await CreateAsync(s, null);
        Assert.Null(withoutPlace.Location);                                // "Location unavailable": nothing is invented
    }

    [Theory]
    [InlineData(9.67, null, "MAP_PIN", null)]          // one coordinate only
    [InlineData(13.08, 80.27, "MAP_PIN", null)]        // Chennai: outside Sri Lanka
    [InlineData(9.67, 80.02, null, null)]              // a point needs a source
    [InlineData(9.67, 80.02, "GPS", null)]             // drone GPS is not a location source
    [InlineData(9.67, 80.02, "MAP_PIN", "W454472584")] // osmRef only for a geocoder result
    [InlineData(null, null, "MAP_PIN", null)]          // a source without a point
    public async Task Invalid_locations_are_refused_and_nothing_is_created(double? lat, double? lon, string? source, string? osmRef)
    {
        var s = await LoginAsync();
        var body = NewMission(new { lat = (decimal?)lat, lon = (decimal?)lon, source, osmRef });
        var r = await SendAsync(s, HttpMethod.Post, "/api/v1/missions", body);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("VALIDATION_FAILED", await AuthEndpointTests.CodeAsync(r));
    }

    [Fact]
    public async Task An_update_without_location_keeps_it_an_empty_location_clears_it_and_a_new_pin_replaces_it()
    {
        var s = await LoginAsync();
        var m = await CreateAsync(s, Nallur);

        m = await PatchAsync(s, m, null);                 // older clients send no location: unchanged
        Assert.Equal(9.674568m, m.Location!.Lat);

        m = await PatchAsync(s, m, NearPin);
        Assert.Equal(new LocationDto(null, null, 9.66m, 80.01m, "MAP_PIN", null, null), m.Location);

        m = await PatchAsync(s, m, new { });              // no coordinates: cleared
        Assert.Null(m.Location);
    }

    [Fact]
    public async Task A_flight_site_beyond_the_10_km_warning_radius_needs_a_recorded_reason_and_is_free_when_the_mission_has_none()
    {
        var s = await LoginAsync();
        var m = await ActivateAsync(s, await CreateAsync(s, Nallur));

        var near = await SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{m.Code}/flights", new { notes = "site near", site = NearPin });
        Assert.Equal(HttpStatusCode.Created, near.StatusCode);
        var flight = (await near.Content.ReadFromJsonAsync<FlightDto>())!;
        Assert.Equal(9.66m, flight.Site!.Lat);

        Assert.Null(flight.SiteOutsideKm);
        var far = await SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{m.Code}/flights", new { notes = "site far", site = FarPin });
        Assert.Equal(HttpStatusCode.BadRequest, far.StatusCode);
        Assert.Contains("SITE_OUTSIDE_MISSION_AREA", await far.Content.ReadAsStringAsync());
        var tooShort = await SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{m.Code}/flights", new { notes = "site far", site = FarPin, siteOverrideReason = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);

        // Abi: a configurable warning, overridden with a recorded reason (kept in the append-only audit log).
        var kept = await SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{m.Code}/flights",
            new { notes = "site far", site = FarPin, siteOverrideReason = "Breeding survey at the second ward, agreed with the MOH" });
        Assert.Equal(HttpStatusCode.Created, kept.StatusCode);
        var farFlight = (await kept.Content.ReadFromJsonAsync<FlightDto>())!;
        Assert.True(farFlight.SiteOutsideKm > 10);
        Assert.Equal("Breeding survey at the second ward, agreed with the MOH", farFlight.SiteOverrideReason);
        // Moving it back inside the radius clears the warning; the old reason stays only in the log.
        var back = await SendAsync(s, HttpMethod.Patch, $"/api/v1/flights/{farFlight.Code}", new { notes = "back", expectedVersion = farFlight.Version, site = NearPin });
        var inside = (await back.Content.ReadFromJsonAsync<FlightDto>())!;
        Assert.Equal((null, null), (inside.SiteOutsideKm, inside.SiteOverrideReason));

        var noSite = await SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{m.Code}/flights", new { notes = "no site" });
        Assert.Null((await noSite.Content.ReadFromJsonAsync<FlightDto>())!.Site);

        // Moving an existing flight's site far away is refused as well; omitting the site leaves it unchanged.
        var moveFar = await SendAsync(s, HttpMethod.Patch, $"/api/v1/flights/{flight.Code}", new { notes = "moved", expectedVersion = flight.Version, site = FarPin });
        Assert.Equal(HttpStatusCode.BadRequest, moveFar.StatusCode);
        var keep = await SendAsync(s, HttpMethod.Patch, $"/api/v1/flights/{flight.Code}", new { notes = "kept", expectedVersion = flight.Version });
        Assert.Equal(9.66m, (await keep.Content.ReadFromJsonAsync<FlightDto>())!.Site!.Lat);

        var unpinned = await ActivateAsync(s, await CreateAsync(s, null));
        var anywhere = await SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{unpinned.Code}/flights", new { notes = "far site", site = FarPin });
        Assert.Equal(HttpStatusCode.Created, anywhere.StatusCode);
    }

    [Fact]
    public async Task R11_inspection_radius_is_50_to_5000_m_in_50_m_steps_and_drives_the_site_warning()
    {
        var s = await LoginAsync();
        foreach (var bad in new[] { 0, 49, 75, 5050, -50 })
        {
            var r = await SendAsync(s, HttpMethod.Post, "/api/v1/missions", new
            {
                name = AeroGuardApiFactory.UniqueName("Synthetic radius"), locationName = "Synthetic ward 9",
                missionDate = AeroGuardApiFactory.FutureMissionDate, location = Nallur, inspectionRadiusM = bad,
            });
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        }
        var created = await SendAsync(s, HttpMethod.Post, "/api/v1/missions", new
        {
            name = AeroGuardApiFactory.UniqueName("Synthetic radius"), locationName = "Synthetic ward 9",
            missionDate = AeroGuardApiFactory.FutureMissionDate, location = Nallur, inspectionRadiusM = 1000,
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var m = (await created.Content.ReadFromJsonAsync<MissionDto>())!;
        Assert.Equal(1000, m.InspectionRadiusM);
        m = await ActivateAsync(s, m);

        // About 3 km away: inside the 10 km default, but outside this mission's 1000 m area, so a reason is required.
        var near = await SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{m.Code}/flights", new { notes = "near", site = NearPin });
        Assert.Equal(HttpStatusCode.BadRequest, near.StatusCode);
        Assert.Contains("inspection radius", await near.Content.ReadAsStringAsync());
        var kept = await SendAsync(s, HttpMethod.Post, $"/api/v1/missions/{m.Code}/flights", new { notes = "near", site = NearPin, siteOverrideReason = "Drain cluster just outside the area" });
        var f = (await kept.Content.ReadFromJsonAsync<FlightDto>())!;
        Assert.InRange(f.SiteOutsideKm!.Value, 2.5, 3.2);

        // Widening to 5000 m brings the site inside; omitting the radius on update keeps it.
        var wide = await SendAsync(s, HttpMethod.Patch, $"/api/v1/missions/{m.Code}", new
        {
            name = m.Name, locationName = m.LocationName, missionDate = m.MissionDate, expectedVersion = m.Version, inspectionRadiusM = 5000,
        });
        Assert.Equal(HttpStatusCode.OK, wide.StatusCode);
        m = (await wide.Content.ReadFromJsonAsync<MissionDto>())!;
        var same = await SendAsync(s, HttpMethod.Patch, $"/api/v1/missions/{m.Code}", new { name = m.Name, locationName = m.LocationName, missionDate = m.MissionDate, expectedVersion = m.Version });
        Assert.Equal(5000, (await same.Content.ReadFromJsonAsync<MissionDto>())!.InspectionRadiusM);
        var flight = (await (await SendAsync(s, HttpMethod.Get, $"/api/v1/flights/{f.Code}")).Content.ReadFromJsonAsync<FlightDto>())!;
        Assert.Equal((null, null), (flight.SiteOutsideKm, flight.SiteOverrideReason));
    }

    [Fact]
    public void Distance_and_rules_hold_for_known_points()
    {
        var km = LocationRules.DistanceKm(9.674568m, 80.029664m, 9.66m, 80.01m);
        Assert.InRange(km, 2.5, 3.2);
        Assert.InRange(LocationRules.DistanceKm(9.674568m, 80.029664m, 9.39m, 80.40m), 45, 55);
        Assert.Null(LocationRules.Validate(null, "location"));
        Assert.Null(LocationRules.Validate(new LocationInput(null, null, null, null, null, null), "location"));
        Assert.NotNull(LocationRules.Validate(new LocationInput("x", null, 9.67m, 80.02m, "MAP_PIN", "N1"), "location"));
        Assert.NotNull(LocationRules.Validate(new LocationInput("bad\u0001name", null, 9.67m, 80.02m, "MAP_PIN", null), "location"));
        Assert.Null(LocationRules.ValidateRadius(null));
        Assert.Null(LocationRules.ValidateRadius(50));
        Assert.Null(LocationRules.ValidateRadius(5000));
        Assert.NotNull(LocationRules.ValidateRadius(5001));
    }
}

/// <summary>The warning radius is configuration (Location:FlightSiteWarningRadiusKm), not code: here 60 km instead of 10.</summary>
public class WideRadiusFactory : AeroGuardApiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings => [new("Location:FlightSiteWarningRadiusKm", "60")];
}

public class LocationRadiusConfigTests(WideRadiusFactory factory) : IClassFixture<WideRadiusFactory>
{
    private readonly HttpClient _client = factory.NewClient();

    [Fact]
    public async Task A_wider_configured_radius_accepts_a_50_km_site_without_a_reason()
    {
        await factory.EnsureSeededAsync();
        var phi = await factory.CreateUserAsync(RoleKeys.Phi);
        var s = (await Session.LoginAsync(_client, phi.PublicUid, phi.Password)).Session!;
        Task<HttpResponseMessage> Send(HttpMethod m, string url, object body) => _client.SendAsync(s.Request(m, url, body));

        var created = await Send(HttpMethod.Post, "/api/v1/missions", new
        {
            name = AeroGuardApiFactory.UniqueName("Synthetic radius survey"), locationName = "Synthetic ward 9", missionDate = AeroGuardApiFactory.FutureMissionDate,
            location = new { lat = 9.6745683m, lon = 80.029664m, source = "MAP_PIN" },
        });
        var mission = (await created.Content.ReadFromJsonAsync<MissionDto>())!;
        var active = await Send(HttpMethod.Post, $"/api/v1/missions/{mission.Code}/transitions", new { targetState = "Active", expectedVersion = mission.Version });
        Assert.Equal(HttpStatusCode.OK, active.StatusCode);

        var far = await Send(HttpMethod.Post, $"/api/v1/missions/{mission.Code}/flights", new { notes = "50 km away", site = new { lat = 9.39m, lon = 80.40m, source = "MAP_PIN" } });
        Assert.Equal(HttpStatusCode.Created, far.StatusCode);
        var flight = (await far.Content.ReadFromJsonAsync<FlightDto>())!;
        Assert.Equal((null, null), (flight.SiteOutsideKm, flight.SiteOverrideReason));
    }
}
