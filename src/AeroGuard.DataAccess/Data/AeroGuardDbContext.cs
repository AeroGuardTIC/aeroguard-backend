using AeroGuard.DataAccess.Identity;
using AeroGuard.Models.Entities;
using AeroGuard.Models.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace AeroGuard.DataAccess.Data;

public class AeroGuardDbContext(DbContextOptions<AeroGuardDbContext> options)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options)
{
    public const string PublicUidSequence = "PublicUidSequence";

    public DbSet<OrganizationUnit> OrganizationUnits => Set<OrganizationUnit>();
    public DbSet<AuthSession> AuthSessions => Set<AuthSession>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<AccountSecurityEvent> AccountSecurityEvents => Set<AccountSecurityEvent>();
    public DbSet<RoleChangeRecord> RoleChangeRecords => Set<RoleChangeRecord>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // One shared sequence for every role: no separate PHI/SPHI numbering, gaps allowed, never reused.
        builder.HasSequence<long>(PublicUidSequence).StartsAt(1).IncrementsBy(1);

        builder.Entity<ApplicationUser>(e =>
        {
            e.ToTable(t => t.HasTrigger("TR_AspNetUsers_PublicUid_Immutable"));
            e.Property(u => u.PublicUid).HasMaxLength(PublicUid.MaxLength).IsRequired();
            e.Property(u => u.PublicUid).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            e.HasIndex(u => u.PublicUid).IsUnique();
            // E-mail optional (PHI) but unique when present.
            e.HasIndex(u => u.NormalizedEmail).IsUnique().HasFilter("[NormalizedEmail] IS NOT NULL");
            e.Property(u => u.FullName).HasMaxLength(200).IsRequired();
            e.Property(u => u.AccountStatus).HasConversion<string>().HasMaxLength(20);
            e.HasOne<OrganizationUnit>().WithMany().HasForeignKey(u => u.OrganizationUnitId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<OrganizationUnit>(e =>
        {
            e.Property(x => x.Code).HasMaxLength(32).IsRequired();
            e.HasIndex(x => x.Code).IsUnique();
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
        });

        builder.Entity<AuthSession>(e =>
        {
            e.Property(x => x.SecurityStamp).HasMaxLength(256).IsRequired();
            e.Property(x => x.RevocationReason).HasMaxLength(50);
            e.Property(x => x.RowVersion).IsRowVersion();
            // D48: at most one non-revoked session per user, enforced by the database.
            e.HasIndex(x => x.UserId).IsUnique().HasFilter("[RevokedAtUtc] IS NULL");
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<RefreshToken>(e =>
        {
            e.Property(x => x.TokenHash).HasMaxLength(32).IsFixedLength().IsRequired();
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.SessionId);
            e.HasOne<AuthSession>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<AccountSecurityEvent>(e =>
        {
            e.ToTable(t => t.HasTrigger("TR_AccountSecurityEvents_AppendOnly"));
            e.Property(x => x.EventType).HasMaxLength(50).IsRequired();
            e.Property(x => x.Detail).HasMaxLength(400);
            e.HasIndex(x => new { x.UserId, x.OccurredAtUtc });
        });

        builder.Entity<RoleChangeRecord>(e =>
        {
            e.ToTable(t => t.HasTrigger("TR_RoleChangeRecords_AppendOnly"));
            e.Property(x => x.FromRoleKey).HasMaxLength(32).IsRequired();
            e.Property(x => x.ToRoleKey).HasMaxLength(32).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(400).IsRequired();
            e.HasIndex(x => x.UserId);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
