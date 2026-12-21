using System.Collections.Concurrent;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Rf;

public sealed record ReceiverSyncResult(
    string? RegistryUrl, bool UsedFallback, int Received, int Added, int Updated, int Rejected, int Blocked, string? Error);

public sealed record ReceiverProbeResult(int Probed, int Online, int Offline, int Skipped, int Pruned);

public sealed record ReceiverRefreshResult(ReceiverSyncResult? Sync, ReceiverProbeResult? Probe, bool Cancelled, DateTimeOffset FinishedUtc);

/// <summary>
/// Keeps the live receiver list current while the app is open.
/// <list type="number">
/// <item><b>Registry sync</b> (on launch after <c>AutoDiscovery:StartupDelaySeconds</c>, then every
/// <c>RegistrySyncMinutes</c>): <c>RegistryUrls</c> in order, then <c>FallbackRegistryUrl</c>, through
/// <see cref="ResilientHttpFetcher"/>. Every receiver host must pass <see cref="SafeUrlValidator"/> (DNS-checked) before
/// it is stored, so a malicious registry entry can never send the prober into the user's LAN. A recent direct push is
/// never overwritten by registry data.</item>
/// <item><b>Probe</b> (right after the first sync, then every <c>ProbeIntervalSeconds</c>): <see cref="ReceiverProber"/> on
/// up to <c>ProbeConcurrency</c> receivers at once, each with a hard <c>ProbeTimeoutSeconds</c>. Receivers that keep
/// failing are re-probed on the <see cref="BackoffPolicy"/> schedule instead of every minute. Offline receivers not seen
/// for <c>StalePruneDays</c> are deleted.</item>
/// </list>
/// Runs only with <c>AutoDiscovery:Enabled</c> and <c>RfBench:AutoDiscoverOnStartup</c>; <c>POST /api/rf/receivers/refresh</c>
/// runs a sync and probe on request either way.
/// </summary>
public sealed class RfReceiverDiscoveryService(
    IServiceScopeFactory scopeFactory,
    ResilientHttpFetcher fetcher,
    ReceiverProber prober,
    SafeUrlValidator validator,
    LiveActivityTracker activity,
    IOptions<RfBenchOptions> options,
    IOptions<AutoDiscoveryOptions> discoveryOptions,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider,
    ILogger<RfReceiverDiscoveryService> logger) : BackgroundService
{
    public const string ModuleKey = "rf";
    public const string LastRegistryKey = "rf.registry.last-sync-utc";
    public const long MaxRegistryBytes = 16 * 1024 * 1024;
    public static readonly TimeSpan RegistryTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long a direct push wins over registry data for the same receiver.</summary>
    public static readonly TimeSpan PushFreshness = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan UptimeHalfLife = TimeSpan.FromHours(12);

    private readonly RfBenchOptions _options = options.Value;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Task<ReceiverRefreshResult>? _manual;
    private DateTimeOffset? _lastRegistryUtc;

    public DateTimeOffset? LastProbeUtc { get; private set; }
    public ReceiverSyncResult? LastSync { get; private set; }
    public ReceiverProbeResult? LastProbe { get; private set; }
    public string? Phase { get; private set; }
    public bool IsRunning => _gate.CurrentCount == 0;
    public bool AutoEnabled => discoveryOptions.Value.Enabled && _options.AutoDiscoverOnStartup;

    // ------------------------------------------------------------------ Schedule

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!discoveryOptions.Value.Enabled || !_options.AutoDiscoverOnStartup)
        {
            logger.LogInformation("RfBench live receiver discovery is off (AutoDiscovery:Enabled or RfBench:AutoDiscoverOnStartup)");
            return;
        }

        try
        {
            activity.Begin(ModuleKey, "Starting", "Receiver discovery starts shortly");
            await Task.Delay(discoveryOptions.Value.StartupDelay, timeProvider, stoppingToken);
            await RunGatedAsync(sync: true, stoppingToken);

            using var timer = new PeriodicTimer(_options.ProbeInterval, timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var registryDue = await GetLastRegistryAsync(stoppingToken) is not { } last
                    || last <= timeProvider.GetUtcNow() - _options.RegistrySyncInterval;
                await RunGatedAsync(registryDue, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Console closed / Ctrl+C.
        }
    }

    /// <summary>Starts a registry sync and probe in the background; false when a pass is already running.</summary>
    public bool TryStartRefresh(out Task<ReceiverRefreshResult> completion)
    {
        if (!_gate.Wait(0))
        {
            completion = _manual ?? Task.FromResult(new ReceiverRefreshResult(LastSync, LastProbe, false, timeProvider.GetUtcNow()));
            return false;
        }
        activity.Begin(ModuleKey, "Syncing registry", "Refreshing the receiver list");
        var token = lifetime.ApplicationStopping;
        _manual = Task.Run(async () =>
        {
            try
            {
                return await RunPassAsync(sync: true, token);
            }
            finally
            {
                _gate.Release();
            }
        }, CancellationToken.None);
        completion = _manual;
        return true;
    }

    private async Task RunGatedAsync(bool sync, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (sync)
            {
                activity.Begin(ModuleKey, "Syncing registry", "Refreshing the receiver list");
            }
            await RunPassAsync(sync, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>One pass: optional registry sync, then a probe round. Exceptions are logged, never thrown.</summary>
    public async Task<ReceiverRefreshResult> RunPassAsync(bool sync, CancellationToken ct)
    {
        ReceiverSyncResult? syncResult = null;
        ReceiverProbeResult? probeResult = null;
        var cancelled = false;
        try
        {
            if (sync)
            {
                Phase = "Syncing registry";
                syncResult = await SyncRegistryAsync(ct);
                activity.Report(ModuleKey, phase: "Probing", message: Describe(syncResult),
                    discovered: syncResult.Received, added: syncResult.Added);
            }
            Phase = "Probing";
            probeResult = await ProbeAllAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "RfBench receiver pass failed");
        }
        finally
        {
            Phase = null;
        }

        if (sync)
        {
            activity.Complete(ModuleKey, probeResult is null
                ? Describe(syncResult)
                : $"{probeResult.Online} of {probeResult.Probed} receivers online" + (syncResult?.Error is { } e ? $" · {e}" : string.Empty));
        }
        return new ReceiverRefreshResult(syncResult, probeResult, cancelled, timeProvider.GetUtcNow());
    }

    private static string Describe(ReceiverSyncResult? r) => r is null ? "No registry sync"
        : r.Error is not null && r.Received == 0 ? r.Error
        : $"Registry listed {r.Received} receivers ({r.Added} new{(r.Blocked > 0 ? $", {r.Blocked} unsafe hosts skipped" : "")})";

    public async Task<DateTimeOffset?> GetLastRegistryAsync(CancellationToken ct)
    {
        if (_lastRegistryUtc is null)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            _lastRegistryUtc = await AutodeskSettings.GetTimeAsync(scope.ServiceProvider.GetRequiredService<PulseDbContext>(), LastRegistryKey, ct);
        }
        return _lastRegistryUtc;
    }

    // ------------------------------------------------------------------ Registry

    public async Task<ReceiverSyncResult> SyncRegistryAsync(CancellationToken ct)
    {
        var errors = new List<string>();
        var sources = _options.RegistryUrls.Select(u => (Url: u, Fallback: false)).ToList();
        if (_options.FallbackRegistryUrl.Length > 0 && !_options.RegistryUrls.Contains(_options.FallbackRegistryUrl, StringComparer.OrdinalIgnoreCase))
        {
            sources.Add((_options.FallbackRegistryUrl, true));
        }
        if (sources.Count == 0)
        {
            return LastSync = new ReceiverSyncResult(null, false, 0, 0, 0, 0, 0, "No receiver registry is configured (RfBench:RegistryUrls).");
        }

        foreach (var (url, fallback) in sources)
        {
            ct.ThrowIfCancellationRequested();
            var response = await fetcher.FetchAsync(new FetchRequest(url)
            {
                Accept = "application/json",
                MaxResponseBytes = MaxRegistryBytes,
                Timeout = RegistryTimeout,
            }, ct);
            if (!response.IsSuccess || response.Body is null)
            {
                errors.Add(response.StatusCode is { } status ? $"{url}: HTTP {status}" : $"{url}: {response.Error ?? response.Outcome.ToString()}");
                continue;
            }

            var parsed = ReceiverRegistryParser.Parse(response.Body);
            if (!parsed.HasList)
            {
                errors.Add($"{url}: {parsed.Errors.FirstOrDefault() ?? "no receiver list"}");
                continue;
            }

            var (added, updated, blocked) = await ApplyAsync(parsed.Receivers, ReceiverSources.Registry, ct);
            var now = timeProvider.GetUtcNow();
            await using (var scope = scopeFactory.CreateAsyncScope())
            {
                await AutodeskSettings.SetTimeAsync(scope.ServiceProvider.GetRequiredService<PulseDbContext>(), LastRegistryKey, now, now, ct);
            }
            _lastRegistryUtc = now;
            if (parsed.Rejected > 0)
            {
                logger.LogInformation("Receiver registry {Url}: {Rejected} malformed or duplicate records skipped", url, parsed.Rejected);
            }
            return LastSync = new ReceiverSyncResult(url, fallback, parsed.Receivers.Count, added, updated, parsed.Rejected, blocked,
                errors.Count > 0 ? string.Join("; ", errors) : null);
        }

        logger.LogWarning("Receiver registry unavailable: {Errors}", string.Join("; ", errors));
        return LastSync = new ReceiverSyncResult(null, false, 0, 0, 0, 0, 0, "Receiver registry unavailable: " + string.Join("; ", errors));
    }

    /// <summary>
    /// Upserts receivers whose host passes <see cref="SafeUrlValidator"/>. Hosts already stored with the same URL skip the
    /// DNS check (the prober's handler re-checks every connection anyway). Returns (added, updated, blocked).
    /// </summary>
    public async Task<(int Added, int Updated, int Blocked)> ApplyAsync(IReadOnlyList<ParsedReceiver> receivers, string source, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var existing = await db.RfLiveReceivers.ToDictionaryAsync(n => n.ExternalKey, StringComparer.Ordinal, ct);

        var safe = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(receivers, new ParallelOptions { MaxDegreeOfParallelism = _options.ProbeConcurrency, CancellationToken = ct },
            async (r, token) =>
            {
                if (existing.TryGetValue(r.ExternalKey, out var known) && known.Url == r.Url)
                {
                    safe[r.ExternalKey] = SafeUrlValidator.ValidateSyntax(r.Url).IsAllowed;
                    return;
                }
                safe[r.ExternalKey] = (await validator.ValidateAsync(r.Url, token)).IsAllowed;
            });

        var now = timeProvider.GetUtcNow();
        int added = 0, updated = 0, blocked = 0;
        foreach (var r in receivers)
        {
            existing.TryGetValue(r.ExternalKey, out var node);
            if (!safe.GetValueOrDefault(r.ExternalKey))
            {
                blocked++;
                if (node is not null)
                {
                    db.RfLiveReceivers.Remove(node); // its host now points somewhere unsafe
                }
                continue;
            }

            if (node is null)
            {
                node = new LiveReceiverNode
                {
                    Id = Guid.CreateVersion7(),
                    ExternalKey = r.ExternalKey,
                    Name = r.Name,
                    Url = r.Url,
                    Hostname = r.Hostname,
                    LastCheckedUtc = DateTimeOffset.UnixEpoch,
                    UptimeWindowStartUtc = now,
                };
                db.RfLiveReceivers.Add(node);
                existing[r.ExternalKey] = node;
                added++;
            }
            else if (source == ReceiverSources.Registry && node.Source == ReceiverSources.DirectPush
                && node.LastPushUtc is { } pushed && pushed > now - PushFreshness)
            {
                node.LastSeenUtc = now; // the push is fresher: keep its data
                continue;
            }
            else
            {
                updated++;
            }

            Copy(r, node);
            node.Source = source;
            node.LastSeenUtc = now;
            if (source == ReceiverSources.DirectPush)
            {
                node.LastPushUtc = now;
            }
        }

        await db.SaveChangesAsync(ct);
        return (added, updated, blocked);
    }

    private static void Copy(ParsedReceiver r, LiveReceiverNode n)
    {
        n.Name = r.Name;
        n.Url = r.Url;
        n.Hostname = r.Hostname;
        n.Port = r.Port;
        n.GridLocator = r.GridLocator;
        n.Latitude = r.Latitude;
        n.Longitude = r.Longitude;
        n.CenterFrequencyHz = r.CenterFrequencyHz;
        n.BandwidthHz = r.BandwidthHz;
        n.RangeStartHz = r.RangeStartHz;
        n.RangeEndHz = r.RangeEndHz;
        n.Users = r.Users;
        n.MaxUsers = r.MaxUsers;
        n.Software = r.Software;
        n.Backend = r.Backend;
        n.Version = r.Version;
        n.Antenna = r.Antenna;
    }

    // ------------------------------------------------------------------ Probing

    /// <summary>Longest wait between probes of a receiver that keeps failing.</summary>
    public static readonly TimeSpan MaxProbeBackoff = TimeSpan.FromHours(1);

    /// <summary>
    /// True when the receiver should be probed now. A single miss is retried on the next round; after that the
    /// <see cref="BackoffPolicy"/> schedule applies, capped at <see cref="MaxProbeBackoff"/>.
    /// </summary>
    public static bool IsProbeDue(LiveReceiverNode n, DateTimeOffset now) =>
        n.ConsecutiveProbeFailures <= 1
        || n.LastCheckedUtc + Min(BackoffPolicy.DelayFor(n.ConsecutiveProbeFailures - 1), MaxProbeBackoff) <= now;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    public async Task<ReceiverProbeResult> ProbeAllAsync(CancellationToken ct)
    {
        var started = timeProvider.GetUtcNow();
        List<(Guid Id, string Url)> due;
        int skipped;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var all = await scope.ServiceProvider.GetRequiredService<PulseDbContext>().RfLiveReceivers.AsNoTracking().ToListAsync(ct);
            due = all.Where(n => IsProbeDue(n, started)).Select(n => (n.Id, n.Url)).ToList();
            skipped = all.Count - due.Count;
        }

        var outcomes = new ConcurrentDictionary<Guid, ProbeOutcome>();
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = _options.ProbeConcurrency, CancellationToken = ct },
            async (node, token) => outcomes[node.Id] = await prober.ProbeAsync(node.Url, _options.ProbeTimeout, token));

        var now = timeProvider.GetUtcNow();
        int online = 0, offline = 0, pruned;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
            var ids = outcomes.Keys.ToList();
            foreach (var node in await db.RfLiveReceivers.Where(n => ids.Contains(n.Id)).ToListAsync(ct))
            {
                var outcome = outcomes[node.Id];
                RecordProbe(node, outcome, now);
                if (outcome.IsOnline) online++; else offline++;
            }
            await db.SaveChangesAsync(ct);

            var cutoff = now - TimeSpan.FromDays(_options.StalePruneDays);
            pruned = await db.RfLiveReceivers.Where(n => !n.IsOnline && n.LastSeenUtc < cutoff).ExecuteDeleteAsync(ct);
        }

        LastProbeUtc = now;
        return LastProbe = new ReceiverProbeResult(due.Count, online, offline, skipped, pruned);
    }

    /// <summary>Applies one probe: status, latency, rolling uptime counters and the failure streak.</summary>
    public static void RecordProbe(LiveReceiverNode node, ProbeOutcome outcome, DateTimeOffset now)
    {
        RollUptimeWindow(node, now);
        node.TotalProbes24h++;
        node.IsOnline = outcome.IsOnline;
        node.LastCheckedUtc = now;
        if (outcome.IsOnline)
        {
            node.SuccessfulProbes24h++;
            node.ConsecutiveProbeFailures = 0;
            node.LatencyMs = outcome.LatencyMs;
            node.LastSeenUtc = now;
        }
        else
        {
            node.ConsecutiveProbeFailures++;
            node.LatencyMs = null;
        }
    }

    /// <summary>
    /// Every <see cref="UptimeHalfLife"/> the counters are halved, so older probes fade out and the ratio reflects roughly
    /// the last 24 hours without storing each probe.
    /// </summary>
    public static void RollUptimeWindow(LiveReceiverNode node, DateTimeOffset now)
    {
        if (node.UptimeWindowStartUtc == default || node.UptimeWindowStartUtc > now)
        {
            node.UptimeWindowStartUtc = now;
            return;
        }
        for (var i = 0; i < 16 && now - node.UptimeWindowStartUtc >= UptimeHalfLife; i++)
        {
            node.SuccessfulProbes24h /= 2;
            node.TotalProbes24h /= 2;
            node.UptimeWindowStartUtc += UptimeHalfLife;
        }
        if (now - node.UptimeWindowStartUtc >= UptimeHalfLife)
        {
            (node.SuccessfulProbes24h, node.TotalProbes24h, node.UptimeWindowStartUtc) = (0, 0, now);
        }
    }

    public static double? UptimePercent(LiveReceiverNode n) =>
        n.TotalProbes24h == 0 ? null : Math.Round(100.0 * n.SuccessfulProbes24h / n.TotalProbes24h, 1);

    public override void Dispose()
    {
        _gate.Dispose();
        base.Dispose();
    }
}
