using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Hubertech.Pulse.Tests.Autodesk;
using Hubertech.Pulse.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Hubertech.Pulse.Tests.Discovery;

/// <summary><c>GET /api/system/activity</c> and the <c>AutoDiscovery:Enabled</c> kill switch, on real SQLite files.</summary>
public sealed class ActivityEndpointTests : IDisposable
{
    private const string Feed = "https://feeds.example.com/revit.xml";

    private readonly TempPulseDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private PulseApiFactory Host(bool autoDiscovery, OutboundRecorder recorder, FakeFeedHandler? handler = null) => new()
    {
        ConnectionString = _temp.ConnectionString,
        Settings = new Dictionary<string, string?>
        {
            ["AutoDiscovery:Enabled"] = autoDiscovery ? "true" : "false",
            ["AutoDiscovery:StartupDelaySeconds"] = "0",
            ["AutodeskPulse:EnableBackgroundSync"] = "true",
            ["DeepRecipes:CrawlIntervalHours"] = "1",
        },
        ConfigureServices = services =>
        {
            recorder.Install(services);
            if (handler is not null)
            {
                services.AddHttpClient(AutodeskFeedSyncService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            }
        },
    };

    /// <summary>Session 1 (everything off): stores one feed that was last synced two days ago.</summary>
    private async Task<Guid> SeedStaleFeedAsync()
    {
        await using var setup = Host(autoDiscovery: false, new OutboundRecorder());
        return await setup.AddSourceAsync(Feed, lastSynced: DateTimeOffset.UtcNow.AddDays(-2));
    }

    private static async Task<JsonElement> GetActivityAsync(HttpClient client)
    {
        var response = await client.GetAsync(DiscoveryModule.ActivityRoute);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Activity_has_the_documented_schema()
    {
        await using var factory = new PulseApiFactory();

        var body = await GetActivityAsync(factory.CreateClient());

        Assert.Equal(["autoDiscoveryEnabled", "modules", "updatedUtc"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.False, body.GetProperty("autoDiscoveryEnabled").ValueKind);
        Assert.Equal(JsonValueKind.Array, body.GetProperty("modules").ValueKind);
        Assert.True(body.GetProperty("updatedUtc").TryGetDateTimeOffset(out _));
    }

    [Fact]
    public async Task Kill_switch_off_short_circuits_every_background_pass()
    {
        var sourceId = await SeedStaleFeedAsync();
        var handler = new FakeFeedHandler().RespondXml(Feed, AutodeskTestHost.Rss(("r1", "Revit news", "IUpdater", null)));
        var recorder = new OutboundRecorder().Allow(Feed);
        await using var factory = Host(autoDiscovery: false, recorder, handler);
        var client = factory.CreateClient();

        await Task.Delay(1500); // Long enough for a 0-second-delay startup pass to have fetched.

        Assert.Empty(recorder.Requests);
        Assert.Equal(0, recorder.DnsLookups);
        var activity = await GetActivityAsync(client);
        Assert.False(activity.GetProperty("autoDiscoveryEnabled").GetBoolean());
        Assert.Equal(0, activity.GetProperty("modules").GetArrayLength());

        // Manual sync is a user action and still works with the kill switch off.
        var manual = await client.PostAsync($"/api/autodesk/sources/{sourceId}/sync", null);
        Assert.Equal(HttpStatusCode.OK, manual.StatusCode);
        Assert.Equal([Feed], recorder.Requests);
    }

    [Fact]
    public async Task Startup_discovery_reports_progress_and_finishes_idle()
    {
        await SeedStaleFeedAsync();
        var handler = new FakeFeedHandler().RespondXml(Feed, AutodeskTestHost.Rss(
            ("r1", "Revit 2026 API", "IUpdater", "Mon, 06 Jan 2025 10:00:00 GMT"),
            ("r2", "Civil 3D corridors", "Corridor", "Tue, 07 Jan 2025 10:00:00 GMT")));
        var recorder = new OutboundRecorder().Allow(Feed);
        await using var factory = Host(autoDiscovery: true, recorder, handler);
        var client = factory.CreateClient();

        JsonElement autodesk = default;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var modules = (await GetActivityAsync(client)).GetProperty("modules").EnumerateArray().ToList();
            autodesk = modules.FirstOrDefault(m => m.GetProperty("moduleKey").GetString() == "autodesk");
            if (autodesk.ValueKind == JsonValueKind.Object && !autodesk.GetProperty("isRunning").GetBoolean()) break;
            await Task.Delay(50);
        }

        Assert.Equal(
            ["moduleKey", "isRunning", "phase", "discovered", "added", "healed", "quarantined", "lastMessage", "startedUtc", "finishedUtc"],
            autodesk.EnumerateObject().Select(p => p.Name));
        Assert.False(autodesk.GetProperty("isRunning").GetBoolean());
        Assert.Equal("Idle", autodesk.GetProperty("phase").GetString());
        Assert.Equal(2, autodesk.GetProperty("added").GetInt32());
        Assert.Equal(0, autodesk.GetProperty("healed").GetInt32());
        Assert.Contains("2 new items", autodesk.GetProperty("lastMessage").GetString());
        Assert.True(autodesk.GetProperty("finishedUtc").GetDateTimeOffset() >= autodesk.GetProperty("startedUtc").GetDateTimeOffset());
        Assert.True((await GetActivityAsync(client)).GetProperty("autoDiscoveryEnabled").GetBoolean());
        Assert.Equal([Feed], recorder.Requests);
    }
}

/// <summary>Autodesk Pulse sources heal themselves: moved feeds are followed and rewritten, failures back off.</summary>
public class AutodeskSelfHealingTests
{
    private const string Site = "https://feeds.example.com";
    private const string OldFeed = Site + "/old.xml";

    // Dated yesterday: older items would (correctly) mark the source dormant, i.e. Stale.
    private static readonly string Rss = AutodeskTestHost.Rss(("n1", "Revit 2027 API", "DirectShape", DateTimeOffset.UtcNow.AddDays(-1).ToString("r")));

    /// <summary>All outbound clients share the fake network; DNS for redirect checks is faked too.</summary>
    private static PulseApiFactory Create(FakeFeedHandler handler) => AutodeskTestHost.Create(handler, services =>
    {
        services.AddHttpClient(ResilientHttpFetcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddSingleton(DiscoveryKit.Validator());
    });

    private static HttpResponseMessage Moved(HttpStatusCode status, string location)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri(location);
        return response;
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task Permanent_redirects_rewrite_the_stored_feed_url(HttpStatusCode status)
    {
        const string newFeed = Site + "/new.xml";
        var handler = new FakeFeedHandler().Respond(OldFeed, _ => Moved(status, newFeed)).RespondXml(newFeed, Rss);
        await using var factory = Create(handler);
        var id = await factory.AddSourceAsync(OldFeed);

        var result = await factory.Sync().SyncSourceAsync(id, CancellationToken.None);

        Assert.Null(result!.Error);
        Assert.Equal(newFeed, result.HealedUrl);
        Assert.Equal(1, result.Inserted);
        var source = await factory.WithDbAsync(db => db.AutodeskFeedSources.SingleAsync());
        Assert.Equal(newFeed, source.FeedUrl);
        Assert.Equal(SourceLifecycleState.Active, source.State);

        await factory.Sync().SyncSourceAsync(id, CancellationToken.None);
        Assert.Equal([OldFeed, newFeed, newFeed], handler.RequestedUrls);
    }

    [Fact]
    public async Task Temporary_redirects_leave_the_stored_url_alone()
    {
        const string mirror = Site + "/mirror.xml";
        var handler = new FakeFeedHandler().Respond(OldFeed, _ => Moved(HttpStatusCode.Found, mirror)).RespondXml(mirror, Rss);
        await using var factory = Create(handler);
        var id = await factory.AddSourceAsync(OldFeed);

        var result = await factory.Sync().SyncSourceAsync(id, CancellationToken.None);

        Assert.Null(result!.HealedUrl);
        Assert.Equal(OldFeed, (await factory.WithDbAsync(db => db.AutodeskFeedSources.SingleAsync())).FeedUrl);
    }

    [Fact]
    public async Task A_redirect_to_a_url_another_source_owns_retires_the_duplicate_without_rewriting()
    {
        const string taken = Site + "/taken.xml";
        var handler = new FakeFeedHandler().Respond(OldFeed, _ => Moved(HttpStatusCode.MovedPermanently, taken)).RespondXml(taken, Rss);
        await using var factory = Create(handler);
        var id = await factory.AddSourceAsync(OldFeed, name: "A");
        await factory.AddSourceAsync(taken, name: "B");

        var result = await factory.Sync().SyncSourceAsync(id, CancellationToken.None);

        Assert.Null(result!.Error);
        Assert.Null(result.HealedUrl);
        Assert.Equal("Retired", result.State);
        var source = await factory.WithDbAsync(db => db.AutodeskFeedSources.SingleAsync(s => s.Id == id));
        Assert.Equal(OldFeed, source.FeedUrl);
        Assert.Equal(SourceLifecycleState.Retired, source.State);
    }

    [Fact]
    public async Task Redirects_into_the_private_network_fail_the_sync_without_rewriting()
    {
        var handler = new FakeFeedHandler().Respond(OldFeed, _ => Moved(HttpStatusCode.MovedPermanently, "http://192.168.1.1/feed.xml"));
        await using var factory = Create(handler);
        var id = await factory.AddSourceAsync(OldFeed);

        var result = await factory.Sync().SyncSourceAsync(id, CancellationToken.None);

        Assert.Contains("blocked", result!.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Null(result.HealedUrl);
        Assert.Equal([OldFeed], handler.RequestedUrls);
        var source = await factory.WithDbAsync(db => db.AutodeskFeedSources.SingleAsync());
        Assert.Equal(OldFeed, source.FeedUrl);
        Assert.Equal(1, source.ConsecutiveFailures);
    }

    [Fact]
    public async Task A_feed_that_returns_404_is_found_again_on_its_home_page()
    {
        const string moved = Site + "/blog/feed/";
        var handler = new FakeFeedHandler()
            .Respond(Site + "/", _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """<html><head><link rel="alternate" type="application/rss+xml" href="/blog/feed/"></head><body></body></html>""",
                    System.Text.Encoding.UTF8, "text/html"),
            })
            .RespondXml(moved, Rss);
        await using var factory = Create(handler);
        var id = await factory.AddSourceAsync(OldFeed); // OldFeed is not routed: 404.

        var result = await factory.Sync().SyncSourceAsync(id, CancellationToken.None);

        Assert.Null(result!.Error);
        Assert.Equal(moved, result.HealedUrl);
        Assert.Equal(1, result.Inserted);
        Assert.Equal([OldFeed, Site + "/", moved], handler.RequestedUrls);
        var source = await factory.WithDbAsync(db => db.AutodeskFeedSources.SingleAsync());
        Assert.Equal((moved, SourceLifecycleState.Active, 0), (source.FeedUrl, source.State, source.ConsecutiveFailures));
    }

    [Fact]
    public async Task Repeated_failures_back_off_and_the_background_pass_skips_sources_that_are_not_due()
    {
        var handler = new FakeFeedHandler().Respond(OldFeed, _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await using var factory = Create(handler);
        var id = await factory.AddSourceAsync(OldFeed);

        for (var i = 0; i < 3; i++)
        {
            await factory.Sync().SyncSourceAsync(id, CancellationToken.None);
        }

        var source = await factory.WithDbAsync(db => db.AutodeskFeedSources.SingleAsync());
        Assert.Equal(SourceLifecycleState.Stale, source.State);
        Assert.Equal(3, source.ConsecutiveFailures);
        Assert.Equal(503, source.LastHttpStatus);
        Assert.InRange(source.NextRetryUtc!.Value - DateTimeOffset.UtcNow, TimeSpan.FromHours(3.9), TimeSpan.FromHours(4));

        var before = handler.Requests.Count;
        Assert.Empty(await factory.Sync().SyncStaleAsync(CancellationToken.None));
        Assert.Equal(before, handler.Requests.Count);
    }

    [Fact]
    public async Task Long_quarantined_sources_are_retired_and_pinned_ones_are_kept()
    {
        var handler = new FakeFeedHandler();
        await using var factory = Create(handler);
        var unpinned = await factory.AddSourceAsync(Site + "/a.xml", name: "A");
        var pinned = await factory.AddSourceAsync(Site + "/b.xml", name: "B");
        var longAgo = DateTimeOffset.UtcNow.AddDays(-15);
        await factory.WithDbAsync(db => db.AutodeskFeedSources.ExecuteUpdateAsync(s => s
            .SetProperty(x => x.State, SourceLifecycleState.Quarantined)
            .SetProperty(x => x.StateChangedUtc, longAgo)
            .SetProperty(x => x.NextRetryUtc, DateTimeOffset.UtcNow.AddDays(3))
            .SetProperty(x => x.UserPinned, x => x.Id == pinned)));

        await factory.Sync().SyncStaleAsync(CancellationToken.None);

        var states = await factory.WithDbAsync(db => db.AutodeskFeedSources.ToDictionaryAsync(s => s.Id, s => s.State));
        Assert.Equal(SourceLifecycleState.Retired, states[unpinned]);
        Assert.Equal(SourceLifecycleState.Quarantined, states[pinned]);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Feeds_with_nothing_new_for_longer_than_the_dormancy_threshold_go_stale()
    {
        var handler = new FakeFeedHandler().RespondXml(OldFeed,
            AutodeskTestHost.Rss(("o1", "Old Revit post", "IUpdater", DateTimeOffset.UtcNow.AddDays(-200).ToString("r"))));
        await using var factory = Create(handler);
        var id = await factory.AddSourceAsync(OldFeed);

        var result = await factory.Sync().SyncSourceAsync(id, CancellationToken.None);

        Assert.Null(result!.Error);
        Assert.Equal("Stale", result.State);
        var source = await factory.WithDbAsync(db => db.AutodeskFeedSources.SingleAsync());
        Assert.Equal(0, source.ConsecutiveFailures);
        // Every item is on-topic (0.8 of the score); nothing recent, so the recency share (0.2) is 0.
        Assert.Equal(0.8, source.QualityScore!.Value, 3);
        Assert.True(source.LastPublishedUtc < DateTimeOffset.UtcNow.AddDays(-199));
    }

    [Fact]
    public async Task Sources_expose_health_and_can_be_pinned()
    {
        await using var factory = Create(new FakeFeedHandler());
        var id = await factory.AddSourceAsync(OldFeed);
        var client = factory.CreateClient();

        var patched = await client.PatchAsJsonAsync($"/api/autodesk/sources/{id}", new { userPinned = true });
        patched.EnsureSuccessStatusCode();
        var body = await patched.Content.ReadFromJsonAsync<JsonElement>();

        Assert.True(body.GetProperty("userPinned").GetBoolean());
        Assert.Equal("Active", body.GetProperty("state").GetString());
        Assert.Equal("Manual", body.GetProperty("discoveredVia").GetString());
        Assert.Equal(0, body.GetProperty("consecutiveFailures").GetInt32());
        Assert.True((await factory.WithDbAsync(db => db.AutodeskFeedSources.SingleAsync())).UserPinned);
    }

    [Fact]
    public async Task Configured_seed_feeds_are_marked_as_seeds()
    {
        await using var factory = new PulseApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["AutodeskPulse:SeedFeeds:0:Name"] = "Seeded",
                ["AutodeskPulse:SeedFeeds:0:FeedUrl"] = Site + "/seed.xml",
                ["AutodeskPulse:SeedFeeds:0:Kind"] = "RssAtom",
            },
        };

        var sources = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/autodesk/sources");

        Assert.Equal("Seed", Assert.Single(sources.EnumerateArray().ToList()).GetProperty("discoveredVia").GetString());
    }
}
