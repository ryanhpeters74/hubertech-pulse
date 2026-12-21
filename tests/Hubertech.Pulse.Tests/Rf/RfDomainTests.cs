using Hubertech.Pulse.Api.Infrastructure.Rf;

namespace Hubertech.Pulse.Tests.Rf;

public class MaidenheadConverterTests
{
    [Theory]
    [InlineData("FN31pr", 41.729167, -72.708333)] // W1AW, Newington CT
    [InlineData("fn31PR", 41.729167, -72.708333)] // case-insensitive
    [InlineData("FN31", 41.5, -73.0)]
    [InlineData("JO01", 51.5, 1.0)]
    [InlineData("AA00aa", -89.979167, -179.958333)]
    [InlineData("RR99xx", 89.979167, 179.958333)]
    public void Decodes_to_the_center_of_the_square(string locator, double lat, double lon)
    {
        var point = MaidenheadConverter.Decode(locator)!.Value;

        Assert.Equal(lat, point.Latitude, 5);
        Assert.Equal(lon, point.Longitude, 5);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("FN3")]
    [InlineData("FN31p")]
    [InlineData("FN31pr12")]
    [InlineData("SN31")] // fields run A–R
    [InlineData("FS31")]
    [InlineData("FNA1")]
    [InlineData("FN31yz")] // subsquares run a–x
    [InlineData("FN 31")]
    public void Malformed_locators_decode_to_null(string? locator)
    {
        Assert.Null(MaidenheadConverter.Decode(locator));
        Assert.Null(MaidenheadConverter.Normalize(locator));
    }

    [Theory]
    [InlineData(41.714775, -72.727260, "FN31pr")]
    [InlineData(51.5074, -0.1278, "IO91wm")] // London
    [InlineData(-33.8688, 151.2093, "QF56od")] // Sydney
    [InlineData(-90, -180, "AA00aa")]
    [InlineData(90, 180, "RR99xx")]
    [InlineData(0, 0, "JJ00aa")]
    public void Encodes_coordinates_to_six_characters(double lat, double lon, string expected) =>
        Assert.Equal(expected, MaidenheadConverter.Encode(lat, lon));

    [Theory]
    [InlineData(90.0001, 0)]
    [InlineData(-90.5, 0)]
    [InlineData(0, 180.0001)]
    [InlineData(0, -181)]
    [InlineData(double.NaN, 0)]
    [InlineData(0, double.PositiveInfinity)]
    public void Rejects_out_of_range_coordinates(double lat, double lon) =>
        Assert.Null(MaidenheadConverter.Encode(lat, lon));

    [Fact]
    public void Round_trips_through_the_subsquare_center()
    {
        foreach (var locator in new[] { "FN31pr", "IO91wm", "QF56od", "AA00aa", "RR99xx", "JJ00aa", "EM12kx" })
        {
            var center = MaidenheadConverter.Decode(locator)!.Value;
            Assert.Equal(locator, MaidenheadConverter.Encode(center.Latitude, center.Longitude));
        }
    }

    [Fact]
    public void Haversine_distance_and_bearing_match_known_routes()
    {
        var london = new GeoPoint(51.5074, -0.1278);
        var paris = new GeoPoint(48.8566, 2.3522);
        var path = MaidenheadConverter.Between(london, paris);
        Assert.InRange(path.DistanceKm, 343.0, 344.5);
        Assert.InRange(path.DistanceMi, 213.1, 214.1);
        Assert.InRange(path.BearingDeg, 147.5, 148.8);

        var jfk = new GeoPoint(40.6413, -73.7781);
        var lhr = new GeoPoint(51.4700, -0.4543);
        var transatlantic = MaidenheadConverter.Between(jfk, lhr);
        Assert.InRange(transatlantic.DistanceKm, 5540, 5570);
        Assert.InRange(transatlantic.BearingDeg, 50.5, 52.5);

        // A quarter of the equator, due east; then due north; then due west (bearing wraps into 0–360).
        var quarter = MaidenheadConverter.Between(new GeoPoint(0, 0), new GeoPoint(0, 90));
        Assert.Equal(Math.PI / 2 * MaidenheadConverter.EarthRadiusKm, quarter.DistanceKm, 6);
        Assert.Equal(90, quarter.BearingDeg, 6);
        Assert.Equal(0, MaidenheadConverter.Between(new GeoPoint(0, 0), new GeoPoint(10, 0)).BearingDeg, 6);
        Assert.Equal(270, MaidenheadConverter.Between(new GeoPoint(0, 0), new GeoPoint(0, -10)).BearingDeg, 6);
        Assert.Equal(0, MaidenheadConverter.Between(london, london).DistanceKm);
    }

    [Fact]
    public void Distance_between_locators_uses_their_centers()
    {
        var byLocator = MaidenheadConverter.Between("FN31pr", "IO91wm")!.Value;
        var byPoint = MaidenheadConverter.Between(MaidenheadConverter.Decode("FN31pr")!.Value, MaidenheadConverter.Decode("IO91wm")!.Value);

        Assert.Equal(byPoint, byLocator);
        Assert.InRange(byLocator.DistanceKm, 5400, 5430);
        Assert.Null(MaidenheadConverter.Between("FN31pr", "nope"));
    }
}

public class RtlSdrV3AnalyzerTests
{
    [Theory]
    [InlineData(499_999L, false, V3TunerModes.OutOfRange)]
    [InlineData(500_000L, true, V3TunerModes.DirectSampling)]
    [InlineData(14_400_000L, true, V3TunerModes.DirectSampling)]
    [InlineData(24_000_000L, true, V3TunerModes.DirectSampling)]
    [InlineData(24_000_001L, true, V3TunerModes.Quadrature)]
    [InlineData(1_420_405_751L, true, V3TunerModes.Quadrature)]
    [InlineData(1_766_000_000L, true, V3TunerModes.Quadrature)]
    [InlineData(1_766_000_001L, false, V3TunerModes.OutOfRange)]
    public void Classifies_the_boundaries(long hz, bool supported, string mode)
    {
        var result = RtlSdrV3Analyzer.Analyze(hz);

        Assert.Equal((supported, mode), (result.Supported, result.Mode));
    }

    [Fact]
    public void Direct_sampling_warns_about_gain_and_only_near_nyquist_about_mirroring()
    {
        var low = RtlSdrV3Analyzer.Analyze(500_000);
        Assert.Contains(low.Warnings, w => w.Contains("No hardware gain control"));
        Assert.Contains(low.Notes, n => n.Contains("25 MHz low-pass"));
        Assert.DoesNotContain(low.Warnings, w => w.Contains("Nyquist"));

        var nyquist = RtlSdrV3Analyzer.Analyze(14_400_000);
        Assert.Contains(nyquist.Warnings, w => w.Contains("14.4 MHz Nyquist"));

        var mirrored = RtlSdrV3Analyzer.Analyze(20_000_000);
        Assert.Contains(mirrored.Warnings, w => w.Contains("also shows up at 8.8 MHz"));
    }

    [Fact]
    public void Quadrature_mode_notes_sample_rate_and_tcxo_and_the_hydrogen_line_needs_an_lna()
    {
        var vhf = RtlSdrV3Analyzer.Analyze(24_000_001);
        Assert.Contains(vhf.Notes, n => n.Contains("2.4 MSPS") && n.Contains("4.8 MB/s"));
        Assert.Contains(vhf.Notes, n => n.Contains("1 PPM TCXO"));
        Assert.Empty(vhf.Warnings);

        var h1 = RtlSdrV3Analyzer.Analyze(1_420_405_751);
        Assert.Contains(h1.Warnings, w => w.Contains("4.5 V bias-tee") && w.Contains("180 mA") && w.Contains("LNA"));
        Assert.Empty(RtlSdrV3Analyzer.Analyze(1_400_000_000).Warnings);
    }

    [Fact]
    public void Out_of_range_explains_which_limit()
    {
        Assert.Contains("Below 500 kHz", RtlSdrV3Analyzer.Analyze(499_999).Warnings.Single());
        Assert.Contains("1,766 MHz", RtlSdrV3Analyzer.Analyze(1_766_000_001).Warnings.Single());
    }
}
