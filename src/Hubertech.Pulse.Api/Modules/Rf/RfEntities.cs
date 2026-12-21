using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Hubertech.Pulse.Api.Modules.Rf;

public static class DipoleSuitability
{
    public const string Yes = "Yes";
    public const string VhfOnly = "VHF only";
    public const string Marginal = "Marginal";
    public const string No = "No";

    public static readonly IReadOnlyList<string> All = [Yes, VhfOnly, Marginal, No];

    public static string? Normalize(string? value) =>
        All.FirstOrDefault(v => string.Equals(v, value?.Trim(), StringComparison.OrdinalIgnoreCase));
}

public sealed class RfBandAllocation
{
    public Guid Id { get; set; }
    public required string ModuleName { get; set; }
    public required string Label { get; set; }
    public long StartHz { get; set; }
    public long EndHz { get; set; }
    public required string Modulation { get; set; }
    public required string DipoleSuitability { get; set; }
    public string Notes { get; set; } = string.Empty;
}

public sealed class RfLogEntry
{
    public Guid Id { get; set; }
    public DateTimeOffset CapturedUtc { get; set; }
    public required string ModuleName { get; set; }
    public long FrequencyHz { get; set; }
    public required string Mode { get; set; }
    public string? GridLocator { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double? DistanceKm { get; set; }
    public double? BearingDeg { get; set; }
    public double? SnrDb { get; set; }
    public string? CallsignOrId { get; set; }
    public string? Notes { get; set; }
    public string? SourceFileName { get; set; }
}

/// <summary>A personal link. The URL is validated on save and only ever opened by the user's browser.</summary>
public sealed class RfStationBookmark
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public required string Url { get; set; }
    public long? FrequencyHz { get; set; }
    public string? Mode { get; set; }
    public string? GridLocator { get; set; }
    public string? Notes { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
}

public static class ReceiverSources
{
    public const string Registry = "Registry";
    public const string DirectPush = "DirectPush";
}

/// <summary>
/// A public web receiver (OpenWebRX, WebSDR, KiwiSDR, NovaSDR, PhantomSDR…) from the registry or a direct push.
/// Pulse only checks that its web page answers (HEAD, then headers-only GET); it never streams audio or I/Q.
/// </summary>
public sealed class LiveReceiverNode
{
    public Guid Id { get; set; }

    /// <summary>Normalized <c>receiver_id</c> when the source gives one, otherwise <c>hostname:port</c> (lowercase).</summary>
    public required string ExternalKey { get; set; }

    public required string Name { get; set; }
    public required string Url { get; set; }
    public required string Hostname { get; set; }
    public int Port { get; set; }
    public string? GridLocator { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public long? CenterFrequencyHz { get; set; }
    public long? BandwidthHz { get; set; }
    public long? RangeStartHz { get; set; }
    public long? RangeEndHz { get; set; }
    public int Users { get; set; }
    public int MaxUsers { get; set; }
    public string Software { get; set; } = string.Empty;
    public string? Backend { get; set; }
    public string? Version { get; set; }
    public string? Antenna { get; set; }
    public string Source { get; set; } = ReceiverSources.Registry;
    public bool IsOnline { get; set; }
    public int? LatencyMs { get; set; }
    public DateTimeOffset LastCheckedUtc { get; set; }

    /// <summary>Last time a registry sync, a direct push or a successful probe saw this receiver.</summary>
    public DateTimeOffset LastSeenUtc { get; set; }

    /// <summary>Last time a direct push updated it (registry data does not overwrite a recent push).</summary>
    public DateTimeOffset? LastPushUtc { get; set; }

    public int SuccessfulProbes24h { get; set; }
    public int TotalProbes24h { get; set; }
    public int ConsecutiveProbeFailures { get; set; }

    /// <summary>Start of the current uptime window; counters are halved every 12 h, so they cover roughly the last day.</summary>
    public DateTimeOffset UptimeWindowStartUtc { get; set; }
}

public static class RfModel
{
    public const int MaxModuleNameLength = 200;
    public const int MaxLabelLength = 200;
    public const int MaxModeLength = 100;
    public const int MaxNotesLength = 2000;
    public const int MaxCallsignLength = 64;
    public const int MaxUrlLength = 2048;
    public const int MaxHostLength = 253;
    public const int MaxExternalKeyLength = MaxHostLength + 8;
    public const int MaxReceiverTextLength = 200;

    private static readonly ValueConverter<DateTimeOffset, long> UnixMs = new(
        v => v.ToUnixTimeMilliseconds(), v => DateTimeOffset.FromUnixTimeMilliseconds(v));

    private static readonly ValueConverter<DateTimeOffset?, long?> NullableUnixMs = new(
        v => v.HasValue ? v.Value.ToUnixTimeMilliseconds() : null,
        v => v.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(v.Value) : null);

    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RfBandAllocation>(e =>
        {
            e.ToTable("rf_band_allocations");
            e.HasKey(b => b.Id);
            e.Property(b => b.ModuleName).HasMaxLength(MaxModuleNameLength);
            e.Property(b => b.Label).HasMaxLength(MaxLabelLength);
            e.Property(b => b.Modulation).HasMaxLength(MaxModeLength);
            e.Property(b => b.DipoleSuitability).HasMaxLength(16);
            e.Property(b => b.Notes).HasMaxLength(MaxNotesLength);
            e.HasIndex(b => new { b.ModuleName, b.Label }).IsUnique();
            e.HasIndex(b => b.StartHz);
        });

        modelBuilder.Entity<RfLogEntry>(e =>
        {
            e.ToTable("rf_log_entries");
            e.HasKey(l => l.Id);
            e.Property(l => l.CapturedUtc).HasConversion(UnixMs);
            e.Property(l => l.ModuleName).HasMaxLength(MaxModuleNameLength);
            e.Property(l => l.Mode).HasMaxLength(MaxModeLength);
            e.Property(l => l.GridLocator).HasMaxLength(6);
            e.Property(l => l.CallsignOrId).HasMaxLength(MaxCallsignLength);
            e.Property(l => l.Notes).HasMaxLength(MaxNotesLength);
            e.Property(l => l.SourceFileName).HasMaxLength(260);
            e.HasIndex(l => l.CapturedUtc);
            e.HasIndex(l => l.FrequencyHz);
        });

        modelBuilder.Entity<RfStationBookmark>(e =>
        {
            e.ToTable("rf_station_bookmarks");
            e.HasKey(b => b.Id);
            e.Property(b => b.Name).HasMaxLength(200);
            e.Property(b => b.Url).HasMaxLength(MaxUrlLength);
            e.Property(b => b.Mode).HasMaxLength(MaxModeLength);
            e.Property(b => b.GridLocator).HasMaxLength(6);
            e.Property(b => b.Notes).HasMaxLength(MaxNotesLength);
            e.Property(b => b.CreatedUtc).HasConversion(UnixMs);
        });

        modelBuilder.Entity<LiveReceiverNode>(e =>
        {
            e.ToTable("rf_live_receivers");
            e.HasKey(n => n.Id);
            e.Property(n => n.ExternalKey).HasMaxLength(MaxExternalKeyLength);
            e.HasIndex(n => n.ExternalKey).IsUnique();
            e.Property(n => n.Name).HasMaxLength(MaxReceiverTextLength);
            e.Property(n => n.Url).HasMaxLength(MaxUrlLength);
            e.Property(n => n.Hostname).HasMaxLength(MaxHostLength);
            e.Property(n => n.GridLocator).HasMaxLength(6);
            e.Property(n => n.Software).HasMaxLength(64);
            e.Property(n => n.Backend).HasMaxLength(64);
            e.Property(n => n.Version).HasMaxLength(64);
            e.Property(n => n.Antenna).HasMaxLength(MaxReceiverTextLength);
            e.Property(n => n.Source).HasMaxLength(16);
            e.Property(n => n.LastCheckedUtc).HasConversion(UnixMs);
            e.Property(n => n.LastSeenUtc).HasConversion(UnixMs);
            e.Property(n => n.LastPushUtc).HasConversion(NullableUnixMs);
            e.Property(n => n.UptimeWindowStartUtc).HasConversion(UnixMs);
            e.HasIndex(n => n.IsOnline);
            e.HasIndex(n => n.LastSeenUtc);
        });
    }
}
