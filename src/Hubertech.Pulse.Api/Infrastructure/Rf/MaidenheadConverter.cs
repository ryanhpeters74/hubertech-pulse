namespace Hubertech.Pulse.Api.Infrastructure.Rf;

public readonly record struct GeoPoint(double Latitude, double Longitude);

public readonly record struct GreatCircle(double DistanceKm, double DistanceMi, double BearingDeg);

/// <summary>
/// Maidenhead locator system (4-character square <c>FN10</c>, 6-character subsquare <c>FN10ab</c>) and
/// spherical-earth great-circle maths. Decoding returns the center of the square/subsquare.
/// </summary>
public static class MaidenheadConverter
{
    public const double EarthRadiusKm = 6371.0088; // IUGG mean radius
    public const double KmPerMile = 1.609344;

    /// <summary>Canonical form (<c>FN10ab</c>: uppercase field, lowercase subsquare) or null when malformed.</summary>
    public static string? Normalize(string? locator)
    {
        var value = locator?.Trim();
        if (value is null || (value.Length != 4 && value.Length != 6))
        {
            return null;
        }

        var field = value[..2].ToUpperInvariant();
        if (field[0] is < 'A' or > 'R' || field[1] is < 'A' or > 'R' || !char.IsAsciiDigit(value[2]) || !char.IsAsciiDigit(value[3]))
        {
            return null;
        }
        if (value.Length == 4)
        {
            return field + value[2..4];
        }

        var sub = value[4..6].ToLowerInvariant();
        return sub[0] is < 'a' or > 'x' || sub[1] is < 'a' or > 'x' ? null : field + value[2..4] + sub;
    }

    public static bool IsValid(string? locator) => Normalize(locator) is not null;

    /// <summary>Center of the locator's square (4 chars) or subsquare (6 chars); null when malformed.</summary>
    public static GeoPoint? Decode(string? locator)
    {
        var l = Normalize(locator);
        if (l is null)
        {
            return null;
        }

        var lon = (l[0] - 'A') * 20.0 - 180 + (l[2] - '0') * 2.0;
        var lat = (l[1] - 'A') * 10.0 - 90 + (l[3] - '0');
        if (l.Length == 4)
        {
            return new GeoPoint(lat + 0.5, lon + 1.0);
        }

        lon += (l[4] - 'a') * (2.0 / 24);
        lat += (l[5] - 'a') * (1.0 / 24);
        return new GeoPoint(lat + 0.5 / 24, lon + 1.0 / 24);
    }

    /// <summary>6-character locator, or null when the coordinates are not finite or outside ±90° / ±180°.</summary>
    public static string? Encode(double latitude, double longitude)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude) || latitude is < -90 or > 90 || longitude is < -180 or > 180)
        {
            return null;
        }

        // The north pole and the antimeridian belong to the last square, not to a nonexistent "S" field.
        var lon = Math.Min(longitude + 180, 360 - 1e-9);
        var lat = Math.Min(latitude + 90, 180 - 1e-9);

        var fieldLon = (int)(lon / 20);
        var fieldLat = (int)(lat / 10);
        var squareLon = (int)(lon % 20 / 2);
        var squareLat = (int)(lat % 10);
        var subLon = (int)(lon % 2 * 12);
        var subLat = (int)(lat % 1 * 24);

        return string.Concat(
            (char)('A' + fieldLon), (char)('A' + fieldLat),
            (char)('0' + squareLon), (char)('0' + squareLat),
            (char)('a' + subLon), (char)('a' + subLat));
    }

    /// <summary>Haversine distance and initial bearing (0–360°, true north) from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static GreatCircle Between(GeoPoint from, GeoPoint to)
    {
        var φ1 = ToRadians(from.Latitude);
        var φ2 = ToRadians(to.Latitude);
        var Δφ = φ2 - φ1;
        var Δλ = ToRadians(to.Longitude - from.Longitude);

        var a = Math.Sin(Δφ / 2) * Math.Sin(Δφ / 2) + Math.Cos(φ1) * Math.Cos(φ2) * Math.Sin(Δλ / 2) * Math.Sin(Δλ / 2);
        var km = 2 * EarthRadiusKm * Math.Atan2(Math.Sqrt(a), Math.Sqrt(Math.Max(0, 1 - a)));

        var y = Math.Sin(Δλ) * Math.Cos(φ2);
        var x = Math.Cos(φ1) * Math.Sin(φ2) - Math.Sin(φ1) * Math.Cos(φ2) * Math.Cos(Δλ);
        var bearing = km < 1e-9 ? 0 : (ToDegrees(Math.Atan2(y, x)) + 360) % 360;

        return new GreatCircle(km, km / KmPerMile, bearing);
    }

    public static GreatCircle? Between(string? fromLocator, string? toLocator) =>
        Decode(fromLocator) is { } from && Decode(toLocator) is { } to ? Between(from, to) : null;

    private static double ToRadians(double degrees) => degrees * Math.PI / 180;

    private static double ToDegrees(double radians) => radians * 180 / Math.PI;
}
