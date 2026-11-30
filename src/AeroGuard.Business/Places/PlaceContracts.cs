using System.Globalization;
using AeroGuard.Business.Common;

namespace AeroGuard.Business.Places;

/// <summary>
/// One place suggestion from the self-hosted geocoder. The data is OpenStreetMap (ODbL), so every screen that shows it
/// carries the "© OpenStreetMap contributors" attribution. Lat/Lon are the geocoder's point for the place, never drone GPS.
/// </summary>
public sealed record PlaceDto(string Name, string Label, double Lat, double Lon, string Kind, string OsmRef);

/// <summary>Location search for mission and flight forms (Abi, 25 Nov: prototype workstream).</summary>
public interface IPlaceSearch
{
    /// <summary>Suggestions for typed text, Sri Lanka only; an optional point ranks nearby places first.</summary>
    Task<ServiceResult<IReadOnlyList<PlaceDto>>> SearchAsync(string? query, double? nearLat, double? nearLon, CancellationToken ct);

    /// <summary>The nearest named place for a point the user dropped on the map.</summary>
    Task<ServiceResult<PlaceDto>> ReverseAsync(double? lat, double? lon, CancellationToken ct);
}

public sealed class GeocodingOptions
{
    public const string Section = "Geocoding";

    /// <summary>Base URL of AeroGuard's own Photon instance (not a public endpoint). Empty switches search off (503).</summary>
    public string? PhotonBaseUrl { get; set; }
    public int TimeoutSeconds { get; set; } = 3;
    public int CacheMinutes { get; set; } = 10;
}

/// <summary>Input rules shared by the search adapter and its tests.</summary>
public static class PlaceRules
{
    public const int MinQuery = 2, MaxQuery = 100;

    // Sri Lanka with a small margin for its coastal waters; anything outside is a client error.
    public const double MinLat = 5.5, MaxLat = 10.2, MinLon = 79.3, MaxLon = 82.2;

    public static string? ValidateQuery(string? query)
    {
        var q = query?.Trim() ?? "";
        if (q.Length < MinQuery || q.Length > MaxQuery)
            return $"q must be {MinQuery}-{MaxQuery} characters.";
        return q.Any(char.IsControl) ? "q must not contain control characters." : null;
    }

    public static string? ValidatePoint(double? lat, double? lon, bool required)
    {
        if (lat is null && lon is null)
            return required ? "lat and lon are required." : null;
        if (lat is not { } la || lon is not { } lo)
            return "lat and lon must be given together.";
        return la is >= MinLat and <= MaxLat && lo is >= MinLon and <= MaxLon ? null : "lat/lon must be inside Sri Lanka.";
    }

    /// <summary>Trimmed, single-spaced text: the same search always hits the same cache entry.</summary>
    public static string Normalize(string query) => string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static string Coord(double value) => value.ToString("F5", CultureInfo.InvariantCulture);
}
