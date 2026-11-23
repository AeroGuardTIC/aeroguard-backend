using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Models.Constants;

namespace AeroGuard.Api.Tests;

/// <summary>QA finding F1: baseline security headers on every kind of response.</summary>
public class SecurityHeadersTests(AeroGuardApiFactory factory) : MediaTestBase(factory), IClassFixture<AeroGuardApiFactory>
{
    private static void AssertBaseline(HttpResponseMessage r)
    {
        string H(string name) => string.Join(",", r.Headers.TryGetValues(name, out var v) ? v : r.Content.Headers.TryGetValues(name, out var c) ? c : []);
        Assert.Equal("nosniff", H("X-Content-Type-Options"));
        Assert.Equal("DENY", H("X-Frame-Options"));
        Assert.Equal("no-referrer", H("Referrer-Policy"));
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", H("Content-Security-Policy"));
        Assert.Equal("same-site", H("Cross-Origin-Resource-Policy"));
        Assert.Contains("camera=()", H("Permissions-Policy"));
    }

    [Fact]
    public async Task Health_401_404_and_JSON_responses_carry_the_headers_and_API_data_is_not_cached()
    {
        await Factory.EnsureSeededAsync();
        var health = await Client.GetAsync("/health");
        AssertBaseline(health);

        var anonymous = await Client.GetAsync("/api/v1/missions");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        AssertBaseline(anonymous);
        Assert.True(anonymous.Headers.CacheControl!.NoStore);

        var phi = await LoginAsync(await Factory.CreateUserAsync(RoleKeys.Phi));
        var list = await SendAsync(phi, HttpMethod.Get, "/api/v1/missions");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        AssertBaseline(list);
        Assert.True(list.Headers.CacheControl!.NoStore);

        var missing = await SendAsync(phi, HttpMethod.Get, "/api/v1/missions/AG-M-999999");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        AssertBaseline(missing);
    }

    [Fact]
    public async Task Endpoint_specific_values_are_kept()
    {
        var (owner, _, _, flight) = await ArrangeFlightAsync();
        var media = await (await UploadAsync(owner, flight.Code, SyntheticMedia.Png(77), "h.png")).Content.ReadFromJsonAsync<Business.Media.MediaDto>();
        var content = await SendAsync(owner, HttpMethod.Get, $"/api/v1/media/{media!.Id}/content");
        AssertBaseline(content);
        Assert.True(content.Headers.CacheControl!.Private && content.Headers.CacheControl.NoStore); // the media endpoint's own value wins
        Assert.Single(content.Headers.GetValues("X-Content-Type-Options"));         // not duplicated
    }
}
