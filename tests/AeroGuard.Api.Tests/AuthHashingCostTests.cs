using System.Net;
using System.Net.Http.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.DataAccess.Identity;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static AeroGuard.Api.Tests.AuthEndpointTests;

namespace AeroGuard.Api.Tests;

/// <summary>Real Identity hasher that counts verifications (test double for S-5).</summary>
public sealed class CountingPasswordHasher : IPasswordHasher<ApplicationUser>
{
    private readonly PasswordHasher<ApplicationUser> _inner = new();
    private int _verifications;

    public int Verifications => Volatile.Read(ref _verifications);
    public void Reset() => Interlocked.Exchange(ref _verifications, 0);
    public string HashPassword(ApplicationUser user, string password) => _inner.HashPassword(user, password);

    public PasswordVerificationResult VerifyHashedPassword(ApplicationUser user, string hashedPassword, string providedPassword)
    {
        Interlocked.Increment(ref _verifications);
        return _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
    }
}

public class CountingHasherFactory : AeroGuardApiFactory
{
    public CountingPasswordHasher Hasher { get; } = new();

    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.Replace(ServiceDescriptor.Singleton<IPasswordHasher<ApplicationUser>>(Hasher));
}

/// <summary>
/// S-5: every login and first-login outcome performs exactly one password-hash verification, so unknown, locked-out,
/// ineligible and wrong-password requests cost the same hashing work as a real check (no timing oracle). Counting the
/// work is deterministic; wall-clock timing assertions would be flaky and are deliberately not used.
/// </summary>
public class AuthHashingCostTests(CountingHasherFactory factory) : IClassFixture<CountingHasherFactory>
{
    private const string NewPassword = "new-long-passphrase-for-tests-01";

    [Fact]
    public async Task Every_login_outcome_costs_exactly_one_password_verification()
    {
        var user = await factory.CreateUserAsync(RoleKeys.Phi);
        var locked = await factory.CreateUserAsync(RoleKeys.Phi);
        var pending = await factory.CreateUserAsync(RoleKeys.Phi);
        await UpdateUserAsync(locked.Id, (u, users) => users.SetLockoutEndDateAsync(u, DateTimeOffset.UtcNow.AddHours(1)));
        await UpdateUserAsync(pending.Id, (u, users) => { u.MustChangePassword = true; return users.UpdateAsync(u); });
        var client = factory.NewClient();

        Task<HttpResponseMessage> Login(string identifier, string password) =>
            client.PostAsJsonAsync("/api/v1/auth/login", new { identifier, password });

        Assert.Equal(1, await CostAsync(() => Login(user.PublicUid, user.Password), HttpStatusCode.OK));
        Assert.Equal(1, await CostAsync(() => Login("AG-999999999", "definitely-not-the-password"), HttpStatusCode.Unauthorized));
        Assert.Equal(1, await CostAsync(() => Login(user.PublicUid, "definitely-not-the-password"), HttpStatusCode.Unauthorized));
        Assert.Equal(1, await CostAsync(() => Login(locked.PublicUid, locked.Password), HttpStatusCode.Unauthorized));
        Assert.Equal(1, await CostAsync(() => Login(pending.PublicUid, pending.Password), HttpStatusCode.Unauthorized)); // no expiry: treated as expired

        // A temporary password that is still valid opens the restricted session, at the same cost.
        var pendingValid = await PendingUserAsync(DateTime.UtcNow.AddDays(1));
        Assert.Equal(1, await CostAsync(() => Login(pendingValid.PublicUid, pendingValid.Password), HttpStatusCode.OK));
    }

    [Fact]
    public async Task Every_first_login_outcome_costs_one_verification_and_fails_identically()
    {
        var active = await factory.CreateUserAsync(RoleKeys.Phi); // not onboarding: ineligible
        var expired = await PendingUserAsync(DateTime.UtcNow.AddMinutes(-1));
        var locked = await PendingUserAsync(DateTime.UtcNow.AddDays(1));
        await UpdateUserAsync(locked.Id, (u, users) => users.SetLockoutEndDateAsync(u, DateTimeOffset.UtcNow.AddHours(1)));
        var eligible = await PendingUserAsync(DateTime.UtcNow.AddDays(1));
        var client = factory.NewClient();

        Task<HttpResponseMessage> FirstLogin(string identifier, string temporaryPassword) =>
            client.PostAsJsonAsync("/api/v1/auth/first-login", new { identifier, temporaryPassword, newPassword = NewPassword });

        var failures = new List<HttpResponseMessage>();
        foreach (var (identifier, password) in new[]
                 {
                     ("AG-999999999", "definitely-not-the-password"), // unknown identifier
                     (active.PublicUid, active.Password),             // account not in onboarding
                     (expired.PublicUid, expired.Password),           // temporary password expired
                     (locked.PublicUid, locked.Password),             // locked out
                     (eligible.PublicUid, "definitely-not-the-password"), // wrong temporary password
                 })
        {
            HttpResponseMessage? response = null;
            Assert.Equal(1, await CostAsync(async () => response = await FirstLogin(identifier, password), HttpStatusCode.Unauthorized));
            failures.Add(response!);
        }
        foreach (var f in failures)
            Assert.Equal("LOGIN_INVALID", await CodeAsync(f)); // same public failure for every case

        Assert.Equal(1, await CostAsync(() => FirstLogin(eligible.PublicUid, eligible.Password), HttpStatusCode.NoContent));
        var (afterOnboarding, _) = await Session.LoginAsync(client, eligible.PublicUid, NewPassword);
        Assert.Equal(HttpStatusCode.OK, afterOnboarding.StatusCode);
    }

    private async Task<int> CostAsync(Func<Task<HttpResponseMessage>> send, HttpStatusCode expected)
    {
        factory.Hasher.Reset();
        var response = await send();
        Assert.Equal(expected, response.StatusCode);
        return factory.Hasher.Verifications;
    }

    private async Task<TestUser> PendingUserAsync(DateTime temporaryPasswordExpiresAtUtc)
    {
        var user = await factory.CreateUserAsync(RoleKeys.Phi);
        await UpdateUserAsync(user.Id, (u, users) =>
        {
            u.MustChangePassword = true;
            u.TemporaryPasswordExpiresAtUtc = temporaryPasswordExpiresAtUtc;
            return users.UpdateAsync(u);
        });
        return user;
    }

    /// <summary>Test arrangement only: puts a synthetic account into a state the API reaches through other flows.</summary>
    private async Task UpdateUserAsync(Guid id, Func<ApplicationUser, UserManager<ApplicationUser>, Task<IdentityResult>> change)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(id.ToString());
        Assert.True((await change(user!, users)).Succeeded);
    }
}
