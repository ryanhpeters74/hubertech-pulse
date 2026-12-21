using System.Text.Json;
using Hubertech.Pulse.Api.Infrastructure.Hosting;
using Hubertech.Pulse.Api.Infrastructure.Rf;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Rf;

public sealed record LiveReceiverDto(
    Guid Id,
    string Name,
    string Url,
    string Hostname,
    int Port,
    string? GridLocator,
    double? Latitude,
    double? Longitude,
    long? CenterFrequencyHz,
    long? BandwidthHz,
    long? RangeStartHz,
    long? RangeEndHz,
    int Users,
    int MaxUsers,
    bool IsFull,
    string Software,
    string? Backend,
    string? Version,
    string? Antenna,
    string Source,
    bool IsOnline,
    int? LatencyMs,
    double? UptimePercent,
    DateTimeOffset? LastCheckedUtc,
    DateTimeOffset LastSeenUtc,
    double? DistanceKm,
    double? BearingDeg,
    string DeepLinkUrl,
    bool LiveTuning = false);

public sealed record LiveReceiverListDto(int Total, int Matched, string? FromGrid, IReadOnlyList<LiveReceiverDto> Items);

public sealed record SoftwareCountDto(string Software, int Total, int Online);

public sealed record LiveReceiverStatsDto(
    int Total,
    int Online,
    int Listeners,
    int? MedianLatencyMs,
    IReadOnlyList<SoftwareCountDto> BySoftware,
    DateTimeOffset? LastRegistrySyncUtc,
    DateTimeOffset? LastProbeUtc,
    bool IsRunning,
    string? Phase,
    bool AutoDiscovery,
    string? LastSyncError,
    string? RegistryUrl,
    int ProbeIntervalSeconds);

public sealed record ReceiverRefreshAcceptedDto(bool Started, string Message);

public sealed record DirectPushResultDto(string ExternalKey, bool Created);

public sealed record ReceiverQueryParameters(
    string? Q, long? FreqHz, long? MinHz, long? MaxHz, string? Software, bool? OnlineOnly, bool? HasOpenSlots, string? Sort,
    string? TuneMode, string? FromGrid);

/// <summary>Live WebSDR explorer endpoints. Receiver pages are opened by the user's browser only; nothing is proxied.</summary>
public static class RfReceiverEndpoints
{
    public const string PushRoute = "/api/update_websdr";
    public const int MaxPushBytes = 64 * 1024;
    public static readonly IReadOnlyList<string> SortFields = ["latency", "uptime", "users", "name", "distance"];

    public static IEndpointRouteBuilder MapRfReceiverEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/rf/receivers").WithTags("RfBench");
        api.MapGet("", GetReceivers);
        api.MapGet("/stats", GetStats);
        api.MapPost("/refresh", Refresh).RequireRateLimiting(RateLimitPolicies.WriteEndpoints);

        // Same path and field names as the sdr-list.xyz push used by NovaSDR / PhantomSDR-Plus, so a receiver you run can
        // be pointed at this app directly.
        app.MapPost(PushRoute, DirectPush).WithTags("RfBench").RequireRateLimiting(RateLimitPolicies.WriteEndpoints);
        return app;
    }

    // ---------------------------------------------------------------- List

    private static async Task<Results<Ok<LiveReceiverListDto>, ValidationProblem>> GetReceivers(
        [AsParameters] ReceiverQueryParameters query, PulseDbContext db, IOptions<RfBenchOptions> options,
        Hubertech.Pulse.Api.Infrastructure.Rf.Streaming.ReceiverStreamAdapterRegistry adapters,
        IOptions<Hubertech.Pulse.Api.Infrastructure.Rf.Streaming.ReceiverStreamingOptions> streaming, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var sort = (query.Sort ?? "latency").Trim().ToLowerInvariant();
        if (!SortFields.Contains(sort)) errors["sort"] = [$"Sort must be one of: {string.Join(", ", SortFields)}."];
        var mode = ReceiverDeepLinkBuilder.NormalizeMode(query.TuneMode);
        if (!string.IsNullOrWhiteSpace(query.TuneMode) && mode is null)
            errors["tuneMode"] = [$"Mode must be one of: {string.Join(", ", ReceiverDeepLinkBuilder.Modes)}."];
        if (query.FreqHz is { } f && f is <= 0 or >= ReceiverRegistryParser.MaxFrequencyHz)
            errors["freqHz"] = ["Frequency must be a positive number of Hz."];
        if (query.MinHz is < 0) errors["minHz"] = ["minHz cannot be negative."];
        if (query.MinHz is { } lo && query.MaxHz is { } hi && lo > hi) errors["maxHz"] = ["maxHz must be at least minHz."];
        var fromGrid = string.IsNullOrWhiteSpace(query.FromGrid) ? options.Value.ValidHomeGrid : MaidenheadConverter.Normalize(query.FromGrid);
        if (!string.IsNullOrWhiteSpace(query.FromGrid) && fromGrid is null)
            errors["fromGrid"] = ["Enter a 4- or 6-character Maidenhead locator, e.g. FN31 or FN31pr."];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        var all = await db.RfLiveReceivers.AsNoTracking().ToListAsync(ct);
        IEnumerable<LiveReceiverNode> matches = all;
        if (query.OnlineOnly ?? true) matches = matches.Where(n => n.IsOnline);
        if (query.HasOpenSlots ?? false) matches = matches.Where(n => !IsFull(n));
        if (!string.IsNullOrWhiteSpace(query.Software))
        {
            var software = query.Software.Trim();
            matches = matches.Where(n => string.Equals(n.Software, software, StringComparison.OrdinalIgnoreCase));
        }
        if (query.FreqHz is { } hz) matches = matches.Where(n => n.RangeStartHz <= hz && n.RangeEndHz >= hz);
        if (query.MinHz is not null || query.MaxHz is not null)
        {
            var min = query.MinHz ?? 0;
            var max = query.MaxHz ?? long.MaxValue;
            matches = matches.Where(n => n.RangeStartHz <= max && n.RangeEndHz >= min);
        }
        if (!string.IsNullOrWhiteSpace(query.Q))
        {
            var q = query.Q.Trim();
            matches = matches.Where(n => Contains(n.Name, q) || Contains(n.Hostname, q) || Contains(n.GridLocator, q)
                || Contains(n.Antenna, q) || Contains(n.Software, q));
        }

        var home = MaidenheadConverter.Decode(fromGrid);
        var items = matches.Select(n => ToDto(n, home, query.FreqHz, mode) with
        {
            LiveTuning = streaming.Value.Enabled && adapters.Find(n) is not null,
        });
        items = sort switch
        {
            "uptime" => items.OrderByDescending(d => d.UptimePercent ?? -1).ThenBy(d => d.LatencyMs ?? int.MaxValue),
            "users" => items.OrderByDescending(d => d.Users).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
            "name" => items.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
            "distance" => items.OrderBy(d => d.DistanceKm ?? double.MaxValue).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
            _ => items.OrderBy(d => d.LatencyMs ?? int.MaxValue).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
        };
        var list = items.ToList();
        return TypedResults.Ok(new LiveReceiverListDto(all.Count, list.Count, fromGrid, list));
    }

    private static bool Contains(string? value, string q) => value?.Contains(q, StringComparison.OrdinalIgnoreCase) == true;

    public static bool IsFull(LiveReceiverNode n) => n.MaxUsers > 0 && n.Users >= n.MaxUsers;

    public static LiveReceiverDto ToDto(LiveReceiverNode n, GeoPoint? home, long? freqHz, string? mode)
    {
        double? distance = null, bearing = null;
        if (home is { } from && n.Latitude is { } lat && n.Longitude is { } lon)
        {
            var path = MaidenheadConverter.Between(from, new GeoPoint(lat, lon));
            distance = Math.Round(path.DistanceKm, 0);
            bearing = Math.Round(path.BearingDeg, 0);
        }
        return new LiveReceiverDto(
            n.Id, n.Name, n.Url, n.Hostname, n.Port, n.GridLocator,
            n.Latitude is { } la ? Math.Round(la, 4) : null, n.Longitude is { } lo ? Math.Round(lo, 4) : null,
            n.CenterFrequencyHz, n.BandwidthHz, n.RangeStartHz, n.RangeEndHz, n.Users, n.MaxUsers, IsFull(n),
            n.Software, n.Backend, n.Version, n.Antenna, n.Source, n.IsOnline, n.LatencyMs,
            RfReceiverDiscoveryService.UptimePercent(n),
            n.LastCheckedUtc == DateTimeOffset.UnixEpoch ? null : n.LastCheckedUtc, n.LastSeenUtc, distance, bearing,
            ReceiverDeepLinkBuilder.Build(n.Url, n.Software, freqHz, mode, n.RangeStartHz, n.RangeEndHz));
    }

    // ---------------------------------------------------------------- Stats + refresh

    private static async Task<Ok<LiveReceiverStatsDto>> GetStats(
        PulseDbContext db, RfReceiverDiscoveryService discovery, IOptions<RfBenchOptions> options, CancellationToken ct)
    {
        var nodes = await db.RfLiveReceivers.AsNoTracking()
            .Select(n => new { n.Software, n.IsOnline, n.Users, n.LatencyMs, n.LastCheckedUtc }).ToListAsync(ct);
        var online = nodes.Where(n => n.IsOnline).ToList();
        var lastProbe = nodes.Count == 0 ? (DateTimeOffset?)null : nodes.Max(n => n.LastCheckedUtc);
        var bySoftware = nodes.GroupBy(n => n.Software, StringComparer.OrdinalIgnoreCase)
            .Select(g => new SoftwareCountDto(g.First().Software, g.Count(), g.Count(n => n.IsOnline)))
            .OrderByDescending(s => s.Total).ThenBy(s => s.Software, StringComparer.OrdinalIgnoreCase).ToList();

        return TypedResults.Ok(new LiveReceiverStatsDto(
            nodes.Count, online.Count, online.Sum(n => n.Users), RfStats.Median(online.Select(n => n.LatencyMs)), bySoftware,
            await discovery.GetLastRegistryAsync(ct),
            lastProbe == DateTimeOffset.UnixEpoch ? null : lastProbe,
            discovery.IsRunning, discovery.Phase, discovery.AutoEnabled, discovery.LastSync?.Error, discovery.LastSync?.RegistryUrl,
            options.Value.ProbeIntervalSeconds));
    }

    private static Results<Accepted<ReceiverRefreshAcceptedDto>, Conflict<ReceiverRefreshAcceptedDto>> Refresh(RfReceiverDiscoveryService discovery) =>
        discovery.TryStartRefresh(out _)
            ? TypedResults.Accepted("/api/rf/receivers/stats", new ReceiverRefreshAcceptedDto(true, "Refreshing the receiver list."))
            : TypedResults.Conflict(new ReceiverRefreshAcceptedDto(false, "A refresh is already running."));

    // ---------------------------------------------------------------- Direct push

    /// <summary>
    /// A receiver announcing itself (NovaSDR / PhantomSDR-Plus format). The host must pass <see cref="SafeUrlValidator"/>
    /// (public DNS, no loopback, private or link-local address) before anything is stored.
    /// </summary>
    private static async Task<Results<Ok<DirectPushResultDto>, ValidationProblem>> DirectPush(
        HttpRequest request, SafeUrlValidator validator, RfReceiverDiscoveryService discovery, PulseDbContext db, CancellationToken ct)
    {
        var body = await ReadBoundedAsync(request, ct);
        if (body is null)
        {
            return Problem("body", $"Send a JSON object of at most {MaxPushBytes / 1024} KB.");
        }

        ParsedReceiver? receiver;
        string? error;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            (receiver, error) = ReceiverRegistryParser.ParseOne(document.RootElement);
        }
        catch (JsonException)
        {
            return Problem("body", "The body is not valid JSON.");
        }
        if (receiver is null)
        {
            return Problem("hostname", $"The receiver could not be read: {error}.");
        }

        var validation = await validator.ValidateAsync(receiver.Url, ct);
        if (!validation.IsAllowed)
        {
            return Problem("hostname", $"The receiver host is not allowed: {validation.Reason ?? "it is not a public address"}.");
        }

        var existed = await db.RfLiveReceivers.AnyAsync(n => n.ExternalKey == receiver.ExternalKey, ct);
        var (_, _, blocked) = await discovery.ApplyAsync([receiver], ReceiverSources.DirectPush, ct);
        if (blocked > 0)
        {
            return Problem("hostname", "The receiver host is not allowed.");
        }
        return TypedResults.Ok(new DirectPushResultDto(receiver.ExternalKey, !existed));
    }

    private static ValidationProblem Problem(string key, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [key] = [message] });

    private static async Task<byte[]?> ReadBoundedAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is > MaxPushBytes)
        {
            return null;
        }
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxPushBytes)
            {
                return null;
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.Length == 0 ? null : buffer.ToArray();
    }
}
