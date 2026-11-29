using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AeroGuard.Business.Common;
using AeroGuard.Business.Places;
using Microsoft.Extensions.Caching.Memory;

namespace AeroGuard.DataAccess.Integrations;

/// <summary>
/// Location search against a SELF-HOSTED Photon geocoder (OpenStreetMap data). The browser never calls it: queries stay
/// inside AeroGuard's network, and the public komoot/Nominatim endpoints are never used (their policies forbid production
/// autocomplete). Results are cached by normalised request, so a repeated search does not reach Photon again.
/// </summary>
public sealed class PhotonPlaceSearch(HttpClient http, GeocodingOptions options) : IPlaceSearch
{
    private const string Unavailable = "Location search is unavailable right now. You can still type the site name.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Bounded: each distinct query is one entry, so a flood of unique queries cannot grow memory without limit.
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 5_000 });

    public Task<ServiceResult<IReadOnlyList<PlaceDto>>> SearchAsync(string? query, double? nearLat, double? nearLon, CancellationToken ct)
    {
        var error = PlaceRules.ValidateQuery(query) ?? PlaceRules.ValidatePoint(nearLat, nearLon, required: false);
        if (error is not null)
            return Task.FromResult(ServiceResult<IReadOnlyList<PlaceDto>>.Fail(ServiceError.Validation, error));
        // The extract also holds the Maldives and BIOT: countrycode keeps Photon to Sri Lanka, Map() re-checks it.
        var url = $"api?q={Uri.EscapeDataString(PlaceRules.Normalize(query!).ToLowerInvariant())}&limit=8&lang=en&countrycode=LK"
                  + (nearLat is { } la && nearLon is { } lo ? $"&lat={PlaceRules.Coord(la)}&lon={PlaceRules.Coord(lo)}" : "");
        return GetAsync(url, ct);
    }

    public async Task<ServiceResult<PlaceDto>> ReverseAsync(double? lat, double? lon, CancellationToken ct)
    {
        if (PlaceRules.ValidatePoint(lat, lon, required: true) is { } error)
            return ServiceResult<PlaceDto>.Fail(ServiceError.Validation, error);
        var result = await GetAsync($"reverse?lat={PlaceRules.Coord(lat!.Value)}&lon={PlaceRules.Coord(lon!.Value)}&limit=1&lang=en", ct);
        if (!result.Succeeded)
            return ServiceResult<PlaceDto>.Fail(result.Error, result.Detail);
        return result.Value!.Count > 0
            ? ServiceResult<PlaceDto>.Ok(result.Value[0])
            : ServiceResult<PlaceDto>.Fail(ServiceError.NotFound, "No named place near this point.");
    }

    private async Task<ServiceResult<IReadOnlyList<PlaceDto>>> GetAsync(string url, CancellationToken ct)
    {
        if (_cache.TryGetValue(url, out IReadOnlyList<PlaceDto>? hit))
            return ServiceResult<IReadOnlyList<PlaceDto>>.Ok(hit!);
        if (string.IsNullOrWhiteSpace(options.PhotonBaseUrl))
            return ServiceResult<IReadOnlyList<PlaceDto>>.Fail(ServiceError.Unavailable, Unavailable);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        FeatureCollection? body;
        try
        {
            body = await http.GetFromJsonAsync<FeatureCollection>(url, Json, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return ServiceResult<IReadOnlyList<PlaceDto>>.Fail(ServiceError.Unavailable, Unavailable);
        }

        // OSM often holds a town as both a point and an area: identical lines would look like a bug, so keep the first.
        IReadOnlyList<PlaceDto> places = (body?.Features ?? []).Select(Map).OfType<PlaceDto>().DistinctBy(p => p.Label, StringComparer.OrdinalIgnoreCase).ToList();
        _cache.Set(url, places, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(options.CacheMinutes) });
        return ServiceResult<IReadOnlyList<PlaceDto>>.Ok(places);
    }

    /// <summary>Photon feature → suggestion; null for anything outside Sri Lanka or without a usable name or point.</summary>
    internal static PlaceDto? Map(Feature f)
    {
        var p = f.Properties;
        if (p is null || !string.Equals(p.CountryCode, "LK", StringComparison.OrdinalIgnoreCase) || f.Geometry?.Coordinates is not [var lon, var lat, ..])
            return null;
        var street = string.Join(' ', new[] { p.HouseNumber, p.Street }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var name = !string.IsNullOrWhiteSpace(p.Name) ? p.Name.Trim() : street;
        if (name.Length == 0)
            return null;
        // "Nallur Kandaswamy Kovil" → "Nallur Kandaswamy Kovil, Temple Road, Nallur, Jaffna, Northern Province": each part once.
        var parts = new[] { name, street, p.Locality, p.District, p.City, p.County, p.State }
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase);
        return new PlaceDto(name, string.Join(", ", parts), Math.Round(lat, 6), Math.Round(lon, 6),
            p.OsmValue ?? p.Type ?? "place", $"{p.OsmType}{p.OsmId}");
    }

    internal sealed record FeatureCollection(List<Feature>? Features);
    internal sealed record Feature(Geometry? Geometry, Properties? Properties);
    internal sealed record Geometry(double[]? Coordinates);
    internal sealed record Properties(
        string? Name, string? Street, [property: JsonPropertyName("housenumber")] string? HouseNumber, string? Locality,
        string? District, string? City, string? County, string? State, [property: JsonPropertyName("countrycode")] string? CountryCode,
        [property: JsonPropertyName("osm_type")] string? OsmType, [property: JsonPropertyName("osm_id")] long? OsmId,
        [property: JsonPropertyName("osm_value")] string? OsmValue, string? Type);
}
