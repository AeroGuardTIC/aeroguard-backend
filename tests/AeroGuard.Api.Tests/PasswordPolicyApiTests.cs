using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AeroGuard.Api.Tests.Support;
using AeroGuard.Business.Security;
using AeroGuard.DataAccess.Identity;
using AeroGuard.Models.Constants;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using static AeroGuard.Api.Tests.AuthEndpointTests;

namespace AeroGuard.Api.Tests;

/// <summary>
/// D56-A1 password policy through the real API on the isolated test catalog: /auth/first-login weak passwords (the API test
/// the audit found missing), generated temporary passwords, and accounts whose passwords predate the amendment.
/// </summary>
public class PasswordPolicyApiTests(AeroGuardApiFactory factory) : IClassFixture<AeroGuardApiFactory>
{
    private record Created(string PublicUid, string RoleKey, string TemporaryPassword);

    /// <summary>A Super Admin provisions a synthetic SPHI, which leaves it pending with a generated temporary password.</summary>
    private async Task<Created> PendingSphiAsync()
    {
        await factory.EnsureSeededAsync();
        var sa = await factory.CreateUserAsync(RoleKeys.SuperAdmin);
        var client = factory.NewClient();
        var (_, s) = await Session.LoginAsync(client, sa.PublicUid, sa.Password);
        var r = await client.SendAsync(s!.Request(HttpMethod.Post, "/api/v1/accounts/sphi",
            new { fullName = "Synthetic SPHI", email = $"sphi.{Guid.NewGuid():N}@aeroguard.test", organizationUnitCode = AeroGuardApiFactory.Unit }));
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<Created>())!;
    }

    private static async Task<string> DetailAsync(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("detail").GetString() ?? "";

    [Theory]
    [InlineData("Vq7!zmb", "at least 8 characters")]
    [InlineData("vq7!zmbtkr", "uppercase letter")]
    [InlineData("VQ7!ZMBTKR", "lowercase letter")]
    [InlineData("Vqx!zmbtkr", "number")]
    [InlineData("Vq7xzmbtkr", "special character")]
    [InlineData("Password1!", "too common")]
    public async Task First_login_refuses_a_weak_new_password_with_its_reason_and_leaves_the_account_pending(string weak, string reason)
    {
        var sphi = await PendingSphiAsync();
        var client = factory.NewClient();

        var refused = await client.PostAsJsonAsync("/api/v1/auth/first-login",
            new { identifier = sphi.PublicUid, temporaryPassword = sphi.TemporaryPassword, newPassword = weak });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("VALIDATION_FAILED", await CodeAsync(refused));
        Assert.Contains(reason, await DetailAsync(refused));

        // Nothing changed: the same temporary password still completes onboarding with a compliant password.
        var ok = await client.PostAsJsonAsync("/api/v1/auth/first-login",
            new { identifier = sphi.PublicUid, temporaryPassword = sphi.TemporaryPassword, newPassword = "Sphi-Onboard-2026-passphrase" });
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
    }

    [Fact]
    public async Task First_login_checks_the_policy_before_any_account_lookup_so_it_reveals_nothing()
    {
        var r = await factory.NewClient().PostAsJsonAsync("/api/v1/auth/first-login",
            new { identifier = "AG-999999999", temporaryPassword = "Whatever-temp-1", newPassword = "short" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("Password must be at least 8 characters.", await DetailAsync(r)); // same answer as for a real account
    }

    [Fact]
    public async Task Generated_temporary_passwords_are_20_characters_and_satisfy_the_policy()
    {
        var sphi = await PendingSphiAsync();
        Assert.Equal(20, sphi.TemporaryPassword.Length);
        Assert.Null(PasswordRules.Validate(sphi.TemporaryPassword));
    }

    [Fact]
    public async Task An_account_whose_password_predates_the_amendment_still_signs_in()
    {
        const string legacy = "legacy-lowercase-passphrase"; // valid under D56 (15+), refused by D56-A1 (no uppercase, number, special)
        Assert.NotNull(PasswordRules.Validate(legacy));
        var u = await factory.CreateUserAsync(RoleKeys.Phi);
        using (var scope = factory.Services.CreateScope())
        {
            // Test arrangement only: store a pre-amendment password hash directly, as existing accounts have.
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = (await users.FindByIdAsync(u.Id.ToString()))!;
            user.PasswordHash = users.PasswordHasher.HashPassword(user, legacy);
            Assert.True((await users.UpdateAsync(user)).Succeeded);
        }
        var (response, session) = await Session.LoginAsync(factory.NewClient(), u.PublicUid, legacy);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // sign-in never re-checks the policy; no forced change
        Assert.NotNull(session);
    }
}
