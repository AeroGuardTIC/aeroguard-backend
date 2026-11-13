using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Models.Constants;

namespace AeroGuard.Api.Tests;

/// <summary>Real SQL Server integration tests for login, refresh rotation, logout and session rules.</summary>
public class AuthEndpointTests(AeroGuardApiFactory factory) : IClassFixture<AeroGuardApiFactory>
{
    [Fact]
    public async Task Health_is_anonymous()
    {
        var response = await factory.NewClient().GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Protected_endpoint_without_token_returns_401_problem_not_500()
    {
        var response = await factory.NewClient().GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("AUTHENTICATION_REQUIRED", await CodeAsync(response));
    }

    [Fact]
    public async Task Login_by_public_uid_returns_token_secure_cookies_and_profile()
    {
        await factory.EnsureSeededAsync();
        var user = await factory.CreateUserAsync(RoleKeys.Phi);
        var client = factory.NewClient();

        var (response, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var setCookies = string.Join("\n", response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("__Secure-ag_rt=", setCookies);
        Assert.Matches("(?i)__Secure-ag_rt=[^\n]*httponly", setCookies);
        Assert.Matches("(?i)__Secure-ag_rt=[^\n]*secure", setCookies);
        Assert.Matches("(?i)__Secure-ag_rt=[^\n]*samesite=strict", setCookies);
        Assert.Matches("(?i)__Secure-ag_rt=[^\n]*path=/api/v1/auth", setCookies);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(session!.Cookies["__Secure-ag_rt"], body); // refresh token never in JSON

        var me = await client.SendAsync(session.Request(HttpMethod.Get, "/api/v1/auth/me"));
        var profile = await me.Content.ReadFromJsonAsync<Session.ProfileBody>();
        Assert.Equal(user.PublicUid, profile!.PublicUid);
        Assert.Equal(RoleKeys.Phi, profile.RoleKey);
    }

    [Fact]
    public async Task Wrong_password_and_unknown_identifier_give_identical_401()
    {
        await factory.EnsureSeededAsync();
        var user = await factory.CreateUserAsync(RoleKeys.Phi);
        var client = factory.NewClient();

        var wrong = await client.PostAsJsonAsync("/api/v1/auth/login", new { identifier = user.PublicUid, password = "definitely-not-the-password" });
        var unknown = await client.PostAsJsonAsync("/api/v1/auth/login", new { identifier = "AG-999999999", password = "definitely-not-the-password" });

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal("LOGIN_INVALID", await CodeAsync(wrong));
        Assert.Equal("LOGIN_INVALID", await CodeAsync(unknown));
        Assert.Equal(await DetailAsync(wrong), await DetailAsync(unknown));
        Assert.False(wrong.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Five_failures_lock_the_account_even_for_the_correct_password()
    {
        await factory.EnsureSeededAsync();
        var user = await factory.CreateUserAsync(RoleKeys.Phi);
        var client = factory.NewClient();

        for (var i = 0; i < 5; i++)
            await client.PostAsJsonAsync("/api/v1/auth/login", new { identifier = user.PublicUid, password = "wrong-password-attempt-xx" });

        var (response, _) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("LOGIN_INVALID", await CodeAsync(response));
    }

    [Fact]
    public async Task Refresh_rotates_and_reuse_of_old_token_revokes_the_session()
    {
        await factory.EnsureSeededAsync();
        var user = await factory.CreateUserAsync(RoleKeys.Phi);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        var original = new Dictionary<string, string>(session!.Cookies);

        var refreshed = await client.SendAsync(session.Request(HttpMethod.Post, "/api/v1/auth/refresh", bearer: false, cookies: true, csrf: true));
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var rotated = Session.ReadCookies(refreshed);
        Assert.NotEqual(original["__Secure-ag_rt"], rotated["__Secure-ag_rt"]);
        var newAccess = (await refreshed.Content.ReadFromJsonAsync<Session.LoginBody>())!.AccessToken;

        // Replay the consumed token: strict policy revokes the whole session.
        var replay = new Session { AccessToken = session.AccessToken, Cookies = original };
        var replayed = await client.SendAsync(replay.Request(HttpMethod.Post, "/api/v1/auth/refresh", bearer: false, cookies: true, csrf: true));
        Assert.Equal(HttpStatusCode.Unauthorized, replayed.StatusCode);

        var current = new Session { AccessToken = newAccess, Cookies = rotated };
        var me = await client.SendAsync(current.Request(HttpMethod.Get, "/api/v1/auth/me"));
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }

    [Fact]
    public async Task Refresh_and_logout_without_csrf_header_are_rejected()
    {
        await factory.EnsureSeededAsync();
        var user = await factory.CreateUserAsync(RoleKeys.Phi);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);

        var refresh = await client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/auth/refresh", bearer: false, cookies: true, csrf: false));
        var logout = await client.SendAsync(session.Request(HttpMethod.Post, "/api/v1/auth/logout", bearer: false, cookies: true, csrf: false));

        Assert.Equal(HttpStatusCode.Forbidden, refresh.StatusCode);
        Assert.Equal("CSRF_REJECTED", await CodeAsync(refresh));
        Assert.Equal(HttpStatusCode.Forbidden, logout.StatusCode);
    }

    [Fact]
    public async Task Logout_revokes_the_session_for_existing_access_tokens()
    {
        await factory.EnsureSeededAsync();
        var user = await factory.CreateUserAsync(RoleKeys.Phi);
        var client = factory.NewClient();
        var (_, session) = await Session.LoginAsync(client, user.PublicUid, user.Password);

        var logout = await client.SendAsync(session!.Request(HttpMethod.Post, "/api/v1/auth/logout", bearer: false, cookies: true, csrf: true));
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);

        var me = await client.SendAsync(session.Request(HttpMethod.Get, "/api/v1/auth/me"));
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }

    [Fact]
    public async Task Second_login_revokes_the_first_session_D48()
    {
        await factory.EnsureSeededAsync();
        var user = await factory.CreateUserAsync(RoleKeys.Phi);
        var client = factory.NewClient();

        var (_, first) = await Session.LoginAsync(client, user.PublicUid, user.Password);
        var (_, second) = await Session.LoginAsync(client, user.PublicUid, user.Password);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(first!.Request(HttpMethod.Get, "/api/v1/auth/me"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(second!.Request(HttpMethod.Get, "/api/v1/auth/me"))).StatusCode);
    }

    internal static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;

    private static async Task<string?> DetailAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.TryGetProperty("detail", out var d) ? d.GetString() : null;
}
