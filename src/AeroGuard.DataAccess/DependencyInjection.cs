using AeroGuard.Business.Accounts;
using AeroGuard.Business.Analysis;
using AeroGuard.Business.Auth;
using AeroGuard.Business.Media;
using AeroGuard.Business.Missions;
using AeroGuard.DataAccess.Integrations;
using AeroGuard.Business.Security;
using AeroGuard.DataAccess.Data;
using AeroGuard.DataAccess.Identity;
using AeroGuard.DataAccess.Seeding;
using AeroGuard.DataAccess.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AeroGuard.DataAccess;

public static class DependencyInjection
{
    public const string ConnectionStringName = "AeroGuard";

    /// <summary>
    /// Registers SQL Server persistence and Identity. Fails closed when the connection string is missing
    /// or targets a server/database outside the allowlist. Never runs migrations at startup.
    /// </summary>
    public static IServiceCollection AddDataAccess(this IServiceCollection services, IConfiguration config)
    {
        var connectionString = config.GetConnectionString(ConnectionStringName)
            ?? throw new InvalidOperationException(
                $"ConnectionStrings:{ConnectionStringName} is not configured. Use user-secrets or environment variables; never commit it.");

        var dbOptions = config.GetSection(DatabaseOptions.Section).Get<DatabaseOptions>() ?? new DatabaseOptions();
        DatabaseNameGuard.EnsureAllowed(connectionString, dbOptions.AllowedServers, dbOptions.AllowedDatabases);

        services.AddDbContext<AeroGuardDbContext>(o => o.UseSqlServer(connectionString));

        services.AddIdentityCore<ApplicationUser>(o =>
            {
                // D56-A1 (25 Nov 2026): 8–128, upper, lower, digit, special, 4 distinct. Identity's own checks mirror
                // PasswordRules; BlocklistPasswordValidator applies the exact rules (ASCII classes, special set, blocklist).
                o.Password.RequiredLength = PasswordRules.MinLength;
                o.Password.RequireDigit = true;
                o.Password.RequireLowercase = true;
                o.Password.RequireUppercase = true;
                o.Password.RequireNonAlphanumeric = true;
                o.Password.RequiredUniqueChars = PasswordRules.MinDistinct;
                // D55: 5 failures -> 15 minute lockout.
                o.Lockout.MaxFailedAccessAttempts = 5;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                o.Lockout.AllowedForNewUsers = true;
                o.User.RequireUniqueEmail = false; // PHI may have no e-mail; uniqueness enforced per non-null value below
            })
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<AeroGuardDbContext>()
            .AddPasswordValidator<BlocklistPasswordValidator>();

        // AUTH-SMTP: fails closed at startup on an unusable e-mail configuration; Mode defaults to Disabled.
        services.AddOptions<EmailOptions>().Bind(config.GetSection(EmailOptions.Section))
            .Validate(o => o.Validate() is null, "Email configuration is invalid (see EmailOptions.Validate).")
            .ValidateOnStart();
        services.AddSingleton<EmailOutbox>();
        services.AddSingleton<IEmailOutbox>(sp => sp.GetRequiredService<EmailOutbox>());
        services.AddSingleton<IRecipientAuthorizer, RecipientAuthorizer>();
        services.TryAddSingleton<IEmailSender, SmtpEmailSender>();
        services.AddScoped<IAccountRecoveryService, AccountRecoveryService>();
        services.AddScoped<EmailOutboxLedger>();
        services.Configure<EmailVerificationGateOptions>(config.GetSection(EmailVerificationGateOptions.Section));
        services.AddScoped<IEmailVerificationGate, EmailVerificationGate>();

        services.TryAddSingleton(TimeProvider.System);
        services.Configure<AuthOptions>(config.GetSection(AuthOptions.Section));
        services.AddScoped<AuthService>();
        services.AddScoped<IAuthService>(sp => sp.GetRequiredService<AuthService>());
        services.AddScoped<AccountService>();
        services.AddScoped<IAccountService>(sp => sp.GetRequiredService<AccountService>());
        services.AddScoped<IMissionService, MissionService>();

        // BE-3 media: private file storage, replaceable frame-extraction engine, intake service and processor.
        services.Configure<MediaOptions>(config.GetSection(MediaOptions.Section));
        services.AddOptions<AeroGuard.Business.Missions.LocationOptions>().Bind(config.GetSection(AeroGuard.Business.Missions.LocationOptions.Section))
            .Validate(o => o.FlightSiteWarningRadiusKm is > 0 and <= 500, "Location:FlightSiteWarningRadiusKm must be more than 0 and at most 500 km.")
            .ValidateOnStart();
        var storageOptions = config.GetSection(MediaStorageOptions.Section).Get<MediaStorageOptions>() ?? new MediaStorageOptions();
        services.AddSingleton<IMediaStorage>(new FileSystemMediaStorage(storageOptions.RootPath));
        var extraction = config.GetSection(FrameExtractionOptions.Section).Get<FrameExtractionOptions>() ?? new FrameExtractionOptions();
        services.AddSingleton(extraction);
        services.TryAddSingleton<IVideoFrameExtractor>(new FfmpegFrameExtractor(extraction));
        services.AddScoped<IMediaService, MediaService>();
        services.AddScoped<FrameExtractionProcessor>();

        // BE-4 AI analysis. The mode was validated at startup (MOCK only in Development; FastApi = REAL).
        services.Configure<AiInferenceOptions>(config.GetSection(AiInferenceOptions.Section));
        services.AddOptions<AiInferenceOptions>()
            .Validate(o => o.ReviewConfidenceThreshold is null or (> 0 and < 1), "AiInference:ReviewConfidenceThreshold must be empty or between 0 and 1.")
            .ValidateOnStart();
        services.TryAddSingleton<IAiInferenceAdapter>(sp =>
        {
            var ai = sp.GetRequiredService<IOptions<AiInferenceOptions>>().Value;
            var mode = ai.Mode?.Trim();
            if (string.Equals(mode, AiInferenceOptions.ModeMock, StringComparison.OrdinalIgnoreCase))
                return new MockInferenceAdapter();
            if (string.Equals(mode, AiInferenceOptions.ModeFastApi, StringComparison.OrdinalIgnoreCase))
                // The worker applies AiInference:TimeoutSeconds per call; the client itself never times out first.
                return new FastApiInferenceAdapter(
                    new HttpClient { BaseAddress = new Uri(ai.FastApi.BaseUrl), Timeout = Timeout.InfiniteTimeSpan }, ai.FastApi);
            return new UnavailableInferenceAdapter();
        });
        // Location search (prototype, Abi 25 Nov): self-hosted Photon only; an empty URL answers 503 instead of searching.
        services.Configure<AeroGuard.Business.Places.GeocodingOptions>(config.GetSection(AeroGuard.Business.Places.GeocodingOptions.Section));
        services.TryAddSingleton<AeroGuard.Business.Places.IPlaceSearch>(sp =>
        {
            var geocoding = sp.GetRequiredService<IOptions<AeroGuard.Business.Places.GeocodingOptions>>().Value;
            return new PhotonPlaceSearch(new HttpClient
            {
                BaseAddress = string.IsNullOrWhiteSpace(geocoding.PhotonBaseUrl) ? null : new Uri(geocoding.PhotonBaseUrl.TrimEnd('/') + "/"),
            }, geocoding);
        });
        services.AddScoped<IAnalysisService, AnalysisService>();
        services.AddScoped<AnalysisProcessor>();
        services.AddScoped<FlightProgress>();
        services.AddScoped<AeroGuard.Business.Reports.IReportService, ReportService>();
        services.AddScoped<AeroGuard.Business.Missions.IShareService, ShareService>();
        services.AddScoped<MissionInsightService>();
        services.AddScoped<AeroGuard.Business.Missions.IMissionInsightService>(sp => sp.GetRequiredService<MissionInsightService>());
        services.AddScoped<AeroGuard.Business.Missions.INotificationService>(sp => sp.GetRequiredService<MissionInsightService>());
        // QuestPDF Community licence (free below USD 1M annual revenue; Thikal/Abi to confirm it fits the project).
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        // Names/comments may use Sinhala/Tamil; no such font is embedded yet, so missing glyphs render blank instead of failing.
        QuestPDF.Settings.ThrowOnMissingTextGlyphs = false;
        services.AddScoped<AeroGuard.Business.Review.IReviewService, ReviewService>();
        services.AddScoped<AeroGuard.Business.Review.IMissedRiskService, MissedRiskService>();
        services.AddScoped<AeroGuard.Business.Dashboard.IDashboardService, DashboardService>();
        services.AddScoped<DatabaseSeeder>();
        return services;
    }

    /// <summary>
    /// Fails startup while migrations are pending. On an outdated schema the API still answered /health while the
    /// workers could not write, so the problem stayed hidden. Checks only; it never applies migrations.
    /// </summary>
    public static async Task EnsureDatabaseUpToDateAsync(this IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var pending = (await scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>().Database.GetPendingMigrationsAsync()).ToList();
        if (pending.Count > 0)
            throw new InvalidOperationException(
                $"The database has {pending.Count} pending migration(s): {string.Join(", ", pending)}. " +
                "Apply them with `dotnet ef database update` before starting the API.");
    }
}
