using AeroGuard.Business.Media;
using AeroGuard.DataAccess.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AeroGuard.Api.Tests.Support;

/// <summary>
/// ISO-1 test isolation: every integration test host uses ONLY the AeroGuard_Test catalog (or an opt-in, new
/// AeroGuard_Test_FreshNN catalog) and a separate media root. Everything is validated before any host, migration or write; any mismatch throws (fail closed).
/// Nothing here deletes, resets or truncates anything.
/// </summary>
internal static class TestEnvironment
{
    public const string Server = @"(localdb)\MSSQLLocalDB";
    private const string DefaultDatabase = "AeroGuard_Test";
    private const string DefaultMediaRoot = @"D:\AeroGuardTIC\media-store-test";
    private const string DevelopmentDatabase = "AeroGuard";
    private const string DatabaseOverrideVariable = "AEROGUARD_TEST_DATABASE";

    /// <summary>"AeroGuard_Test", or a disposable "AeroGuard_Test_FreshNN" catalog for first-time (fresh) seeding checks.</summary>
    public static readonly string Database = ResolveDatabase();
    /// <summary>A fresh run must start from a NEW catalog and a NEW media root (checked in Apply / MigrateTestDatabase).</summary>
    public static readonly bool IsFresh = Database != DefaultDatabase;
    /// <summary>media-store-test, or media-store-test-freshNN for a fresh run, so existing test media is never reachable.</summary>
    public static readonly string MediaRoot = IsFresh ? $"{DefaultMediaRoot}-{Database[^7..].ToLowerInvariant()}" : DefaultMediaRoot;
    public static readonly string ConnectionString = $"Server={Server};Database={Database};Trusted_Connection=True;MultipleActiveResultSets=False;Encrypt=False";

    private static string ResolveDatabase()
    {
        var name = Environment.GetEnvironmentVariable(DatabaseOverrideVariable);
        if (string.IsNullOrEmpty(name))
            return DefaultDatabase;
        return System.Text.RegularExpressions.Regex.IsMatch(name, @"^AeroGuard_Test_Fresh[0-9]{2}\z")
            ? name
            : throw new InvalidOperationException($"ISO-1 isolation guard failed: {DatabaseOverrideVariable} must match AeroGuard_Test_FreshNN.");
    }

    private static readonly Lazy<bool> Migrated = new(MigrateTestDatabase, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Validates the targets, then sets process environment variables. They are read by WebApplication.CreateBuilder
    /// before Program registers services and override appsettings and user-secrets (in-memory test settings arrive
    /// too late for the connection string, allowlist and media root).
    /// </summary>
    public static void Apply()
    {
        ValidateConnectionString(ConnectionString);
        ValidateMediaRoot();
        Environment.SetEnvironmentVariable("ConnectionStrings__AeroGuard", ConnectionString);
        Environment.SetEnvironmentVariable("Database__AllowedDatabases__0", Database); // replaces "AeroGuard": dev catalog refused in-process
        Environment.SetEnvironmentVariable("MediaStorage__RootPath", MediaRoot);

        // Prove precedence BEFORE any host: rebuild the same sources WebApplication.CreateBuilder uses for these keys
        // (appsettings.json -> user-secrets -> environment variables) and require the test values to win.
        VerifyEffectiveConfiguration(new ConfigurationBuilder()
            .AddJsonFile(FindApiAppSettings(), optional: false)
            .AddUserSecrets<Program>(optional: true)
            .AddEnvironmentVariables()
            .Build());
    }

    private static string FindApiAppSettings()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "AeroGuard.Api", "appsettings.json");
            if (File.Exists(Path.Combine(dir.FullName, "AeroGuard.Backend.sln")) && File.Exists(candidate))
                return candidate;
        }
        Require(false, "src/AeroGuard.Api/appsettings.json not found for the precedence check");
        return string.Empty;
    }

    /// <summary>Applies the existing migrations to AeroGuard_Test once per process, before any test host is built.</summary>
    public static void EnsureMigrated() => _ = Migrated.Value;

    /// <summary>Effective configuration check before the host is built (catches any precedence surprise).</summary>
    public static void VerifyEffectiveConfiguration(IConfiguration config)
    {
        Require(config.GetConnectionString("AeroGuard") == ConnectionString, "effective connection string");
        var allowed = config.GetSection("Database:AllowedDatabases").Get<string[]>() ?? [];
        Require(
            allowed.Length == 1 &&
            string.Equals(allowed[0], Database, StringComparison.Ordinal),
            $"effective Database:AllowedDatabases must be exactly [{Database}]");
        Require(SamePath(config["MediaStorage:RootPath"], MediaRoot), "effective MediaStorage:RootPath");
    }

    /// <summary>Resolved-service check after the host is built and before any test uses it.</summary>
    public static void VerifyResolvedServices(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var connection = scope.ServiceProvider.GetRequiredService<AeroGuardDbContext>().Database.GetDbConnection();
        Require(connection.Database == Database && string.Equals(connection.DataSource, Server, StringComparison.OrdinalIgnoreCase),
            $"resolved database is {connection.DataSource}/{connection.Database}");
        var probe = scope.ServiceProvider.GetRequiredService<IMediaStorage>().GetLocalPath("staging/iso1-probe");
        Require(probe.StartsWith(MediaRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "resolved media root");
    }

    /// <summary>
    /// Removes the background workers from a test host (any registration form), then fails closed if one remains.
    /// </summary>
    public static void RemoveBackgroundWorkers(IServiceCollection services, IReadOnlyCollection<Type> workers)
    {
        bool IsWorker(ServiceDescriptor d)
        {
            var type = d.IsKeyedService
                ? d.KeyedImplementationType ?? d.KeyedImplementationInstance?.GetType() ?? d.KeyedImplementationFactory?.Method.ReturnType
                : d.ImplementationType ?? d.ImplementationInstance?.GetType() ?? d.ImplementationFactory?.Method.ReturnType;
            return type is not null && workers.Any(w => w.IsAssignableFrom(type));
        }

        foreach (var descriptor in services.Where(IsWorker).ToList())
            services.Remove(descriptor);
        Require(!services.Any(IsWorker), "a background worker is still registered in the test host");
    }

    private static void ValidateConnectionString(string connectionString)
    {
        var b = new SqlConnectionStringBuilder(connectionString);
        Require(b.DataSource == Server && b.InitialCatalog == Database
                && !string.Equals(b.InitialCatalog, DevelopmentDatabase, StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrEmpty(b.AttachDBFilename) && b.IntegratedSecurity, "test connection string");
        DatabaseNameGuard.EnsureAllowed(connectionString, [Server], [Database]);
    }

    private static void ValidateMediaRoot()
    {
        Require(Path.IsPathFullyQualified(MediaRoot) && SamePath(MediaRoot, MediaRoot.TrimEnd('\\')), "test media root");
        // The developer's media root (user-secrets) must not equal, contain or sit inside the test root.
        // Overlap checks run on every call.
        RequireNoOverlap(new ConfigurationBuilder().AddUserSecrets<Program>(optional: true).Build()["MediaStorage:RootPath"],
            "the development media store");
        if (IsFresh)
        {
            RequireNoOverlap(DefaultMediaRoot, "the existing test media store");
            _ = FreshMediaPreflight.Value; // empty-root check: once per process, before any test has written media
        }
    }

    private static readonly Lazy<bool> FreshMediaPreflight = new(() =>
    {
        Require(!Directory.Exists(MediaRoot) || !Directory.EnumerateFileSystemEntries(MediaRoot).Any(),
            $"fresh media root {MediaRoot} must be new or empty");
        return true;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    private static void RequireNoOverlap(string? otherRoot, string what)
    {
        if (string.IsNullOrWhiteSpace(otherRoot))
            return;
        var other = Path.GetFullPath(otherRoot).TrimEnd('\\') + '\\';
        var test = MediaRoot + '\\';
        Require(!other.StartsWith(test, StringComparison.OrdinalIgnoreCase) && !test.StartsWith(other, StringComparison.OrdinalIgnoreCase),
            $"test media root overlaps {what}");
    }

    private static bool MigrateTestDatabase()
    {
        var options = new DbContextOptionsBuilder<AeroGuardDbContext>().UseSqlServer(ConnectionString).Options;
        using var db = new AeroGuardDbContext(options);
        Require(db.Database.GetDbConnection().Database == Database, "migration target");
        if (IsFresh) // a reused catalog would not test first-time seeding; runs once per process (Migrated Lazy)
            Require(!db.GetService<IRelationalDatabaseCreator>().Exists(), $"{Database} already exists; a fresh run needs a new, unused catalog");
        db.Database.Migrate(); // creates the selected test catalog only if missing; applies existing migrations; never drops
        return true;
    }

    private static bool SamePath(string? a, string b) =>
        !string.IsNullOrWhiteSpace(a) && string.Equals(Path.GetFullPath(a).TrimEnd('\\'), b, StringComparison.OrdinalIgnoreCase);

    private static void Require(bool ok, string what)
    {
        if (!ok)
            throw new InvalidOperationException(
                $"ISO-1 isolation guard failed: {what}. Integration tests may use only {Server}/{Database} and {MediaRoot}.");
    }
}
