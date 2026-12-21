using System.Net;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Microsoft.EntityFrameworkCore;

namespace Hubertech.Pulse.Tests.Autodesk;

public class AutodeskSyncTests
{
    private const string FeedUrl = "https://feeds.example.com/dev-blog.xml";

    private static readonly string TwoPosts = AutodeskTestHost.Rss(
        ("p1", "Revit 2025 FilteredElementCollector", "Use a Transaction", "Mon, 06 Jan 2025 16:45:00 GMT"),
        ("p2", "AutoCAD CommandMethod basics", "AcDb objects", "Tue, 07 Jan 2025 16:45:00 GMT"));

    [Fact]
    public async Task Upsert_is_idempotent_per_source_and_external_id()
    {
        var handler = new FakeFeedHandler().RespondXml(FeedUrl, TwoPosts);
        await using var factory = AutodeskTestHost.Create(handler);
        var sourceId = await factory.AddSourceAsync(FeedUrl);

        var first = await factory.Sync().SyncSourceAsync(sourceId, CancellationToken.None);
        var second = await factory.Sync().SyncSourceAsync(sourceId, CancellationToken.None);

        Assert.Equal((2, 0, 0), (first!.Inserted, first.Updated, first.Skipped));
        Assert.Equal((0, 0, 2), (second!.Inserted, second.Updated, second.Skipped));
        Assert.Equal(2, await factory.WithDbAsync(db => db.AutodeskItems.CountAsync()));
        Assert.Equal(2, await factory.WithDbAsync(async db => (await db.AutodeskFeedSources.SingleAsync()).ItemCount));
        // Exactly one FTS row per item, even after repeated syncs.
        Assert.Equal(2, await factory.WithDbAsync(db =>
            db.Database.SqlQuery<int>($"SELECT COUNT(*) AS \"Value\" FROM autodesk_pulse_items_fts").SingleAsync()));
    }

    [Fact]
    public async Task Duplicate_external_ids_within_one_feed_produce_one_row()
    {
        var xml = AutodeskTestHost.Rss(("dup", "First copy", "a", null), ("dup", "Second copy", "b", null));
        var handler = new FakeFeedHandler().RespondXml(FeedUrl, xml);
        await using var factory = AutodeskTestHost.Create(handler);
        var sourceId = await factory.AddSourceAsync(FeedUrl);

        var result = await factory.Sync().SyncSourceAsync(sourceId, CancellationToken.None);

        Assert.Equal(1, result!.Inserted);
        Assert.Equal("First copy", await factory.WithDbAsync(async db => (await db.AutodeskItems.SingleAsync()).Title));
    }

    [Fact]
    public async Task The_same_external_id_in_two_sources_is_two_items()
    {
        const string otherUrl = "https://feeds.example.com/other.xml";
        var handler = new FakeFeedHandler().RespondXml(FeedUrl, TwoPosts).RespondXml(otherUrl, TwoPosts);
        await using var factory = AutodeskTestHost.Create(handler);
        await factory.AddSourceAsync(FeedUrl, name: "A");
        await factory.AddSourceAsync(otherUrl, name: "B");

        var results = await factory.Sync().SyncAllEnabledAsync(CancellationToken.None);

        Assert.All(results, r => Assert.Equal(2, r.Inserted));
        Assert.Equal(4, await factory.WithDbAsync(db => db.AutodeskItems.CountAsync()));
    }

    [Fact]
    public async Task Changed_content_updates_in_place_and_keeps_read_and_bookmark_state()
    {
        var xml = TwoPosts;
        var handler = new FakeFeedHandler().Respond(FeedUrl, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml) });
        await using var factory = AutodeskTestHost.Create(handler);
        var sourceId = await factory.AddSourceAsync(FeedUrl);
        await factory.Sync().SyncSourceAsync(sourceId, CancellationToken.None);
        await factory.WithDbAsync(db => db.AutodeskItems.Where(i => i.ExternalId == "p1")
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.IsRead, true).SetProperty(i => i.IsBookmarked, true)));

        xml = AutodeskTestHost.Rss(
            ("p1", "Revit 2026 FilteredElementCollector (updated)", "Use a Transaction", "Mon, 06 Jan 2025 16:45:00 GMT"),
            ("p2", "AutoCAD CommandMethod basics", "AcDb objects", "Tue, 07 Jan 2025 16:45:00 GMT"));
        var result = await factory.Sync().SyncSourceAsync(sourceId, CancellationToken.None);

        Assert.Equal((0, 1, 1), (result!.Inserted, result.Updated, result.Skipped));
        var item = await factory.WithDbAsync(db => db.AutodeskItems.SingleAsync(i => i.ExternalId == "p1"));
        Assert.Equal("Revit 2026 FilteredElementCollector (updated)", item.Title);
        Assert.Equal("2026", item.DetectedVersionsCsv);
        Assert.True(item.IsRead);
        Assert.True(item.IsBookmarked);
    }

    [Fact]
    public async Task Sends_conditional_headers_and_treats_304_as_a_successful_sync()
    {
        var lastModified = new DateTimeOffset(2025, 1, 7, 12, 0, 0, TimeSpan.Zero);
        var calls = 0;
        var handler = new FakeFeedHandler().Respond(FeedUrl, request =>
        {
            if (++calls == 1)
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(TwoPosts) };
                ok.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
                ok.Content.Headers.LastModified = lastModified;
                return ok;
            }
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });
        await using var factory = AutodeskTestHost.Create(handler);
        var sourceId = await factory.AddSourceAsync(FeedUrl);
        await factory.Sync().SyncSourceAsync(sourceId, CancellationToken.None);

        var syncedOnce = await factory.WithDbAsync(db => db.AutodeskFeedSources.SingleAsync());
        await factory.WithDbAsync(db => db.AutodeskFeedSources.ExecuteUpdateAsync(s => s
            .SetProperty(x => x.LastError, "old failure")
            .SetProperty(x => x.LastSyncedUtc, DateTimeOffset.UtcNow.AddHours(-2))));

        var result = await factory.Sync().SyncSourceAsync(sourceId, CancellationToken.None);

        var conditional = handler.Requests[1];
        Assert.Equal("\"v1\"", Assert.Single(conditional.Headers.IfNoneMatch).ToString());
        Assert.Equal(lastModified, conditional.Headers.IfModifiedSince);
        Assert.Contains("HubertechPulse", conditional.Headers.UserAgent.ToString());

        Assert.True(result!.NotModified);
        Assert.Equal((0, 0, 0), (result.Inserted, result.Updated, result.Skipped));
        var source = await factory.WithDbAsync(db => db.AutodeskFeedSources.SingleAsync());
        Assert.Null(source.LastError);
        Assert.True(source.LastSyncedUtc > DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Equal("\"v1\"", source.ETag);
        Assert.Equal(syncedOnce.ItemCount, source.ItemCount);
        Assert.Equal(2, await factory.WithDbAsync(db => db.AutodeskItems.CountAsync()));
    }

    [Fact]
    public void Stale_source_selection_includes_never_synced_and_expired_sources_only()
    {
        var now = new DateTimeOffset(2025, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var interval = TimeSpan.FromMinutes(30);
        AutodeskFeedSource Source(string name, DateTimeOffset? synced, bool enabled = true) =>
            new() { Name = name, FeedUrl = $"https://x.example.com/{name}", Kind = FeedSourceKinds.RssAtom, LastSyncedUtc = synced, IsEnabled = enabled };

        var sources = new[]
        {
            Source("never", null),
            Source("stale", now.AddMinutes(-31)),
            Source("boundary", now.AddMinutes(-30)),
            Source("fresh", now.AddMinutes(-5)),
            Source("disabled-never", null, enabled: false),
        };

        var stale = AutodeskFeedSyncService.SelectStaleSources(sources, now, interval);

        Assert.Equal(["never", "stale", "boundary"], stale.Select(s => s.Name));
    }

    [Fact]
    public async Task Catch_up_pass_syncs_stale_sources_and_skips_fresh_ones()
    {
        const string never = "https://feeds.example.com/never.xml";
        const string stale = "https://feeds.example.com/stale.xml";
        const string fresh = "https://feeds.example.com/fresh.xml";
        const string disabled = "https://feeds.example.com/disabled.xml";
        var handler = new FakeFeedHandler()
            .RespondXml(never, TwoPosts).RespondXml(stale, TwoPosts).RespondXml(fresh, TwoPosts).RespondXml(disabled, TwoPosts);
        await using var factory = AutodeskTestHost.Create(handler);
        await factory.AddSourceAsync(never, name: "never");
        await factory.AddSourceAsync(stale, name: "stale", lastSynced: DateTimeOffset.UtcNow.AddMinutes(-45));
        await factory.AddSourceAsync(fresh, name: "fresh", lastSynced: DateTimeOffset.UtcNow.AddMinutes(-5));
        await factory.AddSourceAsync(disabled, name: "disabled", enabled: false);

        var results = await factory.Sync().SyncStaleAsync(CancellationToken.None);

        Assert.Equal(["never", "stale"], results.Select(r => r.SourceName).Order());
        Assert.Equal([never, stale], handler.RequestedUrls.Order());

        // Immediately afterwards nothing is stale any more.
        Assert.Empty(await factory.Sync().SyncStaleAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_failing_source_records_its_error_without_stopping_the_others()
    {
        const string broken = "https://feeds.example.com/broken.xml";
        const string badXml = "https://feeds.example.com/bad.xml";
        var handler = new FakeFeedHandler()
            .Respond(broken, _ => new HttpResponseMessage(HttpStatusCode.InternalServerError))
            .Respond(badXml, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>nope</html>") })
            .RespondXml(FeedUrl, TwoPosts);
        await using var factory = AutodeskTestHost.Create(handler);
        await factory.AddSourceAsync(broken, name: "a-broken");
        await factory.AddSourceAsync(badXml, name: "b-bad");
        await factory.AddSourceAsync(FeedUrl, name: "c-good");

        var results = await factory.Sync().SyncAllEnabledAsync(CancellationToken.None);

        Assert.Equal(3, results.Count);
        Assert.Contains("500", results[0].Error);
        Assert.Contains("Unsupported feed format", results[1].Error);
        Assert.Null(results[2].Error);
        Assert.Equal(2, results[2].Inserted);

        var sources = await factory.WithDbAsync(db => db.AutodeskFeedSources.OrderBy(s => s.Name).ToListAsync());
        Assert.NotNull(sources[0].LastError);
        Assert.Null(sources[0].LastSyncedUtc);
        Assert.NotNull(sources[1].LastError);
        Assert.Null(sources[2].LastError);
    }

    [Fact]
    public async Task Oversized_responses_are_rejected()
    {
        var huge = new string('x', (int)AutodeskFeedSyncService.MaxResponseBytes + 10);
        var handler = new FakeFeedHandler().Respond(FeedUrl, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(huge) });
        await using var factory = AutodeskTestHost.Create(handler);
        var sourceId = await factory.AddSourceAsync(FeedUrl);

        var result = await factory.Sync().SyncSourceAsync(sourceId, CancellationToken.None);

        Assert.Contains("5 MB", result!.Error);
    }

    [Fact]
    public async Task GitHub_release_sources_are_ingested_with_default_products()
    {
        const string url = "https://api.github.com/repos/acme/civil-tools/releases";
        const string json = """[{ "tag_name": "v1.0.0", "name": "Pipe tools 1.0", "html_url": "https://github.com/acme/civil-tools/releases/tag/v1.0.0", "published_at": "2025-02-01T00:00:00Z", "body": "First release", "author": { "login": "dev" } }]""";
        var handler = new FakeFeedHandler().Respond(url, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        await using var factory = AutodeskTestHost.Create(handler);
        var sourceId = await factory.AddSourceAsync(url, FeedSourceKinds.GitHubReleases, defaultProducts: "Civil 3D");

        await factory.Sync().SyncSourceAsync(sourceId, CancellationToken.None);

        var item = await factory.WithDbAsync(db => db.AutodeskItems.SingleAsync());
        Assert.Equal("Civil 3D", item.DetectedProductsCsv);
        Assert.Equal("dev", item.Author);
        Assert.Contains("github", handler.Requests[0].Headers.Accept.ToString());
    }
}
