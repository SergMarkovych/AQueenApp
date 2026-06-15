namespace A26_GeoDistance;

public readonly record struct GeoPoint(double LatitudeDegrees, double LongitudeDegrees);

public static class Haversine
{
    public const double EarthRadiusKm = 6371.0;

    public static double DistanceKm(GeoPoint a, GeoPoint b)
    {
        var lat1 = Angle.ToRadians(a.LatitudeDegrees);
        var lat2 = Angle.ToRadians(b.LatitudeDegrees);
        var dLat = Angle.ToRadians(b.LatitudeDegrees - a.LatitudeDegrees);
        var dLon = Angle.ToRadians(b.LongitudeDegrees - a.LongitudeDegrees);

        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                + Math.Cos(lat1) * Math.Cos(lat2)
                  * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);

        var c = Math.Asin(Math.Min(1.0, Math.Sqrt(h)));
        return EarthRadiusKm * c;
    }
}
