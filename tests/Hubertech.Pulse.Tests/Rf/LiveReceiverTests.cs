using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Infrastructure.Rf;
using Hubertech.Pulse.Api.Modules;
using Hubertech.Pulse.Api.Modules.Recipes;
using Hubertech.Pulse.Api.Modules.Rf;
using Hubertech.Pulse.Tests.Autodesk;
using Hubertech.Pulse.Tests.Recipes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Tests.Rf;

/// <summary>Shared fixtures. Every request goes to a scripted handler and DNS is stubbed: no live network.</summary>
public static class LiveReceiverHost
{
    public const string Registry = "https://sdr-list.xyz/api/v1/receivers";
    public const string Fallback = "https://sdr-list.xyz/api/get_websdrs";

    /// <summary>sdr-list.xyz v4 style list with good, malformed, duplicate and unsafe records.</summary>
    public const string V4Payload = """
        {"receivers":[
          {"id":1,"receiver_id":"OWRX-Alpha","name":"Alpha OpenWebRX","hostname":"owrx.example.org","port":8073,
           "range_start_hz":0,"range_end_hz":30000000,"users":3,"max_users":10,"lat":51.5,"lon":-0.12,
           "grid_locator":"IO91wm","software":"OpenWebRX+","backend":"rtl_sdr","version":"1.2.3","antenna":"Long wire"},
          42,
          {"name":"Nameless"},
          {"hostname":"bad-port.example.org","port":70000},
          {"id":5,"name":"Classic WebSDR","hostname":"websdr.example.net","port":"8901","center_frequency":"14500000",
           "bandwidth":"29000000","grid_locator":"JO32kf","users":"120","max_users":"120","software":"WebSDR"},
          {"id":6,"name":"Kiwi East","hostname":"kiwi.example.com:8073","center_frequency":15000000,"bandwidth":30000000,
           "lat":"abc","lat_jittered":40.1,"lon_jittered":-75.2,"users":1,"max_users":4,"software":"KiwiSDR"},
          {"id":7,"name":"Sneaky LAN","hostname":"sdr.private.test","port":8073,"software":"OpenWebRX"},
          {"id":8,"name":"Loopback","hostname":"127.0.0.1","port":8073,"software":"OpenWebRX"},
          {"id":9,"name":"Router","hostname":"192.168.1.20","port":80,"software":"OpenWebRX"},
          {"id":10,"receiver_id":"owrx-alpha","name":"Duplicate","hostname":"other.example.org","port":8073}
        ]}
        """;

    public static PulseApiFactory Create(
        FakeFeedHandler handler, Action<IServiceCollection>? configure = null, IDictionary<string, string?>? settings = null) => new()
    {
        Settings = settings ?? new Dictionary<string, string?>(),
        ConfigureServices = services =>
        {
            RecipeTestHost.FakeDns(services);
            services.AddHttpClient(ResilientHttpFetcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddHttpClient(ReceiverProber.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddSingleton(new HostRequestThrottle(TimeProvider.System, TimeSpan.Zero));
            configure?.Invoke(services);
        },
    };

    public static FakeFeedHandler RespondJson(this FakeFeedHandler handler, string url, string json, HttpStatusCode status = HttpStatusCode.OK) =>
        handler.Respond(url, _ => new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });

    /// <summary>Replaces the network prober with scripted outcomes keyed by receiver URL (default: offline).</summary>
    public static void UseFakeProber(this IServiceCollection services, ConcurrentDictionary<string, ProbeOutcome> outcomes) =>
        services.AddSingleton<ReceiverProber>(sp => new FakeProber(
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<IOptions<AutoDiscoveryOptions>>(), outcomes));

    public static RfReceiverDiscoveryService Discovery(this PulseApiFactory factory) =>
        factory.Services.GetRequiredService<RfReceiverDiscoveryService>();

    public static LiveReceiverNode Node(string key, string software = "OpenWebRX", bool online = true, int users = 1, int maxUsers = 8,
        long start = 0, long end = 30_000_000, double? lat = 51.5, double? lon = -0.12, int? latency = 100) => new()
    {
        Id = Guid.CreateVersion7(),
        ExternalKey = key,
        Name = key,
        Url = $"http://{key}:8073/",
        Hostname = key,
        Port = 8073,
        Software = software,
        IsOnline = online,
        Users = users,
        MaxUsers = maxUsers,
        RangeStartHz = start,
        RangeEndHz = end,
        Latitude = lat,
        Longitude = lon,
        LatencyMs = online ? latency : null,
        LastCheckedUtc = DateTimeOffset.UtcNow,
        LastSeenUtc = DateTimeOffset.UtcNow,
        UptimeWindowStartUtc = DateTimeOffset.UtcNow,
        SuccessfulProbes24h = online ? 9 : 0,
        TotalProbes24h = 10,
    };

    public static Task AddNodesAsync(this PulseApiFactory factory, params LiveReceiverNode[] nodes) => factory.WithDbAsync(async db =>
    {
        db.RfLiveReceivers.AddRange(nodes);
        await db.SaveChangesAsync();
        return 0;
    });

    private sealed class FakeProber(
        IHttpClientFactory factory, IOptions<AutoDiscoveryOptions> options, ConcurrentDictionary<string, ProbeOutcome> outcomes)
        : ReceiverProber(factory, options)
    {
        public override Task<ProbeOutcome> ProbeAsync(string url, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(outcomes.TryGetValue(url, out var outcome) ? outcome : new ProbeOutcome(false, null, null, "Timed out"));
    }
}

public class ReceiverRegistryParserTests
{
    private static RegistryParseResult Parse(string json) => ReceiverRegistryParser.Parse(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void Band_receivers_sharing_one_host_and_port_are_kept_but_exact_duplicates_are_not()
    {
        // Shaped like sdr-list.xyz: one server lists a receiver per band behind the same port, and another is listed twice.
        var result = Parse("""
            [
              {"id":1,"name":"Multi 40m","hostname":"sdr.multi.example","port":8901,"range_start_hz":6990000,"range_end_hz":7374000},
              {"id":2,"name":"Multi 2m","hostname":"sdr.multi.example","port":8901,"range_start_hz":143976000,"range_end_hz":146024000},
              {"id":3,"name":"Multi 70cm","hostname":"SDR.multi.example","port":8901,"center_frequency":434000000,"bandwidth":2048000},
              {"id":4,"name":"Twin","hostname":"twin.example","port":80,"range_start_hz":0,"range_end_hz":30000000},
              {"id":5,"name":"Twin again","hostname":"twin.example","port":80,"range_start_hz":0,"range_end_hz":30000000}
            ]
            """);

        Assert.Equal(
            ["sdr.multi.example:8901/6990000-7374000", "sdr.multi.example:8901/143976000-146024000",
             "sdr.multi.example:8901/432976000-435024000", "twin.example:80"],
            result.Receivers.Select(r => r.ExternalKey));
        Assert.Equal(1, result.Rejected);
        Assert.Contains(result.Errors, e => e.StartsWith("Record 5: duplicate", StringComparison.Ordinal));
    }

    [Fact]
    public void A_key_too_long_for_its_column_is_hashed()
    {
        var host = string.Join('.', Enumerable.Repeat(new string('a', 60), 4)) + ".example";
        var key = ReceiverRegistryParser.FallbackKey(host, 65535, 100_000_000_000, 999_000_000_000);

        Assert.StartsWith("h:", key, StringComparison.Ordinal);
        Assert.True(key.Length <= RfModel.MaxExternalKeyLength);
        Assert.Equal(key, ReceiverRegistryParser.FallbackKey(host, 65535, 100_000_000_000, 999_000_000_000));
        Assert.Equal("a.example:80", ReceiverRegistryParser.FallbackKey("a.example", 80, null, null));
    }

    [Fact]
    public void Malformed_and_duplicate_records_are_skipped_without_failing_the_batch()
    {
        var result = Parse(LiveReceiverHost.V4Payload);

        Assert.True(result.HasList);
        Assert.Equal(
            ["owrx-alpha", "websdr.example.net:8901", "kiwi.example.com:8073", "sdr.private.test:8073", "127.0.0.1:8073", "192.168.1.20:80"],
            result.Receivers.Select(r => r.ExternalKey));
        Assert.Equal(4, result.Rejected);
        Assert.Contains(result.Errors, e => e.StartsWith("Record 2: not an object", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.StartsWith("Record 3: missing or invalid hostname", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.StartsWith("Record 4: invalid port", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.StartsWith("Record 10: duplicate", StringComparison.Ordinal));

        var alpha = result.Receivers[0];
        Assert.Equal(("Alpha OpenWebRX", "http://owrx.example.org:8073/", 8073, "OpenWebRX+"), (alpha.Name, alpha.Url, alpha.Port, alpha.Software));
        Assert.Equal((0L, 30_000_000L, 15_000_000L, 30_000_000L), (alpha.RangeStartHz, alpha.RangeEndHz, alpha.CenterFrequencyHz, alpha.BandwidthHz));
        Assert.Equal((51.5, -0.12, "IO91wm", 3, 10), (alpha.Latitude, alpha.Longitude, alpha.GridLocator, alpha.Users, alpha.MaxUsers));
        Assert.Equal(("rtl_sdr", "1.2.3", "Long wire"), (alpha.Backend, alpha.Version, alpha.Antenna));
    }

    [Fact]
    public void A_missing_range_is_derived_from_center_and_bandwidth_and_numeric_strings_are_accepted()
    {
        var classic = Parse(LiveReceiverHost.V4Payload).Receivers.Single(r => r.Hostname == "websdr.example.net");

        Assert.Equal((0L, 29_000_000L), (classic.RangeStartHz, classic.RangeEndHz));
        Assert.Equal((8901, 120, 120), (classic.Port, classic.Users, classic.MaxUsers));

        var narrow = Parse("""[{"hostname":"vhf.example.org","port":80,"center_frequency":145000000,"bandwidth":2400000}]""").Receivers.Single();
        Assert.Equal((143_800_000L, 146_200_000L), (narrow.RangeStartHz, narrow.RangeEndHz));

        var none = Parse("""[{"hostname":"vhf.example.org","port":80,"center_frequency":145000000}]""").Receivers.Single();
        Assert.Equal(((long?)null, (long?)null), (none.RangeStartHz, none.RangeEndHz));
    }

    [Fact]
    public void Coordinates_fall_back_to_jittered_values_then_to_the_maidenhead_square()
    {
        var receivers = Parse(LiveReceiverHost.V4Payload).Receivers;

        var classic = receivers.Single(r => r.Hostname == "websdr.example.net");
        var center = MaidenheadConverter.Decode("JO32kf")!.Value;
        Assert.Equal(("JO32kf", center.Latitude, center.Longitude), (classic.GridLocator, classic.Latitude, classic.Longitude));

        var kiwi = receivers.Single(r => r.Hostname == "kiwi.example.com");
        Assert.Equal((40.1, -75.2, 8073, "http://kiwi.example.com:8073/"), (kiwi.Latitude, kiwi.Longitude, kiwi.Port, kiwi.Url));

        var fourChar = Parse("""[{"hostname":"a.example.org","port":80,"grid_locator":"fn31"}]""").Receivers.Single();
        Assert.Equal(("FN31", MaidenheadConverter.Decode("FN31")!.Value.Latitude), (fourChar.GridLocator, fourChar.Latitude));

        var nowhere = Parse("""[{"hostname":"a.example.org","port":80,"lat":0,"lon":0,"grid_locator":"ZZ99"}]""").Receivers.Single();
        Assert.Equal(((double?)null, (double?)null, (string?)null), (nowhere.Latitude, nowhere.Longitude, nowhere.GridLocator));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"status":"ok"}""")]
    [InlineData("\"receivers\"")]
    public void A_response_without_a_receiver_list_is_reported_not_thrown(string body)
    {
        var result = Parse(body);
        Assert.False(result.HasList);
        Assert.Empty(result.Receivers);
        Assert.NotEmpty(result.Errors);
    }
}

public class ReceiverDeepLinkTests
{
    [Theory]
    [InlineData("http://owrx.example.org:8073/", "OpenWebRX", 7_074_000L, "usb", "http://owrx.example.org:8073/#freq=7074000,mod=usb")]
    [InlineData("http://owrx.example.org:8073/", "OpenWebRX+", 145_500_000L, "NFM", "http://owrx.example.org:8073/#freq=145500000,mod=nfm")]
    [InlineData("http://owrx.example.org:8073/#old", "openwebrx", 7_074_000L, null, "http://owrx.example.org:8073/#freq=7074000")]
    [InlineData("http://websdr.example.net:8901/", "WebSDR", 7_074_000L, "usb", "http://websdr.example.net:8901/?tune=7074USB")]
    [InlineData("http://websdr.example.net:8901/", "WebSDR", 3_573_500L, "lsb", "http://websdr.example.net:8901/?tune=3573.5LSB")]
    [InlineData("http://websdr.example.net:8901/", "websdr", 10_000_000L, null, "http://websdr.example.net:8901/?tune=10000")]
    [InlineData("http://kiwi.example.com:8073/", "KiwiSDR", 7_074_000L, "usb", "http://kiwi.example.com:8073/?f=7074")]
    [InlineData("http://kiwi.example.com:8073/?ext=fax", "KiwiSDR", 9_996_000L, null, "http://kiwi.example.com:8073/?ext=fax&f=9996")]
    [InlineData("http://phantom.example.org/", "PhantomSDR-Plus", 7_074_000L, "usb", "http://phantom.example.org/")]
    [InlineData("http://nova.example.org/", "NovaSDR", 7_074_000L, "usb", "http://nova.example.org/")]
    [InlineData("http://unknown.example.org/", "", 7_074_000L, "usb", "http://unknown.example.org/")]
    public void Each_software_family_gets_its_own_tuning_syntax(string url, string software, long hz, string? mode, string expected) =>
        Assert.Equal(expected, ReceiverDeepLinkBuilder.Build(url, software, hz, mode));

    [Fact]
    public void Without_a_frequency_or_outside_the_receiver_range_the_plain_url_is_returned()
    {
        const string url = "http://owrx.example.org:8073/";
        Assert.Equal(url, ReceiverDeepLinkBuilder.Build(url, "OpenWebRX", null, "usb"));
        Assert.Equal(url, ReceiverDeepLinkBuilder.Build(url, "OpenWebRX", 145_000_000, "nfm", 0, 30_000_000));
        Assert.Equal(url + "#freq=7074000", ReceiverDeepLinkBuilder.Build(url, "OpenWebRX", 7_074_000, "bogus", 0, 30_000_000));
    }
}

public class ReceiverProbeTests
{
    /// <summary>A body that fails the test if anything tries to read it: probes must stop at the headers.</summary>
    private sealed class UnreadableStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Probe read the body");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => throw new InvalidOperationException("Probe read the body");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => throw new InvalidOperationException("Probe read the body");
    }

    private static HttpResponseMessage Status(HttpStatusCode code) => new(code) { Content = new StreamContent(new UnreadableStream()) };

    [Fact]
    public async Task Head_is_tried_first_then_a_headers_only_get_and_latency_is_measured()
    {
        var handler = new FakeFeedHandler()
            .Respond("http://head-ok.example.org/", _ => Status(HttpStatusCode.OK))
            .Respond("http://no-head.example.org/", r => Status(r.Method == HttpMethod.Head ? HttpStatusCode.MethodNotAllowed : HttpStatusCode.OK))
            .Respond("http://moved.example.org/", _ => Status(HttpStatusCode.Found))
            .Respond("http://broken.example.org/", _ => Status(HttpStatusCode.InternalServerError));
        await using var factory = LiveReceiverHost.Create(handler);
        var prober = factory.Services.GetRequiredService<ReceiverProber>();
        var timeout = TimeSpan.FromSeconds(4);

        var headOk = await prober.ProbeAsync("http://head-ok.example.org/", timeout, CancellationToken.None);
        Assert.True(headOk.IsOnline);
        Assert.True(headOk.LatencyMs is >= 0);
        Assert.Equal([HttpMethod.Head], handler.Requests.Select(r => r.Method));

        handler.Requests.Clear();
        var noHead = await prober.ProbeAsync("http://no-head.example.org/", timeout, CancellationToken.None);
        Assert.Equal((true, 200), (noHead.IsOnline, noHead.StatusCode));
        Assert.Equal([HttpMethod.Head, HttpMethod.Get], handler.Requests.Select(r => r.Method));

        Assert.True((await prober.ProbeAsync("http://moved.example.org/", timeout, CancellationToken.None)).IsOnline);
        var broken = await prober.ProbeAsync("http://broken.example.org/", timeout, CancellationToken.None);
        Assert.Equal((false, (int?)null, "HTTP 500"), (broken.IsOnline, broken.LatencyMs, broken.Error));
    }

    [Fact]
    public async Task A_hung_receiver_times_out_as_offline()
    {
        var handler = new FakeFeedHandler().Respond("http://hung.example.org/", _ => throw new TaskCanceledException());
        await using var factory = LiveReceiverHost.Create(handler, services => services.AddHttpClient(ReceiverProber.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HangingHandler()));
        var prober = factory.Services.GetRequiredService<ReceiverProber>();

        var started = DateTime.UtcNow;
        var outcome = await prober.ProbeAsync("http://hung.example.org/", TimeSpan.FromMilliseconds(200), CancellationToken.None);

        Assert.Equal((false, "Timed out"), (outcome.IsOnline, outcome.Error));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public void Probes_flip_online_state_track_latency_and_failure_streaks()
    {
        var t0 = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var node = LiveReceiverHost.Node("a.example.org", online: false);
        (node.SuccessfulProbes24h, node.TotalProbes24h, node.UptimeWindowStartUtc, node.LastSeenUtc) = (0, 0, t0, t0);

        RfReceiverDiscoveryService.RecordProbe(node, new ProbeOutcome(true, 120, 200, null), t0.AddMinutes(1));
        Assert.Equal((true, (int?)120, 0, 1, 1), (node.IsOnline, node.LatencyMs, node.ConsecutiveProbeFailures, node.SuccessfulProbes24h, node.TotalProbes24h));
        Assert.Equal(t0.AddMinutes(1), node.LastSeenUtc);

        RfReceiverDiscoveryService.RecordProbe(node, new ProbeOutcome(false, null, null, "Timed out"), t0.AddMinutes(2));
        RfReceiverDiscoveryService.RecordProbe(node, new ProbeOutcome(false, null, 503, "HTTP 503"), t0.AddMinutes(3));
        Assert.Equal((false, (int?)null, 2), (node.IsOnline, node.LatencyMs, node.ConsecutiveProbeFailures));
        Assert.Equal(t0.AddMinutes(1), node.LastSeenUtc); // failures do not count as "seen"
        Assert.Equal(t0.AddMinutes(3), node.LastCheckedUtc);
        Assert.Equal(33.3, RfReceiverDiscoveryService.UptimePercent(node));

        // One miss is retried on the next round; repeated misses back off (15 min here), capped at an hour.
        Assert.False(RfReceiverDiscoveryService.IsProbeDue(node, t0.AddMinutes(4)));
        Assert.True(RfReceiverDiscoveryService.IsProbeDue(node, t0.AddMinutes(18)));
        node.ConsecutiveProbeFailures = 20;
        Assert.True(RfReceiverDiscoveryService.IsProbeDue(node, t0.AddMinutes(63)));
        node.ConsecutiveProbeFailures = 1;
        Assert.True(RfReceiverDiscoveryService.IsProbeDue(node, t0.AddMinutes(3)));
    }

    [Fact]
    public void Uptime_counters_roll_so_they_cover_about_the_last_day()
    {
        var t0 = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var node = LiveReceiverHost.Node("a.example.org");
        (node.SuccessfulProbes24h, node.TotalProbes24h, node.UptimeWindowStartUtc) = (100, 100, t0);

        RfReceiverDiscoveryService.RecordProbe(node, new ProbeOutcome(false, null, null, "Timed out"), t0.AddHours(13));
        Assert.Equal((50, 51), (node.SuccessfulProbes24h, node.TotalProbes24h)); // halved once, then this probe
        Assert.Equal(t0.AddHours(12), node.UptimeWindowStartUtc);

        RfReceiverDiscoveryService.RecordProbe(node, new ProbeOutcome(false, null, null, "Timed out"), t0.AddHours(37));
        Assert.Equal((12, 13), (node.SuccessfulProbes24h, node.TotalProbes24h)); // two more half-lives

        RfReceiverDiscoveryService.RecordProbe(node, new ProbeOutcome(true, 80, 200, null), t0.AddDays(30));
        Assert.Equal((1, 1, 100.0), (node.SuccessfulProbes24h, node.TotalProbes24h, RfReceiverDiscoveryService.UptimePercent(node)));
    }
}

public class ReceiverDiscoveryTests
{
    [Fact]
    public async Task Registry_sync_stores_safe_receivers_and_drops_loopback_private_and_lan_hosts()
    {
        var handler = new FakeFeedHandler().RespondJson(LiveReceiverHost.Registry, LiveReceiverHost.V4Payload);
        await using var factory = LiveReceiverHost.Create(handler);

        var result = await factory.Discovery().SyncRegistryAsync(CancellationToken.None);

        Assert.Equal((LiveReceiverHost.Registry, false, 6, 3, 0, 4, 3), (result.RegistryUrl, result.UsedFallback, result.Received, result.Added, result.Updated, result.Rejected, result.Blocked));
        var stored = await factory.WithDbAsync(db => db.RfLiveReceivers.OrderBy(n => n.ExternalKey).ToListAsync());
        Assert.Equal(["kiwi.example.com:8073", "owrx-alpha", "websdr.example.net:8901"], stored.Select(n => n.ExternalKey));
        Assert.All(stored, n => Assert.Equal((ReceiverSources.Registry, false), (n.Source, n.IsOnline)));
        Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("private", StringComparison.Ordinal) || u.Contains("127.0.0.1", StringComparison.Ordinal));
        Assert.DoesNotContain(LiveReceiverHost.Fallback, handler.RequestedUrls);

        // A second sync updates in place: no duplicates.
        var again = await factory.Discovery().SyncRegistryAsync(CancellationToken.None);
        Assert.Equal((0, 3), (again.Added, again.Updated));
        Assert.Equal(3, await factory.WithDbAsync(db => db.RfLiveReceivers.CountAsync()));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task A_failing_primary_registry_falls_back_to_the_legacy_list(HttpStatusCode status)
    {
        var handler = new FakeFeedHandler()
            .RespondJson(LiveReceiverHost.Registry, "{}", status)
            .RespondJson(LiveReceiverHost.Fallback, """[{"name":"Fallback SDR","hostname":"fallback.example.org","port":8901,"software":"WebSDR"}]""");
        await using var factory = LiveReceiverHost.Create(handler);

        var result = await factory.Discovery().SyncRegistryAsync(CancellationToken.None);

        Assert.Equal((LiveReceiverHost.Fallback, true, 1), (result.RegistryUrl, result.UsedFallback, result.Added));
        Assert.Contains($"HTTP {(int)status}", result.Error);
    }

    [Fact]
    public async Task When_every_registry_fails_nothing_is_changed_and_the_error_is_reported()
    {
        var handler = new FakeFeedHandler().RespondJson(LiveReceiverHost.Registry, "{\"not\":\"a list\"}");
        await using var factory = LiveReceiverHost.Create(handler);
        await factory.AddNodesAsync(LiveReceiverHost.Node("kept.example.org"));

        var result = await factory.Discovery().SyncRegistryAsync(CancellationToken.None);

        Assert.Null(result.RegistryUrl);
        Assert.StartsWith("Receiver registry unavailable", result.Error);
        Assert.Equal(1, await factory.WithDbAsync(db => db.RfLiveReceivers.CountAsync()));
    }

    [Fact]
    public async Task Registry_data_never_overwrites_a_fresher_direct_push()
    {
        var handler = new FakeFeedHandler().RespondJson(LiveReceiverHost.Registry,
            """[{"name":"Registry name","hostname":"phantom.example.org","port":9002,"users":1,"max_users":5,"software":"PhantomSDR+"}]""");
        await using var factory = LiveReceiverHost.Create(handler);
        var client = factory.CreateClient();

        var push = await client.PostAsJsonAsync(RfReceiverEndpoints.PushRoute, new
        {
            name = "Pushed name", hostname = "phantom.example.org", port = 9002, users = 7, max_users = 20, software = "PhantomSDR+",
            center_frequency = 15_000_000, bandwidth = 30_000_000, grid_locator = "FN31pr", antenna = "Loop",
        });
        Assert.Equal(HttpStatusCode.OK, push.StatusCode);
        Assert.Equal(new DirectPushResultDto("phantom.example.org:9002", true), await push.Content.ReadFromJsonAsync<DirectPushResultDto>());

        await factory.Discovery().SyncRegistryAsync(CancellationToken.None);

        var node = await factory.WithDbAsync(db => db.RfLiveReceivers.SingleAsync());
        Assert.Equal(("Pushed name", 7, 20, ReceiverSources.DirectPush, "Loop"), (node.Name, node.Users, node.MaxUsers, node.Source, node.Antenna));
        Assert.Equal((0L, 30_000_000L), (node.RangeStartHz, node.RangeEndHz));

        // Once the push is stale, the registry takes over again.
        await factory.WithDbAsync(async db =>
        {
            var n = await db.RfLiveReceivers.SingleAsync();
            n.LastPushUtc = DateTimeOffset.UtcNow - RfReceiverDiscoveryService.PushFreshness - TimeSpan.FromMinutes(1);
            return await db.SaveChangesAsync();
        });
        await factory.Discovery().SyncRegistryAsync(CancellationToken.None);
        node = await factory.WithDbAsync(db => db.RfLiveReceivers.SingleAsync());
        Assert.Equal(("Registry name", 1, ReceiverSources.Registry), (node.Name, node.Users, node.Source));
    }

    [Fact]
    public async Task A_probe_round_records_results_and_prunes_offline_receivers_unseen_for_seven_days()
    {
        var outcomes = new ConcurrentDictionary<string, ProbeOutcome>();
        await using var factory = LiveReceiverHost.Create(new FakeFeedHandler(), services => services.UseFakeProber(outcomes));
        var old = DateTimeOffset.UtcNow.AddDays(-8);

        var up = LiveReceiverHost.Node("up.example.org", online: false);
        var stale = LiveReceiverHost.Node("stale.example.org", online: false);
        stale.LastSeenUtc = old;
        var recent = LiveReceiverHost.Node("recent.example.org", online: false);
        recent.LastSeenUtc = DateTimeOffset.UtcNow.AddDays(-2);
        var revived = LiveReceiverHost.Node("revived.example.org", online: false);
        revived.LastSeenUtc = old;
        await factory.AddNodesAsync(up, stale, recent, revived);
        outcomes[up.Url] = new ProbeOutcome(true, 42, 200, null);
        outcomes[revived.Url] = new ProbeOutcome(true, 300, 200, null);

        var result = await factory.Discovery().ProbeAllAsync(CancellationToken.None);

        Assert.Equal((4, 2, 2, 0, 1), (result.Probed, result.Online, result.Offline, result.Skipped, result.Pruned));
        var nodes = await factory.WithDbAsync(db => db.RfLiveReceivers.ToDictionaryAsync(n => n.ExternalKey));
        Assert.Equal(["recent.example.org", "revived.example.org", "up.example.org"], nodes.Keys.Order());
        Assert.Equal((true, (int?)42, 0), (nodes["up.example.org"].IsOnline, nodes["up.example.org"].LatencyMs, nodes["up.example.org"].ConsecutiveProbeFailures));
        Assert.Equal((false, 1), (nodes["recent.example.org"].IsOnline, nodes["recent.example.org"].ConsecutiveProbeFailures));
        Assert.True(nodes["revived.example.org"].LastSeenUtc > DateTimeOffset.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task The_refresh_endpoint_syncs_and_probes_in_the_background_and_reports_progress()
    {
        var outcomes = new ConcurrentDictionary<string, ProbeOutcome>();
        outcomes["http://owrx.example.org:8073/"] = new ProbeOutcome(true, 90, 200, null);
        outcomes["http://kiwi.example.com:8073/"] = new ProbeOutcome(true, 210, 200, null);
        var handler = new FakeFeedHandler().RespondJson(LiveReceiverHost.Registry, LiveReceiverHost.V4Payload);
        await using var factory = LiveReceiverHost.Create(handler, services => services.UseFakeProber(outcomes));
        var client = factory.CreateClient();

        var refresh = await client.PostAsync("/api/rf/receivers/refresh", null);
        Assert.Equal(HttpStatusCode.Accepted, refresh.StatusCode);

        LiveReceiverStatsDto stats;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        do
        {
            await Task.Delay(50);
            stats = (await client.GetFromJsonAsync<LiveReceiverStatsDto>("/api/rf/receivers/stats"))!;
        }
        while ((stats.IsRunning || stats.LastProbeUtc is null) && DateTime.UtcNow < deadline);

        Assert.Equal((3, 2, 4, (int?)150), (stats.Total, stats.Online, stats.Listeners, stats.MedianLatencyMs));
        Assert.NotNull(stats.LastRegistrySyncUtc);
        Assert.Equal(LiveReceiverHost.Registry, stats.RegistryUrl);
        Assert.Equal(
            [new SoftwareCountDto("KiwiSDR", 1, 1), new SoftwareCountDto("OpenWebRX+", 1, 1), new SoftwareCountDto("WebSDR", 1, 0)],
            stats.BySoftware);

        var summary = (await client.GetFromJsonAsync<DashboardSummaryDto>("/api/dashboard/summary"))!.Modules.Single(m => m.ModuleKey == "rf");
        Assert.Equal(["2", "4", "150", "10"], summary.Metrics.Select(m => m.Value));
        Assert.Equal("ms", summary.Metrics[2].Unit);
        Assert.Contains("2 of 3 web receivers online", summary.Headline);

        var activity = factory.Services.GetRequiredService<LiveActivityTracker>().Snapshot(true);
        Assert.Contains(activity.Modules, m => m.ModuleKey == "rf" && m.LastMessage!.Contains("2 of 3 receivers online", StringComparison.Ordinal));
    }
}

public class LiveReceiverApiTests
{
    private static async Task<PulseApiFactory> SeededAsync(IDictionary<string, string?>? settings = null)
    {
        var factory = LiveReceiverHost.Create(new FakeFeedHandler(), settings: settings);
        await factory.AddNodesAsync(
            LiveReceiverHost.Node("owrx.example.org", "OpenWebRX", users: 2, maxUsers: 8, latency: 150, lat: 40.7, lon: -74.0),
            LiveReceiverHost.Node("full.example.org", "KiwiSDR", users: 4, maxUsers: 4, latency: 60, lat: 51.5, lon: -0.12),
            LiveReceiverHost.Node("vhf.example.org", "OpenWebRX", users: 0, maxUsers: 0, start: 144_000_000, end: 146_000_000, latency: 300, lat: null, lon: null),
            LiveReceiverHost.Node("down.example.org", "WebSDR", online: false));
        return factory;
    }

    private static async Task<List<LiveReceiverDto>> ListAsync(HttpClient client, string query) =>
        (await client.GetFromJsonAsync<LiveReceiverListDto>("/api/rf/receivers" + query))!.Items.ToList();

    [Fact]
    public async Task Lists_online_receivers_by_latency_with_filters_for_band_frequency_slots_software_and_text()
    {
        await using var factory = await SeededAsync();
        var client = factory.CreateClient();

        var all = (await client.GetFromJsonAsync<LiveReceiverListDto>("/api/rf/receivers"))!;
        Assert.Equal((4, 3), (all.Total, all.Matched));
        Assert.Equal(["full.example.org", "owrx.example.org", "vhf.example.org"], all.Items.Select(i => i.Name));

        Assert.Equal(4, (await ListAsync(client, "?onlineOnly=false")).Count);
        Assert.Equal(["owrx.example.org", "vhf.example.org"], (await ListAsync(client, "?hasOpenSlots=true")).Select(i => i.Name));
        Assert.Equal(["full.example.org", "owrx.example.org"], (await ListAsync(client, "?freqHz=7074000")).Select(i => i.Name));
        Assert.Equal(["vhf.example.org"], (await ListAsync(client, "?minHz=144000000&maxHz=148000000")).Select(i => i.Name));
        Assert.Equal(["owrx.example.org", "vhf.example.org"], (await ListAsync(client, "?software=openwebrx&sort=name")).Select(i => i.Name));
        Assert.Equal(["full.example.org"], (await ListAsync(client, "?q=FULL")).Select(i => i.Name));
        Assert.Equal(["full.example.org", "owrx.example.org", "vhf.example.org"], (await ListAsync(client, "?sort=users")).Select(i => i.Name));

        var full = all.Items[0];
        Assert.Equal((true, 90.0), (full.IsFull, full.UptimePercent));
        Assert.False(all.Items[2].IsFull); // max users unknown: never "full"
    }

    [Fact]
    public async Task Distance_bearing_and_deep_links_follow_the_requested_grid_frequency_and_mode()
    {
        await using var factory = await SeededAsync(new Dictionary<string, string?> { ["RfBench:HomeGrid"] = "IO91wm" });
        var client = factory.CreateClient();

        var fromHome = (await client.GetFromJsonAsync<LiveReceiverListDto>("/api/rf/receivers?sort=distance"))!;
        Assert.Equal("IO91wm", fromHome.FromGrid);
        Assert.Equal("full.example.org", fromHome.Items[0].Name); // London is next door
        Assert.True(fromHome.Items[0].DistanceKm < 10);
        Assert.Null(fromHome.Items[2].DistanceKm); // no coordinates

        var fromNy = await ListAsync(client, "?fromGrid=FN30&freqHz=7074000&tuneMode=USB");
        var owrx = fromNy.Single(i => i.Name == "owrx.example.org");
        Assert.True(owrx.DistanceKm < 100);
        Assert.Equal("http://owrx.example.org:8073/#freq=7074000,mod=usb", owrx.DeepLinkUrl);
        Assert.Equal("http://full.example.org:8073/?f=7074", fromNy.Single(i => i.Name == "full.example.org").DeepLinkUrl);
        var london = fromNy.Single(i => i.Name == "full.example.org");
        Assert.InRange(london.BearingDeg!.Value, 40, 60);

        Assert.Equal("http://vhf.example.org:8073/", (await ListAsync(client, "?onlineOnly=true&tuneMode=usb")).Single(i => i.Name == "vhf.example.org").DeepLinkUrl);
    }

    [Theory]
    [InlineData("?sort=random", "sort")]
    [InlineData("?tuneMode=dsb", "tuneMode")]
    [InlineData("?fromGrid=ZZ99", "fromGrid")]
    [InlineData("?freqHz=-5", "freqHz")]
    [InlineData("?minHz=10&maxHz=5", "maxHz")]
    public async Task Invalid_list_parameters_are_rejected(string query, string key)
    {
        await using var factory = LiveReceiverHost.Create(new FakeFeedHandler());
        var response = await factory.CreateClient().GetAsync("/api/rf/receivers" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<ValidationProblemDetails>())!.Errors.ContainsKey(key));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("10.1.2.3")]
    [InlineData("192.168.1.20")]
    [InlineData("169.254.169.254")]
    [InlineData("sdr.private.test")]
    [InlineData("[::1]")]
    public async Task Direct_push_rejects_loopback_private_and_link_local_hosts(string host)
    {
        await using var factory = LiveReceiverHost.Create(new FakeFeedHandler());

        var response = await factory.CreateClient().PostAsJsonAsync(RfReceiverEndpoints.PushRoute,
            new { name = "Sneaky", hostname = host, port = 8073, software = "NovaSDR" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<ValidationProblemDetails>())!.Errors.ContainsKey("hostname"));
        Assert.Equal(0, await factory.WithDbAsync(db => db.RfLiveReceivers.CountAsync()));
    }

    [Fact]
    public async Task Direct_push_validates_its_body_and_updates_in_place()
    {
        await using var factory = LiveReceiverHost.Create(new FakeFeedHandler());
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(RfReceiverEndpoints.PushRoute,
            new StringContent("{oops", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(RfReceiverEndpoints.PushRoute,
            new StringContent(new string(' ', RfReceiverEndpoints.MaxPushBytes + 1), Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(RfReceiverEndpoints.PushRoute, new { name = "No host" })).StatusCode);

        var body = new { receiver_id = "nova-1", name = "Nova", hostname = "nova.example.org", port = 443, users = 1, max_users = 10, software = "NovaSDR" };
        Assert.True((await (await client.PostAsJsonAsync(RfReceiverEndpoints.PushRoute, body)).Content.ReadFromJsonAsync<DirectPushResultDto>())!.Created);
        Assert.False((await (await client.PostAsJsonAsync(RfReceiverEndpoints.PushRoute, body with { users = 5 })).Content.ReadFromJsonAsync<DirectPushResultDto>())!.Created);

        var node = await factory.WithDbAsync(db => db.RfLiveReceivers.SingleAsync());
        Assert.Equal(("nova-1", "https://nova.example.org/", 5, ReceiverSources.DirectPush), (node.ExternalKey, node.Url, node.Users, node.Source));

        var hit = (await client.GetFromJsonAsync<GlobalSearchResponseDto>("/api/search?q=nova"))!.Hits.Single(h => h.Badge == "Receiver");
        Assert.Equal(("Nova", "https://nova.example.org/"), (hit.Title, hit.ExternalUrl));
    }

    [Fact]
    public async Task A_second_refresh_while_one_runs_is_refused()
    {
        var gate = new TaskCompletionSource();
        var handler = new FakeFeedHandler().Respond(LiveReceiverHost.Registry, _ =>
        {
            gate.Task.Wait(TimeSpan.FromSeconds(10));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
        });
        await using var factory = LiveReceiverHost.Create(handler);
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync("/api/rf/receivers/refresh", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync("/api/rf/receivers/refresh", null)).StatusCode);
        gate.SetResult();
    }

    [Fact]
    public async Task Config_reports_the_map_style_and_tuning_modes()
    {
        await using var factory = LiveReceiverHost.Create(new FakeFeedHandler(), settings: new Dictionary<string, string?>
        {
            ["RfBench:MapStyleUrl"] = "javascript:alert(1)",
        });
        var config = (await factory.CreateClient().GetFromJsonAsync<RfConfigDto>("/api/rf/config"))!;

        Assert.Equal("", config.MapStyleUrl); // only http(s) styles are passed to the browser
        Assert.False(config.LiveDiscovery);
        Assert.Equal(["usb", "lsb", "cw", "am", "nfm", "fm"], config.TuneModes);
    }
}
