using AeroGuard.Business.Places;

namespace AeroGuard.Business.Missions;

/// <summary>
/// Migration #9 / D1 (Abi, 26 Nov): a structured location for a mission or a flight site: the place a person chose in the
/// search or pinned on the map. It is never drone GPS (GPS integration is out of scope, 28 Nov). WGS84, both coordinates or
/// neither. On create and update, a null input leaves the stored location unchanged; an input without coordinates clears it.
/// </summary>
public sealed record LocationInput(string? PlaceName, string? Address, decimal? Lat, decimal? Lon, string? Source, string? OsmRef, string? DataVersion = null);

/// <summary>A stored location. A null LocationDto means "Location unavailable": no coordinates were recorded.</summary>
public sealed record LocationDto(string? PlaceName, string? Address, decimal Lat, decimal Lon, string Source, string? OsmRef, string? DataVersion);

/// <summary>Location settings (section "Location"). The flight-site warning radius around the mission location, 10 km by default.</summary>
public sealed class LocationOptions
{
    public const string Section = "Location";
    public double FlightSiteWarningRadiusKm { get; set; } = 10;
}

public static class LocationRules
{
    public const string Geocoder = "GEOCODER", MapPin = "MAP_PIN";

    /// <summary>A flight site beyond the warning radius is saved only with a recorded reason (Abi: configurable warning + override).</summary>
    public const int MinOverrideReason = 3, MaxOverrideReason = 500;

    /// <summary>R11 / DEC-A2: inspection radius 50-5000 m in 50 m steps.</summary>
    public const int MinRadiusM = 50, MaxRadiusM = 5000, RadiusStepM = 50;

    public static string? ValidateRadius(int? m) =>
        m is null || (m is >= MinRadiusM and <= MaxRadiusM && m % RadiusStepM == 0) ? null
            : $"inspectionRadiusM must be {MinRadiusM} to {MaxRadiusM} metres in {RadiusStepM} m steps.";

    public static bool HasPoint(LocationInput? l) => l is not null && (l.Lat is not null || l.Lon is not null);

    /// <summary>The first rule the input breaks, as a message safe to show; null when valid (a null input is valid).</summary>
    public static string? Validate(LocationInput? l, string field)
    {
        if (l is null)
            return null;
        if (!HasPoint(l))
            return l.Source is null && l.OsmRef is null ? null : $"{field}: source and osmRef need coordinates.";
        var point = PlaceRules.ValidatePoint((double?)l.Lat, (double?)l.Lon, required: true);
        if (point is not null)
            return $"{field}: {point}";
        if (l.Source is not (Geocoder or MapPin))
            return $"{field}: source must be GEOCODER or MAP_PIN.";
        if (l.OsmRef is not null && (l.Source != Geocoder || !IsOsmRef(l.OsmRef)))
            return $"{field}: osmRef is allowed only for GEOCODER and looks like N123, W123 or R123.";
        if (TooLong(l.PlaceName, 200) || TooLong(l.Address, 300) || TooLong(l.DataVersion, 40))
            return $"{field}: placeName is limited to 200, address to 300 and dataVersion to 40 characters, without control characters.";
        return null;
    }

    /// <summary>Great-circle distance in km (haversine), used for the flight-site radius rule.</summary>
    public static double DistanceKm(decimal lat1, decimal lon1, decimal lat2, decimal lon2)
    {
        static double Rad(decimal d) => (double)d * Math.PI / 180;
        var dLat = Rad(lat2 - lat1);
        var dLon = Rad(lon2 - lon1);
        var a = Math.Pow(Math.Sin(dLat / 2), 2) + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Pow(Math.Sin(dLon / 2), 2);
        return 2 * 6371.0088 * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    private static bool TooLong(string? s, int max) => s is not null && (s.Trim().Length > max || s.Any(char.IsControl));

    private static bool IsOsmRef(string s) => s.Length is >= 2 and <= 20 && (s[0] is 'N' or 'W' or 'R') && s[1..].All(char.IsAsciiDigit);
}
