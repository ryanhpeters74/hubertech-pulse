using Hubertech.Pulse.Api.Infrastructure.Rf;

namespace Hubertech.Pulse.Api.Modules.Rf;

/// <summary>Bound from the optional <c>RfBench</c> section.</summary>
public sealed class RfBenchOptions
{
    public const string SectionName = "RfBench";

    /// <summary>Default home locator (4 or 6 characters). Empty = none; an invalid value is ignored.</summary>
    public string HomeGrid { get; set; } = string.Empty;

    public string? ValidHomeGrid => MaidenheadConverter.Normalize(HomeGrid);

    /// <summary>Sync the receiver registry and probe receivers automatically (needs <c>AutoDiscovery:Enabled</c>).</summary>
    public bool AutoDiscoverOnStartup { get; set; } = true;

    /// <summary>Receiver registries tried in order; the first that answers with a list wins.</summary>
    public List<string> RegistryUrls { get; set; } = [];

    /// <summary>Tried when every <see cref="RegistryUrls"/> entry fails (non-2xx, timeout, or no usable list).</summary>
    public string FallbackRegistryUrl { get; set; } = string.Empty;

    /// <summary>Registry statistics endpoint; shown for reference only (Pulse computes its own stats).</summary>
    public string StatsUrl { get; set; } = string.Empty;

    public int RegistrySyncMinutes { get; set; } = 5;
    public int ProbeIntervalSeconds { get; set; } = 60;
    public int ProbeConcurrency { get; set; } = 20;
    public int ProbeTimeoutSeconds { get; set; } = 4;
    public int StalePruneDays { get; set; } = 7;

    /// <summary>Optional MapLibre style URL. Blank = the built-in offline SVG world map (no tiles are requested).</summary>
    public string MapStyleUrl { get; set; } = string.Empty;

    public TimeSpan RegistrySyncInterval => TimeSpan.FromMinutes(RegistrySyncMinutes);
    public TimeSpan ProbeInterval => TimeSpan.FromSeconds(ProbeIntervalSeconds);
    public TimeSpan ProbeTimeout => TimeSpan.FromSeconds(ProbeTimeoutSeconds);

    /// <summary>Clamps intervals and limits, and drops registry/style URLs that are not absolute http(s).</summary>
    public void Normalize()
    {
        RegistrySyncMinutes = Math.Clamp(RegistrySyncMinutes, 1, 24 * 60);
        ProbeIntervalSeconds = Math.Clamp(ProbeIntervalSeconds, 15, 3600);
        ProbeConcurrency = Math.Clamp(ProbeConcurrency, 1, 64);
        ProbeTimeoutSeconds = Math.Clamp(ProbeTimeoutSeconds, 1, 30);
        StalePruneDays = Math.Clamp(StalePruneDays, 1, 365);
        RegistryUrls = RegistryUrls.Where(IsHttpUrl).Select(u => u.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        FallbackRegistryUrl = IsHttpUrl(FallbackRegistryUrl) ? FallbackRegistryUrl.Trim() : string.Empty;
        StatsUrl = IsHttpUrl(StatsUrl) ? StatsUrl.Trim() : string.Empty;
        MapStyleUrl = IsHttpUrl(MapStyleUrl) ? MapStyleUrl.Trim() : string.Empty;
    }

    private static bool IsHttpUrl(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
}

/// <summary>Hubertech.SdrSuite target allocations, seeded once per (ModuleName, Label).</summary>
public static class RfBandSeed
{
    private const string Airband = "Multi-Channel Airband / MilAir Recorder";
    private const string Nwr = "NWR SAME & Radiosonde Monitor";
    private const string Cw = "Wideband CW Skimmer";
    private const string HfNote = "HF requires long-wire antenna + Q-branch direct sampling";

    public static IReadOnlyList<RfBandAllocation> Allocations =>
    [
        Band(Airband, "VHF Civil Airband", 118_000_000, 137_000_000, "AM", DipoleSuitability.Yes),
        Band(Airband, "UHF MilAir", 225_000_000, 400_000_000, "AM", DipoleSuitability.Yes),
        Band(Nwr, "NOAA Weather Radio (SAME)", 162_400_000, 162_550_000, "NFM / 520.83 baud AFSK", DipoleSuitability.Yes),
        Band(Nwr, "Radiosondes (RS41)", 400_150_000, 405_990_000, "4800 bps GFSK", DipoleSuitability.Yes),
        Band("APRS Tactical Tracker", "APRS North America", 144_390_000, 144_390_000, "NFM / 1200 baud Bell 202 AFSK", DipoleSuitability.Yes),
        Band(Cw, "VHF CW", 144_050_000, 144_150_000, "CW", DipoleSuitability.Yes),
        Band(Cw, "40m HF CW", 7_000_000, 7_100_000, "CW", DipoleSuitability.VhfOnly, HfNote),
        Band(Cw, "20m HF CW", 14_000_000, 14_100_000, "CW", DipoleSuitability.VhfOnly, HfNote),
        Band("Meteor Scatter Detector", "VHF Meteor Scatter", 50_000_000, 108_000_000, "Narrowband Doppler", DipoleSuitability.Marginal,
            "Strong pings only; directional Yagi recommended"),
        Band("Hydrogen Line Integrator", "21 cm Hydrogen Line (H1)", 1_420_405_751, 1_420_405_751, "FFT Integration", DipoleSuitability.No,
            "Requires external dish/horn + LNA via V3 4.5 V bias-tee"),
    ];

    private static RfBandAllocation Band(string module, string label, long start, long end, string modulation, string dipole, string notes = "") =>
        new()
        {
            ModuleName = module, Label = label, StartHz = start, EndHz = end,
            Modulation = modulation, DipoleSuitability = dipole, Notes = notes,
        };
}
