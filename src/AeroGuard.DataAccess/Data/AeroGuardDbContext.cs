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
    public DbSet<AuditFieldChange> AuditFieldChanges => Set<AuditFieldChange>();
    public DbSet<EmailOutboxEntry> EmailOutboxEntries => Set<EmailOutboxEntry>();
    public DbSet<Mission> Missions => Set<Mission>();
    public DbSet<MissionFlightCounter> MissionFlightCounters => Set<MissionFlightCounter>();
    public DbSet<Flight> Flights => Set<Flight>();
    public DbSet<OperationalAuditEvent> OperationalAuditEvents => Set<OperationalAuditEvent>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<MediaAsset> MediaAssets => Set<MediaAsset>();
    public DbSet<VideoFrame> VideoFrames => Set<VideoFrame>();
    public DbSet<AiJob> AiJobs => Set<AiJob>();
    public DbSet<AiJobItem> AiJobItems => Set<AiJobItem>();
    public DbSet<AnalysisAttempt> AnalysisAttempts => Set<AnalysisAttempt>();
    public DbSet<Detection> Detections => Set<Detection>();
    public DbSet<DetectionReview> DetectionReviews => Set<DetectionReview>();
    public DbSet<SourceReview> SourceReviews => Set<SourceReview>();
    public DbSet<MissedRiskRecord> MissedRiskRecords => Set<MissedRiskRecord>();
    public DbSet<ReviewDispute> ReviewDisputes => Set<ReviewDispute>();
    public DbSet<ReviewDisputeEvent> ReviewDisputeEvents => Set<ReviewDisputeEvent>();
    public DbSet<InspectionReport> InspectionReports => Set<InspectionReport>();
    public DbSet<AnalyticsReport> AnalyticsReports => Set<AnalyticsReport>();
    public DbSet<MissionShare> MissionShares => Set<MissionShare>();
    public DbSet<Notification> Notifications => Set<Notification>();

    public const string MissionCodeSequence = "MissionCodeSequence";

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        DefaultAttribution();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        DefaultAttribution();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// F10: every new account event carries an actor kind. Callers set it explicitly for self-service (USER),
    /// background (SYSTEM) and console (MAINTAINER) work; otherwise an event with an actor is that officer's (USER)
    /// and one without is an unauthenticated request (ANONYMOUS).
    /// </summary>
    private void DefaultAttribution()
    {
        foreach (var entry in ChangeTracker.Entries<AccountSecurityEvent>())
        {
            if (entry.State != EntityState.Added || entry.Entity.ActorKind is not null)
                continue;
            var e = entry.Entity;
            e.ActorKind = e.ActorUserId is null ? AuditActorKinds.Anonymous : AuditActorKinds.User;
            e.InitiatedByUserId ??= e.ActorUserId;
        }
    }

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
            // F4 (M16): one pending claim per address; never used to sign in.
            e.Property(u => u.PendingEmail).HasMaxLength(256);
            e.Property(u => u.PendingNormalizedEmail).HasMaxLength(256);
            e.HasIndex(u => u.PendingNormalizedEmail).IsUnique().HasFilter("[PendingNormalizedEmail] IS NOT NULL");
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
            e.ToTable(t =>
            {
                t.HasTrigger("TR_AccountSecurityEvents_AppendOnly");
                t.HasCheckConstraint("CK_AccountSecurityEvents_ActorKind",
                    "[ActorKind] IS NULL OR [ActorKind] IN ('USER','SYSTEM','MAINTAINER','ANONYMOUS')");
            });
            e.Property(x => x.EventType).HasMaxLength(50).IsRequired();
            e.Property(x => x.Detail).HasMaxLength(400);
            e.Property(x => x.ActorKind).HasMaxLength(16);
            e.Property(x => x.ProcessName).HasMaxLength(64);
            e.Property(x => x.MaintainerRef).HasMaxLength(128);
            e.Property(x => x.ApprovalRef).HasMaxLength(128);
            e.HasIndex(x => new { x.UserId, x.OccurredAtUtc });
            e.HasMany(x => x.FieldChanges).WithOne().HasForeignKey(c => c.AccountSecurityEventId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<AuditFieldChange>(e =>
        {
            e.ToTable(t =>
            {
                t.HasTrigger("TR_AuditFieldChanges_AppendOnly");
                t.HasCheckConstraint("CK_AuditFieldChanges_ValuePolicy", "[ValuePolicy] IN ('SAFE','MASKED','LONG_TEXT')");
            });
            e.Property(x => x.FieldName).HasMaxLength(64).IsRequired();
            e.Property(x => x.OldValue).HasMaxLength(1000);
            e.Property(x => x.NewValue).HasMaxLength(1000);
            e.Property(x => x.ValuePolicy).HasMaxLength(16).IsRequired();
            e.Property(x => x.OldValueSha256).HasMaxLength(32).IsFixedLength();
            e.Property(x => x.NewValueSha256).HasMaxLength(32).IsFixedLength();
        });

        builder.Entity<EmailOutboxEntry>(e =>
        {
            e.ToTable(t =>
            {
                t.HasTrigger("TR_EmailOutboxEntries_NoDelete");
                t.HasCheckConstraint("CK_EmailOutboxEntries_Kind",
                    "[Kind] IN ('PASSWORD_RESET','PASSWORD_CHANGED','EMAIL_VERIFICATION','EMAIL_CHANGE_VERIFICATION','EMAIL_CHANGE_NOTICE')");
                t.HasCheckConstraint("CK_EmailOutboxEntries_Status",
                    "[Status] IN ('QUEUED','SENT','FAILED','DISABLED','NOT_ALLOWED','DROPPED')");
                t.HasCheckConstraint("CK_EmailOutboxEntries_Attempts", "[Attempts] >= 0");
            });
            e.Property(x => x.Kind).HasMaxLength(32).IsRequired();
            e.Property(x => x.Status).HasMaxLength(16).IsRequired();
            e.Property(x => x.OutcomeCode).HasMaxLength(64);
            e.HasIndex(x => new { x.UserId, x.QueuedAtUtc });
            e.HasIndex(x => x.Status);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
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

        // ---- BE-2: missions and flights ----
        builder.HasSequence<long>(MissionCodeSequence).StartsAt(1).IncrementsBy(1);

        builder.Entity<Mission>(e =>
        {
            e.Property(x => x.Code).HasMaxLength(24).IsRequired();
            e.Property(x => x.Code).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            e.HasIndex(x => x.Code).IsUnique();
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.LocationName).HasMaxLength(200).IsRequired();
            // Migration #9 / D1: structured location; both coordinates or neither, inside Sri Lanka, known source.
            e.Property(x => x.LocationPlaceName).HasMaxLength(200);
            e.Property(x => x.LocationAddress).HasMaxLength(300);
            e.Property(x => x.LocationLat).HasPrecision(9, 6);
            e.Property(x => x.LocationLon).HasPrecision(9, 6);
            e.Property(x => x.LocationSource).HasMaxLength(16);
            e.Property(x => x.LocationOsmRef).HasMaxLength(20);
            e.Property(x => x.LocationDataVersion).HasMaxLength(40);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("CK_Missions_Location_Point",
                    "([LocationLat] IS NULL AND [LocationLon] IS NULL AND [LocationSource] IS NULL) OR ([LocationLat] BETWEEN 5.5 AND 10.2 AND [LocationLon] BETWEEN 79.3 AND 82.2 AND [LocationSource] IN ('GEOCODER','MAP_PIN'))");
                t.HasCheckConstraint("CK_Missions_Location_OsmRef", "[LocationOsmRef] IS NULL OR [LocationSource] = 'GEOCODER'");
                t.HasCheckConstraint("CK_Missions_InspectionRadius", "[InspectionRadiusM] IS NULL OR ([InspectionRadiusM] BETWEEN 50 AND 5000 AND [InspectionRadiusM] % 50 = 0)");
            });
            e.Property(x => x.Notes).HasMaxLength(2000);
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.OrganizationUnitId).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            e.Property(x => x.CreatedByUserId).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => new { x.OrganizationUnitId, x.State, x.CreatedAtUtc });
            e.HasIndex(x => new { x.CreatedByUserId, x.CreatedAtUtc });
            e.HasOne<OrganizationUnit>().WithMany().HasForeignKey(x => x.OrganizationUnitId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<MissionFlightCounter>(e =>
        {
            e.HasKey(x => x.MissionId);
            e.HasOne<Mission>().WithOne().HasForeignKey<MissionFlightCounter>(x => x.MissionId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<Flight>(e =>
        {
            e.Property(x => x.Code).HasMaxLength(28).IsRequired();
            e.Property(x => x.Code).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            e.HasIndex(x => x.Code).IsUnique();
            e.HasIndex(x => new { x.MissionId, x.FlightNo }).IsUnique();
            e.Property(x => x.Name).HasMaxLength(100);
            // Migration #9 / D1: the flight site, same rules as the mission location.
            e.Property(x => x.SiteName).HasMaxLength(200);
            e.Property(x => x.SiteAddress).HasMaxLength(300);
            e.Property(x => x.SiteLat).HasPrecision(9, 6);
            e.Property(x => x.SiteLon).HasPrecision(9, 6);
            e.Property(x => x.SiteSource).HasMaxLength(16);
            e.Property(x => x.SiteOsmRef).HasMaxLength(20);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("CK_Flights_Site_Point",
                    "([SiteLat] IS NULL AND [SiteLon] IS NULL AND [SiteSource] IS NULL) OR ([SiteLat] BETWEEN 5.5 AND 10.2 AND [SiteLon] BETWEEN 79.3 AND 82.2 AND [SiteSource] IN ('GEOCODER','MAP_PIN'))");
                t.HasCheckConstraint("CK_Flights_Site_OsmRef", "[SiteOsmRef] IS NULL OR [SiteSource] = 'GEOCODER'");
            });
            e.Property(x => x.MissionId).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Notes).HasMaxLength(2000);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne<Mission>().WithMany().HasForeignKey(x => x.MissionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<OperationalAuditEvent>(e =>
        {
            e.ToTable(t => t.HasTrigger("TR_OperationalAuditEvents_AppendOnly"));
            e.Property(x => x.Action).HasMaxLength(50).IsRequired();
            e.Property(x => x.Detail).HasMaxLength(600);
            e.HasIndex(x => new { x.MissionId, x.OccurredAtUtc });
            e.HasOne<Mission>().WithMany().HasForeignKey(x => x.MissionId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<IdempotencyRecord>(e =>
        {
            e.Property(x => x.Operation).HasMaxLength(40).IsRequired();
            e.Property(x => x.Key).HasMaxLength(64).IsRequired();
            e.Property(x => x.RequestHash).HasMaxLength(32).IsFixedLength().IsRequired();
            e.HasIndex(x => new { x.ActorUserId, x.Operation, x.Key }).IsUnique();
        });

        // ---- BE-3: media intake and video frames ----
        builder.Entity<MediaAsset>(e =>
        {
            e.ToTable(t => { t.HasTrigger("TR_MediaAssets_ImmutableOriginal"); t.HasTrigger("TR_MediaAssets_RemovalFinal"); });
            // R9: a removed duplicate is invisible everywhere (lists, AI, review, dashboard, reports) except where IgnoreQueryFilters is explicit.
            e.HasQueryFilter(x => x.RemovedAtUtc == null);
            e.Property(x => x.RemovalReason).HasMaxLength(500);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.ContentType).HasMaxLength(100).IsRequired();
            e.Property(x => x.OriginalFileName).HasMaxLength(255).IsRequired();
            e.Property(x => x.Sha256).HasMaxLength(32).IsFixedLength().IsRequired();
            e.Property(x => x.StorageKey).HasMaxLength(200).IsRequired();
            e.HasIndex(x => x.StorageKey).IsUnique();
            e.Property(x => x.EvidenceSource).HasMaxLength(30).IsRequired();
            e.Property(x => x.ProcessingState).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.ProcessingError).HasMaxLength(400);
            e.Property(x => x.RowVersion).IsRowVersion();
            // D12: identical hashes are *candidates* for review, so this index is deliberately NOT unique.
            e.HasIndex(x => new { x.FlightId, x.Sha256 });
            e.HasIndex(x => new { x.Kind, x.ProcessingState });
            e.HasOne<Flight>().WithMany().HasForeignKey(x => x.FlightId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UploadedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<VideoFrame>(e =>
        {
            e.ToTable(t => t.HasTrigger("TR_VideoFrames_Immutable"));
            e.HasQueryFilter(x => MediaAssets.Any(a => a.Id == x.MediaAssetId)); // R9: frames of a removed video are hidden too
            e.Property(x => x.Sha256).HasMaxLength(32).IsFixedLength().IsRequired();
            e.Property(x => x.StorageKey).HasMaxLength(200).IsRequired();
            e.HasIndex(x => x.StorageKey).IsUnique();
            // Retry-safe: a frame index can only ever be stored once per video.
            e.HasIndex(x => new { x.MediaAssetId, x.FrameIndex }).IsUnique();
            e.HasOne<MediaAsset>().WithMany().HasForeignKey(x => x.MediaAssetId).OnDelete(DeleteBehavior.Restrict);
        });

        // ---- BE-4: AI analysis jobs, frozen items, attempts and detections ----
        builder.Entity<AiJob>(e =>
        {
            e.ToTable(t => t.HasTrigger("TR_AiJobs_Guard"));
            e.Property(x => x.SelectionMode).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => new { x.FlightId, x.CreatedAtUtc });
            e.HasOne<OrganizationUnit>().WithMany().HasForeignKey(x => x.OrganizationUnitId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Mission>().WithMany().HasForeignKey(x => x.MissionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Flight>().WithMany().HasForeignKey(x => x.FlightId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.RequestedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<AiJobItem>(e =>
        {
            e.ToTable(t =>
            {
                t.HasTrigger("TR_AiJobItems_Immutable");
                t.HasCheckConstraint("CK_AiJobItems_OneSource", 
                    "([MediaAssetId] IS NOT NULL AND [VideoFrameId] IS NULL) OR ([MediaAssetId] IS NULL AND [VideoFrameId] IS NOT NULL)");
            });
            e.Property(x => x.SourceSha256).HasMaxLength(32).IsFixedLength().IsRequired();
            e.HasIndex(x => new { x.JobId, x.Ordinal }).IsUnique();
            e.HasOne<AiJob>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<MediaAsset>().WithMany().HasForeignKey(x => x.MediaAssetId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<VideoFrame>().WithMany().HasForeignKey(x => x.VideoFrameId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<AnalysisAttempt>(e =>
        {
            e.ToTable(t =>
            {
                t.HasTrigger("TR_AnalysisAttempts_Guard");
                t.HasCheckConstraint("CK_AnalysisAttempts_CheckpointSha256", "[CheckpointSha256] IS NULL OR (LEN([CheckpointSha256]) = 64 AND [CheckpointSha256] NOT LIKE '%[^0-9a-f]%')");
                t.HasCheckConstraint("CK_AnalysisAttempts_ClassMapSha256", "[ClassMapSha256] IS NULL OR (LEN([ClassMapSha256]) = 64 AND [ClassMapSha256] NOT LIKE '%[^0-9a-f]%')");
            });
            e.Property(x => x.CheckpointSha256).HasMaxLength(64).IsUnicode(false);
            e.Property(x => x.ClassMapSha256).HasMaxLength(64).IsUnicode(false);
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Provenance).HasConversion<string>().HasMaxLength(10);
            e.Property(x => x.EngineName).HasMaxLength(100);
            e.Property(x => x.ModelName).HasMaxLength(100);
            e.Property(x => x.ModelVersion).HasMaxLength(100);
            e.Property(x => x.FailureCode).HasMaxLength(50);
            e.Property(x => x.FailureDetail).HasMaxLength(400);
            // D29: attempt numbers are unique per item, so a manual retry can never duplicate an attempt.
            e.HasIndex(x => new { x.JobItemId, x.AttemptNumber }).IsUnique();
            e.HasIndex(x => new { x.State, x.LeaseExpiresUtc });
            e.HasIndex(x => x.JobId);
            e.HasOne<AiJob>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AiJobItem>().WithMany().HasForeignKey(x => x.JobItemId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.RequestedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<Detection>(e =>
        {
            e.ToTable(t =>
            {
                t.HasTrigger("TR_Detections_AppendOnly");
                t.HasCheckConstraint("CK_Detections_Box", "[XMin] >= 0 AND [YMin] >= 0 AND [XMax] > [XMin] AND [YMax] > [YMin]");
                t.HasCheckConstraint("CK_Detections_Confidence", "[Confidence] >= 0 AND [Confidence] <= 1");
            });
            e.Property(x => x.ClassName).HasMaxLength(100).IsRequired();
            e.Property(x => x.Provenance).HasConversion<string>().HasMaxLength(10);
            // Retry-safe: one box per local index per attempt.
            e.HasIndex(x => new { x.AttemptId, x.LocalIndex }).IsUnique();
            e.HasOne<AnalysisAttempt>().WithMany().HasForeignKey(x => x.AttemptId).OnDelete(DeleteBehavior.Restrict);
        });

        // S09 human review: per-reviewer version chains, append-only (D36/D37).
        builder.Entity<DetectionReview>(e =>
        {
            e.ToTable(t =>
            {
                t.HasTrigger("TR_DetectionReviews_AppendOnly");
                t.HasCheckConstraint("CK_DetectionReviews_VersionNo", "[VersionNo] >= 1");
                // M-CC: a corrected class only on WrongClass, id and name together (D13).
                t.HasCheckConstraint("CK_DetectionReviews_CorrectedClass", "([Verdict] = N'WrongClass' OR [CorrectedClassId] IS NULL) AND ([CorrectedClassId] IS NULL AND [CorrectedClassName] IS NULL OR [CorrectedClassId] IS NOT NULL AND [CorrectedClassName] IS NOT NULL)");
            });
            e.Property(x => x.Verdict).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Comment).HasMaxLength(500);
            e.Property(x => x.CorrectedClassName).HasMaxLength(64);
            // One version number per (detection, reviewer): concurrent saves of the same version collide here.
            e.HasIndex(x => new { x.DetectionId, x.ReviewerUserId, x.VersionNo }).IsUnique();
            e.HasOne<Detection>().WithMany().HasForeignKey(x => x.DetectionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ReviewerUserId).OnDelete(DeleteBehavior.Restrict);
        });

        // C-04 4.1: decisions on no-box images/frames, per-reviewer version chains, append-only (same rules as D36).
        builder.Entity<SourceReview>(e =>
        {
            e.ToTable(t =>
            {
                t.HasTrigger("TR_SourceReviews_AppendOnly");
                t.HasCheckConstraint("CK_SourceReviews_VersionNo", "[VersionNo] >= 1");
                t.HasCheckConstraint("CK_SourceReviews_Verdict", "[Verdict] IN (N'Correct', N'Incorrect', N'Unsure')");
                t.HasCheckConstraint("CK_SourceReviews_IncorrectComment", "[Verdict] <> N'Incorrect' OR LEN([Comment]) > 0");
            });
            e.Property(x => x.Verdict).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Comment).HasMaxLength(500);
            e.HasIndex(x => new { x.AttemptId, x.ReviewerUserId, x.VersionNo }).IsUnique();
            e.HasIndex(x => x.BatchId);
            e.HasOne<AnalysisAttempt>().WithMany().HasForeignKey(x => x.AttemptId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ReviewerUserId).OnDelete(DeleteBehavior.Restrict);
        });

        // R4c (D12, M-MR): missed-risk records on boxed sources, per-record version chains, append-only.
        builder.Entity<MissedRiskRecord>(e =>
        {
            e.ToTable(t =>
            {
                t.HasTrigger("TR_MissedRiskRecords_AppendOnly"); t.HasTrigger("TR_MissedRiskRecords_SameChain");
                t.HasCheckConstraint("CK_MissedRiskRecords_VersionNo", "[VersionNo] >= 1");
                t.HasCheckConstraint("CK_MissedRiskRecords_Comment", "LEN([Comment]) >= 3");
                t.HasCheckConstraint("CK_MissedRiskRecords_RiskClass", "[RiskClass] IS NULL OR [RiskClass] IN (N'Artificial Container', N'Breeding Place', N'Drain-Inlet', N'Tire', N'OTHER')");
                t.HasCheckConstraint("CK_MissedRiskRecords_Box",
                    "([BoxXMin] IS NULL AND [BoxYMin] IS NULL AND [BoxXMax] IS NULL AND [BoxYMax] IS NULL) OR " +
                    "([BoxXMin] >= 0 AND [BoxYMin] >= 0 AND [BoxXMax] > [BoxXMin] AND [BoxYMax] > [BoxYMin])");
            });
            e.Property(x => x.RiskClass).HasMaxLength(64);
            e.Property(x => x.Comment).HasMaxLength(1000);
            // One version number per record chain: concurrent edits of the same version collide here.
            e.HasIndex(x => new { x.RecordKey, x.VersionNo }).IsUnique();
            e.HasIndex(x => x.AttemptId);
            e.HasOne<AnalysisAttempt>().WithMany().HasForeignKey(x => x.AttemptId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ReviewerUserId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<ReviewDispute>(e =>
        {
            e.ToTable(t =>
            {
                t.HasTrigger("TR_ReviewDisputes_NoDelete"); t.HasTrigger("TR_ReviewDisputes_Guard");
                t.HasCheckConstraint("CK_ReviewDisputes_EffectiveCorrectedClass", "([EffectiveVerdict] = N'WrongClass' OR [EffectiveCorrectedClassId] IS NULL) AND ([EffectiveCorrectedClassId] IS NULL AND [EffectiveCorrectedClassName] IS NULL OR [EffectiveCorrectedClassId] IS NOT NULL AND [EffectiveCorrectedClassName] IS NOT NULL)");
            });
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.EffectiveVerdict).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.EffectiveCorrectedClassName).HasMaxLength(64);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasIndex(x => x.DetectionId).IsUnique();
            e.HasIndex(x => new { x.OrganizationUnitId, x.State });
            e.HasOne<Detection>().WithMany().HasForeignKey(x => x.DetectionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Mission>().WithMany().HasForeignKey(x => x.MissionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Flight>().WithMany().HasForeignKey(x => x.FlightId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<OrganizationUnit>().WithMany().HasForeignKey(x => x.OrganizationUnitId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<ReviewDisputeEvent>(e =>
        {
            e.ToTable(t =>
            {
                t.HasTrigger("TR_ReviewDisputeEvents_AppendOnly");
                t.HasCheckConstraint("CK_ReviewDisputeEvents_EffectiveCorrectedClass", "([EffectiveVerdict] = N'WrongClass' OR [EffectiveCorrectedClassId] IS NULL) AND ([EffectiveCorrectedClassId] IS NULL AND [EffectiveCorrectedClassName] IS NULL OR [EffectiveCorrectedClassId] IS NOT NULL AND [EffectiveCorrectedClassName] IS NOT NULL)");
            });
            e.Property(x => x.Action).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.EffectiveVerdict).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.EffectiveCorrectedClassName).HasMaxLength(64);
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => x.DisputeId);
            e.HasOne<ReviewDispute>().WithMany().HasForeignKey(x => x.DisputeId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ActorUserId).OnDelete(DeleteBehavior.Restrict);
        });

        // S10 Inspection report versions: immutable, one version number per mission (allocated under the mission lock).
        builder.Entity<InspectionReport>(e =>
        {
            e.ToTable(t => t.HasTrigger("TR_InspectionReports_AppendOnly"));
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(10);
            e.Property(x => x.Code).HasMaxLength(32).IsRequired();
            e.HasIndex(x => x.Code).IsUnique();
            e.HasIndex(x => new { x.MissionId, x.VersionNo }).IsUnique();
            e.Property(x => x.StorageKey).HasMaxLength(200).IsRequired();
            e.HasIndex(x => x.StorageKey).IsUnique();
            e.Property(x => x.Sha256).HasMaxLength(32).IsFixedLength().IsRequired();
            e.Property(x => x.SourceJson).IsRequired();
            e.HasOne<Mission>().WithMany().HasForeignKey(x => x.MissionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<OrganizationUnit>().WithMany().HasForeignKey(x => x.OrganizationUnitId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        // C06: analytics PDF versions are append-only, like Inspection reports.
        builder.Entity<AnalyticsReport>(e =>
        {
            e.ToTable(t => t.HasTrigger("TR_AnalyticsReports_AppendOnly"));
            e.Property(x => x.Code).HasMaxLength(32).IsRequired();
            e.HasIndex(x => x.Code).IsUnique();
            e.HasIndex(x => new { x.MissionId, x.VersionNo }).IsUnique();
            e.Property(x => x.TemplateId).HasMaxLength(32).IsRequired();
            e.Property(x => x.StorageKey).HasMaxLength(200).IsRequired();
            e.HasIndex(x => x.StorageKey).IsUnique();
            e.Property(x => x.Sha256).HasMaxLength(32).IsFixedLength().IsRequired();
            e.Property(x => x.SnapshotSha256).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsRequired();
            e.Property(x => x.SourceJson).IsRequired();
            e.HasOne<Mission>().WithMany().HasForeignKey(x => x.MissionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<OrganizationUnit>().WithMany().HasForeignKey(x => x.OrganizationUnitId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        // S06 mission grants: at most one CURRENT grant per (mission, PHI); revoked rows stay as history.
        builder.Entity<MissionShare>(e =>
        {
            e.ToTable(t => t.HasTrigger("TR_MissionShares_NoDelete"));
            e.Property(x => x.Grant).HasConversion<string>().HasMaxLength(10);
            e.HasIndex(x => new { x.MissionId, x.UserId }).IsUnique().HasFilter("[RevokedAtUtc] IS NULL");
            e.HasIndex(x => new { x.UserId, x.RevokedAtUtc });
            e.HasOne<Mission>().WithMany().HasForeignKey(x => x.MissionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.GrantedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.RevokedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        // D49 in-app notifications, one row per recipient.
        builder.Entity<Notification>(e =>
        {
            e.Property(x => x.Category).HasMaxLength(20);
            e.Property(x => x.Text).HasMaxLength(300);
            e.Property(x => x.Link).HasMaxLength(200);
            e.HasIndex(x => new { x.RecipientUserId, x.CreatedAtUtc });
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.RecipientUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Mission>().WithMany().HasForeignKey(x => x.MissionId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
