using System.Text.RegularExpressions;

namespace AeroGuard.Models.Identity;

/// <summary>D25 server-generated, immutable public codes: mission AG-M-000001, flight AG-M-000001-F01.</summary>
public static partial class OperationalCodes
{
    public const int MaxFlightsPerMission = 99; // D25 two-digit suffix; overflow is refused, never wrapped (OPS-G03)

    public static string Mission(long sequenceValue)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sequenceValue, 1);
        return $"AG-M-{sequenceValue:D6}";
    }

    public static string Flight(string missionCode, int flightNo)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(flightNo, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(flightNo, MaxFlightsPerMission);
        return $"{missionCode}-F{flightNo:D2}";
    }

    public static bool IsMissionCode(string? value) => value is not null && MissionPattern().IsMatch(value);
    public static bool IsFlightCode(string? value) => value is not null && FlightPattern().IsMatch(value);

    [GeneratedRegex(@"^AG-M-\d{6,13}$")]
    private static partial Regex MissionPattern();

    [GeneratedRegex(@"^AG-M-\d{6,13}-F\d{2}$")]
    private static partial Regex FlightPattern();
}
