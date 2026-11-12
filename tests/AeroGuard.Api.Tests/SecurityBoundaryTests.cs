using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.DataAccess.Data;

namespace AeroGuard.Api.Tests;

public class RateLimitedApiFactory : AeroGuardApiFactory
{
    protected override int AuthPermitPerMinute => 3;
}

public class RateLimitTests(RateLimitedApiFactory factory) : IClassFixture<RateLimitedApiFactory>
{
    [Fact]
    public async Task Auth_endpoints_return_429_problem_when_rate_limit_is_exceeded()
    {
        var client = factory.NewClient();
        HttpResponseMessage last = null!;
        for (var i = 0; i < 4; i++)
            last = await client.PostAsJsonAsync("/api/v1/auth/login", new { identifier = "AG-999999998", password = "irrelevant-password-xx" });

        Assert.Equal(HttpStatusCode.TooManyRequests, last.StatusCode);
        Assert.Equal("RATE_LIMITED", await AuthEndpointTests.CodeAsync(last));
    }
}

public class DatabaseNameGuardTests
{
    private static readonly string[] Servers = [@"(localdb)\MSSQLLocalDB"];
    private static readonly string[] Databases = ["AeroGuard"];

    [Fact]
    public void Allowlisted_server_and_database_pass() =>
        DatabaseNameGuard.EnsureAllowed(@"Server=(localdb)\MSSQLLocalDB;Database=AeroGuard;Trusted_Connection=True", Servers, Databases);

    [Theory]
    [InlineData(@"Server=(localdb)\MSSQLLocalDB;Database=BankDB;Trusted_Connection=True")]   // other catalog on same instance
    [InlineData(@"Server=prod-sql;Database=AeroGuard;Trusted_Connection=True")]              // other server
    [InlineData(@"Server=(localdb)\MSSQLLocalDB;Trusted_Connection=True")]                  // no database named
    [InlineData("this is not a connection string")]
    public void Anything_else_is_rejected(string connectionString) =>
        Assert.Throws<InvalidOperationException>(() => DatabaseNameGuard.EnsureAllowed(connectionString, Servers, Databases));

    [Fact]
    public void Empty_allowlist_rejects_everything() =>
        Assert.Throws<InvalidOperationException>(() =>
            DatabaseNameGuard.EnsureAllowed(@"Server=(localdb)\MSSQLLocalDB;Database=AeroGuard", [], []));
}
