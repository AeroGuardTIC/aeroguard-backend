using AeroGuard.Business.Security;
using AeroGuard.DataAccess.Data;
using AeroGuard.DataAccess.Identity;
using AeroGuard.DataAccess.Services;
using AeroGuard.Models.Constants;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace AeroGuard.DataAccess.Seeding;

/// <summary>
/// Idempotent development seed: the three roles, one synthetic MOH unit and (optionally) the first
/// SUPER_ADMIN from configuration (user-secrets / environment). Never hardcodes credentials (D20).
/// </summary>
public class DatabaseSeeder(
    AeroGuardDbContext db,
    UserManager<ApplicationUser> users,
    RoleManager<IdentityRole<Guid>> roles,
    AccountService accounts,
    IConfiguration config,
    TimeProvider clock)
{
    public const string DevUnitCode = "MOH-DEV-01";

    public async Task<IReadOnlyList<string>> SeedAsync(CancellationToken ct = default)
    {
        var log = new List<string>();

        foreach (var role in RoleKeys.All)
        {
            if (await roles.RoleExistsAsync(role))
                continue;
            var result = await roles.CreateAsync(new IdentityRole<Guid>(role));
            if (!result.Succeeded)
                throw new InvalidOperationException($"Could not create role {role}.");
            log.Add($"role {role} created");
        }

        if (!await db.OrganizationUnits.AnyAsync(o => o.Code == DevUnitCode, ct))
        {
            db.OrganizationUnits.Add(new OrganizationUnit
            {
                Id = Guid.NewGuid(), Code = DevUnitCode, Name = "Development MOH Office (synthetic)",
                CreatedAtUtc = clock.GetUtcNow().UtcDateTime,
            });
            await db.SaveChangesAsync(ct);
            log.Add($"organization unit {DevUnitCode} created");
        }

        var email = config["Bootstrap:SuperAdminEmail"];
        var password = config["Bootstrap:SuperAdminPassword"];
        if ((await users.GetUsersInRoleAsync(RoleKeys.SuperAdmin)).Count > 0)
        {
            log.Add("super admin already present (unchanged)");
        }
        else if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
        {
            log.Add("super admin NOT created: Bootstrap:SuperAdminEmail/Password not configured");
        }
        else
        {
            var policy = PasswordRules.Validate(password);
            if (policy is not null)
                throw new InvalidOperationException($"Bootstrap super admin password rejected: {policy}");

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var publicUid = await accounts.NextPublicUidAsync(ct);
            var admin = new ApplicationUser
            {
                UserName = publicUid, PublicUid = publicUid, Email = email, EmailConfirmed = true,
                FullName = "Super Administrator", AccountStatus = AccountStatus.Active,
                CreatedAtUtc = clock.GetUtcNow().UtcDateTime,
            };
            var created = await users.CreateAsync(admin, password);
            if (!created.Succeeded || !(await users.AddToRoleAsync(admin, RoleKeys.SuperAdmin)).Succeeded)
                throw new InvalidOperationException("Could not create the bootstrap super admin.");
            await tx.CommitAsync(ct);
            log.Add($"super admin {publicUid} created");
        }

        return log;
    }
}
