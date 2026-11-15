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
                // D56: length-based policy; composition rules off, blocklist in BlocklistPasswordValidator.
                o.Password.RequiredLength = PasswordRules.MinLength;
                o.Password.RequireDigit = false;
                o.Password.RequireLowercase = false;
                o.Password.RequireUppercase = false;
                o.Password.RequireNonAlphanumeric = false;
                o.Password.RequiredUniqueChars = 1;
                // D55: 5 failures -> 15 minute lockout.
                o.Lockout.MaxFailedAccessAttempts = 5;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                o.Lockout.AllowedForNewUsers = true;
                o.User.RequireUniqueEmail = false; // PHI may have no e-mail; uniqueness enforced per non-null value below
            })
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<AeroGuardDbContext>()
            .AddPasswordValidator<BlocklistPasswordValidator>();

        services.TryAddSingleton(TimeProvider.System);
        services.Configure<AuthOptions>(config.GetSection(AuthOptions.Section));
        services.AddScoped<AuthService>();
        services.AddScoped<IAuthService>(sp => sp.GetRequiredService<AuthService>());
        services.AddScoped<AccountService>();
        services.AddScoped<IAccountService>(sp => sp.GetRequiredService<AccountService>());
        services.AddScoped<IMissionService, MissionService>();

        // BE-3 media: private file storage, replaceable frame-extraction engine, intake service and processor.
        services.Configure<MediaOptions>(config.GetSection(MediaOptions.Section));
        var storageOptions = config.GetSection(MediaStorageOptions.Section).Get<MediaStorageOptions>() ?? new MediaStorageOptions();
        services.AddSingleton<IMediaStorage>(new FileSystemMediaStorage(storageOptions.RootPath));
        var extraction = config.GetSection(FrameExtractionOptions.Section).Get<FrameExtractionOptions>() ?? new FrameExtractionOptions();
        services.AddSingleton(extraction);
        services.TryAddSingleton<IVideoFrameExtractor>(new FfmpegFrameExtractor(extraction));
        services.AddScoped<IMediaService, MediaService>();
        services.AddScoped<FrameExtractionProcessor>();

        // BE-4 AI analysis. The mode was validated at startup (MOCK only in Development; no REAL adapter yet).
        services.Configure<AiInferenceOptions>(config.GetSection(AiInferenceOptions.Section));
        services.TryAddSingleton<IAiInferenceAdapter>(sp =>
            string.Equals(sp.GetRequiredService<IOptions<AiInferenceOptions>>().Value.Mode?.Trim(), AiInferenceOptions.ModeMock, StringComparison.OrdinalIgnoreCase)
                ? new MockInferenceAdapter()
                : new UnavailableInferenceAdapter());
        services.AddScoped<IAnalysisService, AnalysisService>();
        services.AddScoped<AnalysisProcessor>();
        services.AddScoped<AeroGuard.Business.Dashboard.IDashboardService, DashboardService>();
        services.AddScoped<DatabaseSeeder>();
        return services;
    }
}
