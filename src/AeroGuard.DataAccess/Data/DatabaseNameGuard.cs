using Microsoft.Data.SqlClient;

namespace AeroGuard.DataAccess.Data;

public class DatabaseOptions
{
    public const string Section = "Database";
    public string[] AllowedServers { get; set; } = [];
    public string[] AllowedDatabases { get; set; } = [];
}

/// <summary>
/// Fail-closed check that the configured connection targets an allowlisted server AND database
/// (S04 §04.12 Gate 3). Prevents accidentally pointing the app or migrations at any other catalog.
/// </summary>
public static class DatabaseNameGuard
{
    public static void EnsureAllowed(string connectionString, IReadOnlyCollection<string> allowedServers, IReadOnlyCollection<string> allowedDatabases)
    {
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException)
        {
            throw new InvalidOperationException("Database connection string is malformed.", ex);
        }

        var server = Normalize(builder.DataSource);
        var database = builder.InitialCatalog;

        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(database))
            throw new InvalidOperationException("Database connection string must name both a server and a database.");

        if (!allowedServers.Any(s => Normalize(s) == server))
            throw new InvalidOperationException($"Database server '{builder.DataSource}' is not in Database:AllowedServers.");

        if (!allowedDatabases.Contains(database, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Database '{database}' is not in Database:AllowedDatabases.");
    }

    private static string Normalize(string? server) =>
        (server ?? string.Empty).Trim().Replace("tcp:", string.Empty, StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
}
