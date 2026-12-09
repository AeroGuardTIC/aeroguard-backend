using System.Net;
using AeroGuard.Api.Infrastructure;
using AeroGuard.Api.Tests.Support;
using AeroGuard.DataAccess.Data;
using AeroGuard.Models.Constants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AeroGuard.Api.Tests;

/// <summary>F9 (Decision 7.2): offline Super Admin recovery console command.</summary>
public class SuperAdminRecoveryTests(AeroGuardApiFactory factory) : IClassFixture<AeroGuardApiFactory>
{
    private async Task<(int Code, string Out, string Err)> RunAsync(params string[] args)
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        var code = await SuperAdminRecoveryCommand.RunAsync(factory.Services, args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task Recovery_issues_a_one_time_temporary_password_revokes_sessions_and_audits_the_approval()
    {
        var admin = await factory.CreateUserAsync(RoleKeys.SuperAdmin, $"f9.{Guid.NewGuid():N}"[..16] + "@gmail.com", emailConfirmed: true);
        var client = factory.NewClient();
        var (_, oldSession) = await Session.LoginAsync(client, admin.PublicUid, admin.Password);

        var (code, output, _) = await RunAsync(SuperAdminRecoveryCommand.Flag, admin.PublicUid,
            "--approval-ref", "ABI-WA-2026-12-09#1", "--operator", "Thikal", "--reason", "Lost password, verified in person");
        Assert.Equal(0, code);
        var temporary = output.Split("must be changed at first sign-in): ")[1].Trim();
        Assert.False(string.IsNullOrWhiteSpace(temporary));

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(oldSession!.Request(HttpMethod.Get, "/api/v1/auth/me"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Session.LoginAsync(client, admin.PublicUid, admin.Password)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Session.LoginAsync(client, admin.PublicUid, temporary)).Response.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>();
        var user = await db.Users.SingleAsync(u => u.Id == admin.Id);
        Assert.True(user.MustChangePassword);
        var ev = await db.AccountSecurityEvents.SingleAsync(e => e.UserId == admin.Id && e.EventType == "SUPERADMIN_OFFLINE_RECOVERY");
        Assert.Null(ev.ActorUserId);
        Assert.Equal("approval: ABI-WA-2026-12-09#1; operator: Thikal; reason: Lost password, verified in person", ev.Detail);
        Assert.DoesNotContain(temporary, ev.Detail);
    }

    [Theory]
    [InlineData(null, "Thikal", "Lost password")]       // no approval reference
    [InlineData("ABI-1", null, "Lost password")]        // no operator
    [InlineData("ABI-1", "Thikal", null)]               // no reason
    [InlineData("ABI-1; DROP", "Thikal", "Lost password")] // characters outside the plain set
    public async Task Missing_or_unsafe_approval_details_change_nothing(string? approval, string? op, string? reason)
    {
        var admin = await factory.CreateUserAsync(RoleKeys.SuperAdmin, $"f9.{Guid.NewGuid():N}"[..16] + "@gmail.com", emailConfirmed: true);
        var args = new List<string> { SuperAdminRecoveryCommand.Flag, admin.PublicUid };
        if (approval is not null) args.AddRange(["--approval-ref", approval]);
        if (op is not null) args.AddRange(["--operator", op]);
        if (reason is not null) args.AddRange(["--reason", reason]);

        var (code, output, err) = await RunAsync([.. args]);
        Assert.Equal(2, code);
        Assert.Empty(output);
        Assert.Contains("REFUSED", err);
        Assert.Equal(HttpStatusCode.OK, (await Session.LoginAsync(factory.NewClient(), admin.PublicUid, admin.Password)).Response.StatusCode);
    }

    [Theory]
    [InlineData(RoleKeys.Phi)]
    [InlineData(RoleKeys.Sphi)]
    public async Task Only_super_admin_accounts_can_be_recovered_offline(string role)
    {
        var user = await factory.CreateUserAsync(role, $"f9.{Guid.NewGuid():N}"[..16] + "@gmail.com", emailConfirmed: true);
        var (code, output, _) = await RunAsync(SuperAdminRecoveryCommand.Flag, user.PublicUid,
            "--approval-ref", "ABI-1", "--operator", "Thikal", "--reason", "test");
        Assert.Equal(2, code);
        Assert.Empty(output);
        Assert.Equal(HttpStatusCode.OK, (await Session.LoginAsync(factory.NewClient(), user.PublicUid, user.Password)).Response.StatusCode);
    }
}
