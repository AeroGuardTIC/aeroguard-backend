using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Places;
using AeroGuard.DataAccess.Integrations;
using AeroGuard.Models.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AeroGuard.Api.Tests;

/// <summary>Stands in for the self-hosted Photon: canned GeoJSON, records every request, can be switched off.</summary>
public sealed class FakePhoton : HttpMessageHandler
{
    public List<Uri> Requests { get; } = [];
    public bool Down { get; set; }

    private const string Search = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[80.0296,9.6744]},
           "properties":{"osm_type":"W","osm_id":123,"osm_key":"amenity","osm_value":"place_of_worship","name":"Nallur Kandaswamy Kovil",
             "street":"Temple Road","district":"Nallur","city":"Jaffna","state":"Northern Province","country":"Sri Lanka","countrycode":"LK"}},
          {"type":"Feature","geometry":{"type":"Point","coordinates":[80.0255,9.6687]},
           "properties":{"osm_type":"N","osm_id":456,"osm_key":"place","osm_value":"suburb","name":"Nallur","city":"Jaffna","county":"Jaffna District","countrycode":"LK"}},
          {"type":"Feature","geometry":{"type":"Point","coordinates":[73.5,4.17]},
           "properties":{"osm_type":"N","osm_id":789,"osm_value":"city","name":"Male","countrycode":"MV"}},
          {"type":"Feature","geometry":{"type":"Point","coordinates":[80.1,9.7]},"properties":{"osm_type":"N","osm_id":1,"countrycode":"LK"}},
          {"type":"Feature","geometry":{"type":"Point","coordinates":[80.0256,9.6688]},
           "properties":{"osm_type":"R","osm_id":457,"osm_value":"suburb","name":"Nallur","city":"Jaffna","county":"Jaffna District","countrycode":"LK"}}
        ]}
        """;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request.RequestUri!);
        if (Down)
            throw new HttpRequestException("connection refused");
        var body = request.RequestUri!.AbsolutePath.EndsWith("/reverse") && request.RequestUri.Query.Contains("lat=6.9")
            ? """{"type":"FeatureCollection","features":[]}"""
            : Search;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}

public class PlacesFactory : AeroGuardApiFactory
{
    public FakePhoton Photon { get; } = new();
    public string BasemapPath { get; } = Path.Combine(Path.GetTempPath(), $"ag-basemap-{Guid.NewGuid():N}.pmtiles");

    public PlacesFactory() => File.WriteAllBytes(BasemapPath, Enumerable.Range(0, 1000).Select(i => (byte)(i % 251)).ToArray());

    protected virtual int PlacesPermitPerMinute => 100_000;

    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
    [
        new("RateLimiting:PlacesPermitPerMinute", PlacesPermitPerMinute.ToString()),
        new("MapTiles:PmtilesPath", BasemapPath),
    ];

    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.Replace(ServiceDescriptor.Singleton<IPlaceSearch>(new PhotonPlaceSearch(
            new HttpClient(Photon) { BaseAddress = new Uri("http://photon.test/") }, new GeocodingOptions { PhotonBaseUrl = "http://photon.test" })));

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        File.Delete(BasemapPath);
    }
}

/// <summary>Tight limit and no basemap installed.</summary>
public class LimitedPlacesFactory : PlacesFactory
{
    protected override int PlacesPermitPerMinute => 3;
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
        base.ExtraSettings.Where(s => s.Key != "MapTiles:PmtilesPath").Append(new("MapTiles:PmtilesPath", ""));
}

public class PlacesTests(PlacesFactory factory) : IClassFixture<PlacesFactory>
{
    private async Task<(HttpClient Client, Session Session)> SignInAsync(string role = RoleKeys.Phi)
    {
        var client = factory.NewClient();
        var user = await factory.CreateUserAsync(role);
        var (_, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        return (client, session!);
    }

    private static Task<HttpResponseMessage> GetAsync(HttpClient c, Session s, string url) => c.SendAsync(s.Request(HttpMethod.Get, url));

    [Fact]
    public async Task Search_returns_Sri_Lanka_suggestions_with_a_readable_label_and_is_cached()
    {
        var (c, s) = await SignInAsync();
        var key = $"nallur {Guid.NewGuid():N}"[..20]; // unique text: the cache is shared by every test in this host
        var response = await GetAsync(c, s, $"/api/v1/places/search?q={Uri.EscapeDataString("  " + key.ToUpperInvariant() + " ")}&lat=9.67&lon=80.03");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var places = (await response.Content.ReadFromJsonAsync<List<PlaceDto>>())!;

        // The Maldives result, the nameless feature and the second "Nallur" with the same label are dropped; each label part appears once.
        Assert.Equal(["Nallur Kandaswamy Kovil", "Nallur"], places.Select(p => p.Name));
        Assert.Equal("Nallur Kandaswamy Kovil, Temple Road, Nallur, Jaffna, Northern Province", places[0].Label);
        Assert.Equal((9.6744, 80.0296, "place_of_worship", "W123"), (places[0].Lat, places[0].Lon, places[0].Kind, places[0].OsmRef));
        Assert.Equal("Nallur, Jaffna, Jaffna District", places[1].Label);

        var sent = factory.Photon.Requests.Last(u => u.Query.Contains(Uri.EscapeDataString(key)));
        Assert.Contains("countrycode=LK", sent.Query);
        Assert.Contains("lat=9.67000&lon=80.03000", sent.Query);
        Assert.Equal((true, TimeSpan.FromMinutes(5)), (response.Headers.CacheControl!.Private, response.Headers.CacheControl.MaxAge!.Value));

        // Same search with other case/spacing: served from the cache, Photon is not asked again.
        var before = factory.Photon.Requests.Count;
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(c, s, $"/api/v1/places/search?q={Uri.EscapeDataString(key)}&lat=9.67&lon=80.03")).StatusCode);
        Assert.Equal(before, factory.Photon.Requests.Count);
    }

    [Theory]
    [InlineData("q=a")]
    [InlineData("q=")]
    [InlineData("q=nallur%00x")]
    [InlineData("q=nallur&lat=9.6")]
    [InlineData("q=nallur&lat=4.17&lon=73.5")] // the Maldives: outside Sri Lanka
    public async Task Bad_search_input_is_a_400_and_never_reaches_the_geocoder(string query)
    {
        var (c, s) = await SignInAsync();
        var before = factory.Photon.Requests.Count;
        var response = await GetAsync(c, s, "/api/v1/places/search?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, factory.Photon.Requests.Count);
        var tooLong = await GetAsync(c, s, "/api/v1/places/search?q=" + new string('a', 101));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
    }

    [Fact]
    public async Task Only_signed_in_PHI_and_SPHI_may_search()
    {
        var anonymous = await factory.NewClient().GetAsync("/api/v1/places/search?q=jaffna");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var (ac, admin) = await SignInAsync(RoleKeys.SuperAdmin);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(ac, admin, "/api/v1/places/search?q=jaffna")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(ac, admin, "/api/v1/map/basemap.pmtiles")).StatusCode);
        var (sc, sphi) = await SignInAsync(RoleKeys.Sphi);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(sc, sphi, "/api/v1/places/search?q=jaffna")).StatusCode);
    }

    [Fact]
    public async Task Geocoder_down_is_a_clear_503_not_a_500()
    {
        var (c, s) = await SignInAsync();
        factory.Photon.Down = true;
        try
        {
            var response = await GetAsync(c, s, $"/api/v1/places/search?q=down{Guid.NewGuid():N}"[..40]);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains("SERVICE_UNAVAILABLE", body);
            Assert.Contains("You can still type the site name", body);
        }
        finally
        {
            factory.Photon.Down = false;
        }
    }

    [Fact]
    public async Task Reverse_returns_the_nearest_named_place_or_404()
    {
        var (c, s) = await SignInAsync();
        var hit = await GetAsync(c, s, "/api/v1/places/reverse?lat=9.6744&lon=80.0296");
        Assert.Equal("Nallur Kandaswamy Kovil", (await hit.Content.ReadFromJsonAsync<PlaceDto>())!.Name);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(c, s, "/api/v1/places/reverse?lat=6.9&lon=79.9")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(c, s, "/api/v1/places/reverse?lat=9.6")).StatusCode);
    }

    [Fact]
    public async Task Basemap_is_served_in_ranges_for_the_map()
    {
        var (c, s) = await SignInAsync();
        var request = s.Request(HttpMethod.Get, "/api/v1/map/basemap.pmtiles");
        request.Headers.Range = new RangeHeaderValue(100, 199);
        var response = await c.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(Enumerable.Range(100, 100).Select(i => (byte)(i % 251)), bytes);
    }
}

public class PlacesLimitTests(LimitedPlacesFactory factory) : IClassFixture<LimitedPlacesFactory>
{
    [Fact]
    public async Task Search_is_rate_limited_and_a_missing_basemap_is_a_503()
    {
        var client = factory.NewClient();
        var user = await factory.CreateUserAsync(RoleKeys.Phi);
        var (_, s) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
            codes.Add((await client.SendAsync(s!.Request(HttpMethod.Get, $"/api/v1/places/search?q=jaffna{i}"))).StatusCode);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests], codes);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(s!.Request(HttpMethod.Get, "/api/v1/map/basemap.pmtiles"))).StatusCode);
    }
}
