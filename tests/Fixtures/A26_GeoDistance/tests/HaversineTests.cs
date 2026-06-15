namespace A26_GeoDistance.Tests;

public class HaversineTests
{
    [Fact]
    public void ComputesGreatCircleDistanceLondonToParis()
    {
        var london = new GeoPoint(51.5074, -0.1278);
        var paris = new GeoPoint(48.8566, 2.3522);

        var km = Haversine.DistanceKm(london, paris);

        Assert.Equal(343.56, km, 2);
    }
}
