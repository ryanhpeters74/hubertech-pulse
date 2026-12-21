using System.Globalization;
using Hubertech.Pulse.Api.Infrastructure.Rf.Streaming;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Hubertech.Pulse.Api.Modules.Rf;

/// <summary>
/// RfBench: the live receiver explorer (registry sync and reachability probes, see <see cref="RfReceiverDiscoveryService"/>)
/// plus the offline V3 bench tools. Probes go through the SSRF-guarded <c>rf-probe</c> client; bookmark and receiver
/// URLs are only ever opened by the user's browser. The one exception is the loopback-only live tuning relay
/// (<see cref="RfStreamEndpoints"/>), which streams spectrum and audio from a supported receiver row on request and stores nothing.
/// </summary>
public static class RfBenchModule
{
    public static IServiceCollection AddRfBench(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RfBenchOptions>().Bind(configuration.GetSection(RfBenchOptions.SectionName))
            .PostConfigure(o => o.Normalize());

        // Probe client: connect-time IP checks on every connection, no redirects; the per-probe timeout is enforced by
        // ReceiverProber, so the client timeout is only a backstop.
        services.AddHttpClient(ReceiverProber.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(sp => ReceiverProber.CreatePrimaryHandler(
                sp.GetRequiredService<SafeUrlValidator>(), TimeSpan.FromSeconds(10)));
        services.AddSingleton<ReceiverProber>();
        services.AddSingleton<RfReceiverDiscoveryService>();
        services.AddHostedService(sp => sp.GetRequiredService<RfReceiverDiscoveryService>());
        // Live tuning relay (loopback only, one volunteer slot per session; see RfStreamEndpoints).
        services.AddOptions<ReceiverStreamingOptions>().Bind(configuration.GetSection(ReceiverStreamingOptions.SectionName))
            .PostConfigure(o => o.Normalize());
        services.AddSingleton<ReceiverStreamGate>();
        services.AddSingleton<ReceiverStreamTransport>();
        services.AddSingleton<IReceiverStreamAdapter, UberSdrStreamAdapter>();
        services.AddSingleton<ReceiverStreamAdapterRegistry>();
        services.AddScoped<IDashboardModuleSummaryProvider, RfBenchDashboardProvider>();
        services.AddScoped<ISearchProvider, RfBenchSearchProvider>();
        return services;
    }

    /// <summary>
    /// Adds any Hubertech.SdrSuite allocation that is missing, keyed by (ModuleName, Label). Existing rows, including ones
    /// edited through <c>/api/rf/bands/import</c>, are left alone, so restarts never duplicate or revert anything.
    /// </summary>
    public static async Task<int> EnsureRfBandAllocationsAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        if (scope.ServiceProvider.GetRequiredService<PulseDatabaseInfo>().IsInMemory)
        {
            return 0; // ":memory:" gives every connection a fresh, empty database: nothing would persist.
        }
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var existing = (await db.RfBandAllocations.Select(b => new { b.ModuleName, b.Label }).ToListAsync(ct))
            .Select(b => (b.ModuleName, b.Label)).ToHashSet();

        var added = 0;
        foreach (var band in RfBandSeed.Allocations)
        {
            if (existing.Add((band.ModuleName, band.Label)))
            {
                band.Id = Guid.CreateVersion7();
                db.RfBandAllocations.Add(band);
                added++;
            }
        }
        if (added > 0)
        {
            await db.SaveChangesAsync(ct);
        }
        return added;
    }
}

public sealed class RfBenchDashboardProvider(PulseDbContext db, RfReceiverDiscoveryService discovery) : IDashboardModuleSummaryProvider
{
    public string ModuleKey => "rf";
    public string DisplayName => "RF Bench";
    public string RoutePath => "/rf";

    public async Task<ModuleSummaryDto> GetSummaryAsync(CancellationToken ct)
    {
        var bands = await db.RfBandAllocations.CountAsync(ct);
        var receivers = await db.RfLiveReceivers.AsNoTracking()
            .Select(n => new { n.IsOnline, n.Users, n.LatencyMs, n.LastCheckedUtc }).ToListAsync(ct);
        var online = receivers.Where(n => n.IsOnline).ToList();
        var listeners = online.Sum(n => n.Users);
        var median = RfStats.Median(online.Select(n => n.LatencyMs));
        var lastProbe = receivers.Count == 0 ? (DateTimeOffset?)null : receivers.Max(n => n.LastCheckedUtc);
        if (lastProbe == DateTimeOffset.UnixEpoch)
        {
            lastProbe = null;
        }

        string headline;
        var status = ModuleSummaryStatus.Ok;
        if (receivers.Count == 0)
        {
            headline = discovery.AutoEnabled
                ? "No receivers yet. The live list fills in shortly after launch."
                : "No receivers yet. Use Refresh on the RF page to load the public receiver list.";
        }
        else if (online.Count == 0)
        {
            headline = $"None of {receivers.Count} receivers answered the last probe.";
            status = ModuleSummaryStatus.Warning;
        }
        else
        {
            headline = $"{online.Count} of {receivers.Count} web receivers online, {listeners} listening.";
        }

        static string N(int value) => value.ToString(CultureInfo.InvariantCulture);
        return new ModuleSummaryDto(ModuleKey, DisplayName, RoutePath, status, headline,
        [
            new("Online Nodes", N(online.Count)),
            new("Active Listeners", N(listeners)),
            new("Median Latency", median is { } m ? N(m) : "—", median is null ? null : "ms"),
            new("Bands", N(bands)),
        ], lastProbe ?? DateTimeOffset.UtcNow);
    }
}

public static class RfStats
{
    public static int? Median(IEnumerable<int?> values)
    {
        var sorted = values.Where(v => v.HasValue).Select(v => v!.Value).Order().ToList();
        if (sorted.Count == 0)
        {
            return null;
        }
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (int)Math.Round((sorted[mid - 1] + sorted[mid]) / 2.0, MidpointRounding.AwayFromZero);
    }
}

public sealed class RfBenchSearchProvider(PulseDbContext db) : ISearchProvider
{
    public string ModuleKey => "rf";

    public async Task<IReadOnlyList<GlobalSearchHitDto>> SearchAsync(string query, int limit, CancellationToken ct)
    {
        var pattern = RfEndpoints.Like(query.Trim());

        var bands = await db.RfBandAllocations.AsNoTracking()
            .Where(b => EF.Functions.Like(b.Label, pattern, "\\") || EF.Functions.Like(b.ModuleName, pattern, "\\")
                || EF.Functions.Like(b.Modulation, pattern, "\\"))
            .OrderBy(b => b.StartHz).Take(limit).ToListAsync(ct);
        var logs = await db.RfLogEntries.AsNoTracking()
            .Where(l => EF.Functions.Like(l.ModuleName, pattern, "\\")
                || (l.CallsignOrId != null && EF.Functions.Like(l.CallsignOrId, pattern, "\\"))
                || (l.GridLocator != null && EF.Functions.Like(l.GridLocator, pattern, "\\"))
                || (l.Notes != null && EF.Functions.Like(l.Notes, pattern, "\\")))
            .OrderByDescending(l => l.CapturedUtc).Take(limit).ToListAsync(ct);
        var receivers = await db.RfLiveReceivers.AsNoTracking()
            .Where(n => EF.Functions.Like(n.Name, pattern, "\\") || EF.Functions.Like(n.Hostname, pattern, "\\")
                || (n.GridLocator != null && EF.Functions.Like(n.GridLocator, pattern, "\\"))
                || (n.Antenna != null && EF.Functions.Like(n.Antenna, pattern, "\\"))
                || EF.Functions.Like(n.Software, pattern, "\\"))
            .OrderByDescending(n => n.IsOnline).ThenBy(n => n.Name).Take(limit).ToListAsync(ct);
        var bookmarks = await db.RfStationBookmarks.AsNoTracking()
            .Where(b => EF.Functions.Like(b.Name, pattern, "\\") || (b.Notes != null && EF.Functions.Like(b.Notes, pattern, "\\")))
            .OrderBy(b => b.Name).Take(limit).ToListAsync(ct);

        var hits = new List<GlobalSearchHitDto>();
        // Receivers open in the user's browser; the server only ever probes their headers.
        hits.AddRange(receivers.Select(n => new GlobalSearchHitDto(ModuleKey, n.Name,
            string.Join(" · ", new[]
            {
                n.Software,
                n.RangeStartHz is { } a && n.RangeEndHz is { } b ? RfFormat.Range(a, b) : null,
                n.GridLocator,
                n.IsOnline ? "online" : "offline",
            }.Where(p => !string.IsNullOrEmpty(p))), null, n.Url, "Receiver")));
        hits.AddRange(bands.Select(b => new GlobalSearchHitDto(ModuleKey, b.Label,
            $"{b.ModuleName} · {RfFormat.Range(b.StartHz, b.EndHz)}", "/rf#rf-bands", null, "Band")));
        hits.AddRange(logs.Select(l => new GlobalSearchHitDto(ModuleKey, l.CallsignOrId ?? l.ModuleName,
            $"{RfFormat.Mhz(l.FrequencyHz)} {l.Mode} · {l.CapturedUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC",
            "/rf#rf-logbook", null, "Log")));
        // Bookmarks open in the user's browser; the server never touches the URL.
        hits.AddRange(bookmarks.Select(b => new GlobalSearchHitDto(ModuleKey, b.Name,
            b.FrequencyHz is { } f ? RfFormat.Mhz(f) : null, null, b.Url, "Bookmark")));
        return hits.Take(limit).ToList();
    }
}

public static class RfFormat
{
    public static string Mhz(long hz) => (hz / 1e6).ToString("0.######", CultureInfo.InvariantCulture) + " MHz";

    public static string Range(long startHz, long endHz) =>
        startHz == endHz ? Mhz(startHz) : $"{(startHz / 1e6).ToString("0.######", CultureInfo.InvariantCulture)}–{Mhz(endHz)}";
}
