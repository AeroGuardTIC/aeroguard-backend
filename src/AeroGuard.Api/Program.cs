using System.Threading.RateLimiting;
using AeroGuard.Api.Infrastructure;
using AeroGuard.Api.Security;
using AeroGuard.Business.Auth;
using AeroGuard.DataAccess;
using AeroGuard.DataAccess.Seeding;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// RFC 7807 ProblemDetails for errors and empty error responses; no stack traces outside Development.
builder.Services.AddProblemDetails();

// Liveness only (no database probe), anonymous by explicit mapping below.
builder.Services.AddHealthChecks();

// Media must live outside the application/web root so it can never be served as a static file.
var mediaRoot = builder.Configuration[$"{AeroGuard.DataAccess.Integrations.MediaStorageOptions.Section}:RootPath"];
if (string.IsNullOrWhiteSpace(mediaRoot) || !Path.IsPathFullyQualified(mediaRoot)
    || Path.GetFullPath(mediaRoot).StartsWith(Path.GetFullPath(builder.Environment.ContentRootPath), StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("MediaStorage:RootPath must be an absolute directory outside the application content root.");

// SQL Server + Identity + media. Fails closed on a missing or non-allowlisted connection string.
builder.Services.AddDataAccess(builder.Configuration);
builder.Services.AddHostedService<AeroGuard.Api.Workers.FrameExtractionWorker>();
builder.Services.AddHostedService<AeroGuard.Api.Workers.AnalysisWorker>();
builder.Services.AddHostedService<AeroGuard.Api.Workers.EmailDispatchWorker>();

// ---- Authentication: short-lived JWT access token + per-request session check (D48) ----
builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.Section));
var jwt = builder.Configuration.GetSection(JwtOptions.Section).Get<JwtOptions>() ?? new JwtOptions();
var signingKey = jwt.GetKey(); // throws at startup when the key is missing or too short
builder.Services.AddSingleton<ITokenIssuer, JwtTokenIssuer>();
// Media playback tokens. shortcut: default Data Protection key ring (per machine/user profile); persist keys to a shared
// location before running more than one API instance, or tokens issued by one instance fail on another.
builder.Services.AddDataProtection();
builder.Services.AddSingleton<PlaybackTokens>();
// AUTH-SMTP reset and e-mail verification tokens: Data Protection tokens bound to the security stamp, never stored.
new IdentityBuilder(typeof(AeroGuard.DataAccess.Identity.ApplicationUser), typeof(IdentityRole<Guid>), builder.Services)
    .AddDefaultTokenProviders();
builder.Services.Configure<DataProtectionTokenProviderOptions>(o => o.TokenLifespan = TimeSpan.FromMinutes(
    Math.Clamp(builder.Configuration.GetValue($"{EmailOptions.Section}:TokenLifetimeMinutes", 30), 5, 60)));

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false;
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwt.Issuer,
            ValidateAudience = true,
            ValidAudience = jwt.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = signingKey,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = AeroGuardClaims.Subject,
            RoleClaimType = AeroGuardClaims.Role,
        };
        o.Events = new JwtBearerEvents
        {
            // Logout, revocation, role change, password change or disable reject earlier tokens immediately.
            OnTokenValidated = async ctx =>
            {
                var principal = ctx.Principal;
                var ok = Guid.TryParse(principal?.FindFirst(AeroGuardClaims.Subject)?.Value, out var userId)
                         & Guid.TryParse(principal?.FindFirst(AeroGuardClaims.Session)?.Value, out var sessionId);
                var auth = ctx.HttpContext.RequestServices.GetRequiredService<IAuthService>();
                if (!ok || !await auth.IsSessionActiveAsync(userId, sessionId, ctx.HttpContext.RequestAborted))
                    ctx.Fail("Session is no longer active.");
            },
            // Always a handled 401 ProblemDetails, never a 500.
            OnChallenge = async ctx =>
            {
                ctx.HandleResponse();
                await ApiProblems.WriteAsync(ctx.HttpContext, StatusCodes.Status401Unauthorized, "AUTHENTICATION_REQUIRED", "Authentication required");
            },
            OnForbidden = ctx =>
                ApiProblems.WriteAsync(ctx.HttpContext, StatusCodes.Status403Forbidden, "FORBIDDEN", "Forbidden"),
        };
    });

// Deny by default: every endpoint requires an authenticated user unless explicitly [AllowAnonymous].
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

// ---- Abuse protection for anonymous auth endpoints (D55 complements Identity lockout) ----
builder.Services.AddRateLimiter(o =>
{
    o.OnRejected = (ctx, _) => new ValueTask(
        ApiProblems.WriteAsync(ctx.HttpContext, StatusCodes.Status429TooManyRequests, "RATE_LIMITED", "Too many requests"));
    o.AddPolicy(RateLimitPolicies.Auth, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = http.RequestServices.GetRequiredService<IConfiguration>().GetValue("RateLimiting:AuthPermitPerMinute", 10),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));
    // Typing sends one search per pause (the UI waits ~250 ms), so a person stays far below this.
    // shortcut: partitioned by client IP because the limiter runs before authentication; several PHIs behind one
    // office NAT share it. Move to a per-user partition (limiter after UseAuthentication) before production.
    o.AddPolicy(RateLimitPolicies.Places, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = http.RequestServices.GetRequiredService<IConfiguration>().GetValue("RateLimiting:PlacesPermitPerMinute", 120),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));
});
builder.Services.Configure<AeroGuard.Api.Controllers.MapTilesOptions>(builder.Configuration.GetSection(AeroGuard.Api.Controllers.MapTilesOptions.Section));

// ---- CORS for the Angular app: explicit origins only, credentials allowed for the refresh cookie ----
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
if (allowedOrigins.Length > 0)
{
    builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
        .WithOrigins(allowedOrigins)
        .WithHeaders("Authorization", "Content-Type", AuthCookies.CsrfHeader)
        .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE")
        .AllowCredentials()));
}

var app = builder.Build();

// AI mode fails closed against the final configuration: MOCK only in Development; FastApi needs URL + key (S08 §08.7).
AeroGuard.Business.Analysis.AiInferenceOptions.ValidateMode(
    app.Configuration[$"{AeroGuard.Business.Analysis.AiInferenceOptions.Section}:Mode"], app.Environment.IsDevelopment(),
    app.Configuration.GetSection($"{AeroGuard.Business.Analysis.AiInferenceOptions.Section}:FastApi").Get<AeroGuard.Business.Analysis.FastApiInferenceOptions>());

// Refuse to start or seed on an outdated schema. Migrations remain a separate, approved `dotnet ef database update` step.
await app.Services.EnsureDatabaseUpToDateAsync();

// `dotnet run -- --seed`: idempotent reference data + bootstrap super admin from configuration, then exit.
if (args.Contains("--seed"))
{
    using var scope = app.Services.CreateScope();
    foreach (var line in await scope.ServiceProvider.GetRequiredService<DatabaseSeeder>().SeedAsync())
        Console.WriteLine($"seed: {line}");
    return;
}

// F9 (Decision 7.2): offline Super Admin recovery from the server console, then exit. Real use needs Abi's written approval.
if (args.Contains(SuperAdminRecoveryCommand.Flag))
{
    Environment.ExitCode = await SuperAdminRecoveryCommand.RunAsync(app.Services, args, Console.Out, Console.Error);
    return;
}

app.UseSecurityHeaders(); // first, so error, 401 and health responses carry the headers too
app.UseExceptionHandler();
app.UseStatusCodePages();

if (!app.Environment.IsDevelopment())
    app.UseHsts();

// OpenAPI document is Development-only; never mapped in Production.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();
}

app.UseHttpsRedirection();

if (allowedOrigins.Length > 0)
    app.UseCors();

app.UseRateLimiter();
app.UseAuthentication();
app.UsePasswordChangeGate(); // temporary-password sessions can only replace the password
app.UseEmailVerificationGate(); // I-F4: off unless EmailVerificationGate:Enabled and Smtp delivery are configured
app.UseAuthorization();

app.MapHealthChecks("/health").AllowAnonymous();
app.MapControllers();

app.Run();

public partial class Program;
