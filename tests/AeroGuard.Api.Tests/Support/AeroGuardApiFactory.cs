using System.Net.Http.Json;
using AeroGuard.DataAccess.Data;
using AeroGuard.DataAccess.Identity;
using AeroGuard.DataAccess.Seeding;
using AeroGuard.DataAccess.Services;
using AeroGuard.Models.Enums;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AeroGuard.Api.Tests.Support;

/// <summary>
/// In-process API host against the real local SQL Server "AeroGuard" development database
/// (connection string and JWT key from user-secrets). Tests create their own synthetic users.
/// </summary>
public class AeroGuardApiFactory : WebApplicationFactory<Program>
{
    public const string Unit = DatabaseSeeder.DevUnitCode;
    public const string TestPassword = "correct-horse-battery-staple-01";

    protected virtual int AuthPermitPerMinute => 100_000;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimiting:AuthPermitPerMinute"] = AuthPermitPerMinute.ToString(),
            // Tests drive extraction explicitly for their own media; the background worker stays off.
            ["FrameExtraction:WorkerEnabled"] = "false",
            // Same for AI: tests claim only their own jobs (onlyJobId), so no hosted worker may steal attempts.
            ["AiInference:WorkerEnabled"] = "false",
        }.Concat(ExtraSettings)));
        builder.ConfigureTestServices(ConfigureTestServices);
    }

    protected virtual IEnumerable<KeyValuePair<string, string?>> ExtraSettings => [];

    protected virtual void ConfigureTestServices(IServiceCollection services) { }

    public HttpClient NewClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        HandleCookies = false,
        AllowAutoRedirect = false,
    });

    /// <summary>Creates an active, ready-to-login synthetic user directly (test arrangement only).</summary>
    public async Task<TestUser> CreateUserAsync(string roleKey, string? email = null, bool emailConfirmed = false, string unitCode = Unit)
    {
        using var scope = Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AeroGuardDbContext>();
        var users = sp.GetRequiredService<UserManager<ApplicationUser>>();
        var accounts = sp.GetRequiredService<AccountService>();
        var unitId = await db.OrganizationUnits.Where(o => o.Code == unitCode).Select(o => (Guid?)o.Id).SingleAsync();

        await using var tx = await db.Database.BeginTransactionAsync();
        var publicUid = await accounts.NextPublicUidAsync(CancellationToken.None);
        var user = new ApplicationUser
        {
            UserName = publicUid, PublicUid = publicUid, Email = email, EmailConfirmed = emailConfirmed,
            FullName = $"Test {roleKey} {publicUid}", AccountStatus = AccountStatus.Active,
            OrganizationUnitId = unitId, CreatedAtUtc = DateTime.UtcNow,
        };
        var created = await users.CreateAsync(user, TestPassword);
        Assert.True(created.Succeeded, string.Join(";", created.Errors.Select(e => e.Description)));
        Assert.True((await users.AddToRoleAsync(user, roleKey)).Succeeded);
        await tx.CommitAsync();
        return new TestUser(user.Id, publicUid, TestPassword);
    }

    public async Task EnsureSeededAsync()
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<DatabaseSeeder>().SeedAsync();
    }

    /// <summary>Synthetic MOH unit for isolation tests (test-owned data).</summary>
    public async Task<string> CreateUnitAsync()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        var code = $"T-{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        db.OrganizationUnits.Add(new Models.Entities.OrganizationUnit
        {
            Id = Guid.NewGuid(), Code = code, Name = "Synthetic test unit", CreatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return code;
    }

    /// <summary>
    /// Test arrangement only: upload/AI/review (BE-3+) do not exist yet, so evidence-driven flight states
    /// are placed directly to exercise the approved Completed/D61 rules.
    /// </summary>
    public async Task SetFlightStateAsync(string flightCode, FlightState state)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        await db.Flights.Where(f => f.Code == flightCode).ExecuteUpdateAsync(s => s.SetProperty(f => f.State, state));
    }
}

public record TestUser(Guid Id, string PublicUid, string Password);

/// <summary>Logged-in client state: bearer token plus the refresh and CSRF cookies (handled explicitly).</summary>
public class Session
{
    public required string AccessToken { get; set; }
    public required Dictionary<string, string> Cookies { get; init; }

    public static async Task<(HttpResponseMessage Response, Session? Session)> LoginAsync(HttpClient client, string identifier, string password)
    {
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { identifier, password });
        if (!response.IsSuccessStatusCode)
            return (response, null);
        var body = await response.Content.ReadFromJsonAsync<LoginBody>();
        return (response, new Session { AccessToken = body!.AccessToken, Cookies = ReadCookies(response) });
    }

    public HttpRequestMessage Request(HttpMethod method, string url, object? json = null, bool bearer = true, bool cookies = false, bool csrf = false)
    {
        var request = new HttpRequestMessage(method, url);
        if (json is not null)
            request.Content = JsonContent.Create(json);
        if (bearer)
            request.Headers.Authorization = new("Bearer", AccessToken);
        if (cookies)
            request.Headers.Add("Cookie", string.Join("; ", Cookies.Select(c => $"{c.Key}={c.Value}")));
        if (csrf && Cookies.TryGetValue("__Secure-ag_csrf", out var token))
            request.Headers.Add("X-CSRF-Token", token);
        return request;
    }

    public static Dictionary<string, string> ReadCookies(HttpResponseMessage response)
    {
        var cookies = new Dictionary<string, string>();
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (var v in values)
            {
                var pair = v.Split(';')[0].Split('=', 2);
                cookies[pair[0].Trim()] = pair[1].Trim();
            }
        return cookies;
    }

    public record LoginBody(string AccessToken, DateTime AccessTokenExpiresAtUtc, string TokenType, ProfileBody User);
    public record ProfileBody(string PublicUid, string RoleKey, string DisplayName, string AccountStatus);
}
