using System.Net;
using System.Net.Http.Json;
using System.Text;
using Hubertech.Pulse.Api.Endpoints;
using Hubertech.Pulse.Api.Modules;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Hubertech.Pulse.Api.Modules.Recipes;
using Hubertech.Pulse.Tests.Autodesk;
using Hubertech.Pulse.Tests.Recipes;
using Hubertech.Pulse.Tests.Rf;
using Hubertech.Pulse.Api.Modules.Rf;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Hubertech.Pulse.Tests.Integration;

/// <summary>
/// End-to-end checks across AutodeskPulse, DeepRecipes and RfBench against a real SQLite file in a temp directory,
/// the way the app runs on a desktop: started, used, closed, and started again later.
/// </summary>
public sealed class CrossModuleIntegrationTests : IDisposable
{
    private readonly TempPulseDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private PulseApiFactory Host(OutboundRecorder? recorder = null, IDictionary<string, string?>? settings = null, Action<IServiceCollection>? configure = null)
    {
        var all = new Dictionary<string, string?>
        {
            // The shipped defaults for intermittent use, stated explicitly so the tests pin them down.
            ["AutoDiscovery:Enabled"] = "true",
            ["AutodeskPulse:EnableBackgroundSync"] = "true",
            ["AutodeskPulse:StartupDelaySeconds"] = "0",
            ["DeepRecipes:CrawlIntervalHours"] = "0",
            ["DeepRecipes:StartupDelaySeconds"] = "0",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>()) all[key] = value;
        return new PulseApiFactory
        {
            ConnectionString = _temp.ConnectionString,
            Settings = all,
            ConfigureServices = services =>
            {
                (recorder ?? new OutboundRecorder()).Install(services);
                configure?.Invoke(services);
            },
        };
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (T)Convert.ChangeType((await command.ExecuteScalarAsync())!, typeof(T));
    }

    [Fact]
    public async Task Health_reports_sqlite_connected()
    {
        await using var factory = Host();

        var response = await factory.CreateClient().GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<HealthResponseDto>())!;
        Assert.Equal(("Healthy", "SQLite", "Connected"), (body.Status, body.Database.Provider, body.Database.Status));
    }

    [Fact]
    public async Task Fresh_file_gets_every_table_fts_wal_busy_timeout_and_ten_rf_bands_across_restarts()
    {
        Assert.False(File.Exists(_temp.DatabasePath));

        await using (var first = Host())
        {
            (await first.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();

            await using var scope = first.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<Hubertech.Pulse.Api.Persistence.PulseDbContext>();
            var expected = db.Model.GetEntityTypes().Select(e => e.GetTableName()!).Distinct().ToList();
            Assert.Equal(11, expected.Count); // app settings, 3 Autodesk, 3 recipe, 4 RF tables

            // An EF connection gets busy_timeout from the interceptor on every open.
            var connection = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync();
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA busy_timeout;";
                Assert.Equal(5000L, (long)(await command.ExecuteScalarAsync())!);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }

            var tables = new List<string>();
            await using (var raw = new SqliteConnection(_temp.ConnectionString))
            {
                await raw.OpenAsync();
                await using var list = raw.CreateCommand();
                list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
                await using var reader = await list.ExecuteReaderAsync();
                while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
            }
            Assert.Empty(expected.Except(tables));
            Assert.Contains(AutodeskModel.FtsTable, tables);
            Assert.Contains("__EFMigrationsHistory", tables);
            var ftsSql = await ScalarAsync<string>(_temp.ConnectionString, $"SELECT sql FROM sqlite_master WHERE name = '{AutodeskModel.FtsTable}'");
            Assert.Contains("USING fts5", ftsSql, StringComparison.OrdinalIgnoreCase);

            // journal_mode is stored in the file, so a plain connection sees it too.
            Assert.Equal("wal", await ScalarAsync<string>(_temp.ConnectionString, "PRAGMA journal_mode;"));
            Assert.Equal(10L, await ScalarAsync<long>(_temp.ConnectionString, "SELECT COUNT(*) FROM rf_band_allocations"));
        }

        // Closing the app and starting it again (the normal intermittent pattern) must not reseed.
        await using (var second = Host())
        {
            (await second.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();
        }
        Assert.Equal(10L, await ScalarAsync<long>(_temp.ConnectionString, "SELECT COUNT(*) FROM rf_band_allocations"));
        Assert.Equal(10L, await ScalarAsync<long>(_temp.ConnectionString,
            "SELECT COUNT(*) FROM (SELECT DISTINCT ModuleName, Label FROM rf_band_allocations)"));
    }

    [Fact]
    public async Task Dashboard_lists_all_three_modules_with_their_routes()
    {
        await using var factory = Host();

        var summary = (await factory.CreateClient().GetFromJsonAsync<DashboardSummaryDto>("/api/dashboard/summary"))!;

        Assert.Equal(
            [("autodesk", "/autodesk"), ("recipes", "/recipes"), ("rf", "/rf")],
            summary.Modules.Select(m => (m.ModuleKey, m.RoutePath)).OrderBy(m => m.ModuleKey));
        Assert.All(summary.Modules, m => Assert.Equal(ModuleSummaryStatus.Ok, m.Status));
    }

    [Fact]
    public async Task Search_aggregates_hits_from_autodesk_recipes_and_rf()
    {
        const string feed = "https://feeds.example.com/aurora.xml";
        const string page = "https://kitchen.example.com/aurora-soup";
        var handler = new FakeFeedHandler()
            .RespondXml(feed, AutodeskTestHost.Rss(("a1", "Aurora add-in for Revit 2025", "Ribbon sample", "Mon, 06 Jan 2025 10:00:00 GMT")))
            .RespondHtml(page, RecipeTestHost.CleanRecipe("Aurora lentil soup", ["1 cup lentils", "1 onion"]))
            .Respond("https://kitchen.example.com/robots.txt", _ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var recorder = new OutboundRecorder().Allow(feed).Allow(page).Allow("https://kitchen.example.com/robots.txt");
        await using var factory = Host(recorder, configure: services =>
        {
            services.AddHttpClient(AutodeskFeedSyncService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddHttpClient(RecipeFetcher.PageClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddHttpClient(RecipeFetcher.RobotsClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddSingleton(new HostRequestThrottle(TimeProvider.System, TimeSpan.Zero));
        });
        var client = factory.CreateClient();

        var sourceId = await factory.AddSourceAsync(feed, lastSynced: DateTimeOffset.UtcNow);
        await factory.Sync().SyncSourceAsync(sourceId, CancellationToken.None);
        await factory.CrawlAsync(await factory.AddSeedAsync(page, RecipeSeedKinds.SinglePage));
        var log = await client.PostAsJsonAsync("/api/rf/logs", new
        {
            capturedUtc = "2026-03-01T03:00:00Z", moduleName = "Wideband CW Skimmer", frequencyHz = 14025000, mode = "CW", notes = "Aurora flutter on 20m",
        });
        Assert.Equal(HttpStatusCode.Created, log.StatusCode);
        var receiver = LiveReceiverHost.Node("aurora-rx.example.org");
        receiver.Name = "Aurora Borealis WebSDR";
        await factory.AddNodesAsync(receiver);

        var result = (await client.GetFromJsonAsync<GlobalSearchResponseDto>("/api/search?q=aurora"))!;

        Assert.Equal(["autodesk", "recipes", "rf"], result.Hits.Select(h => h.ModuleKey).Distinct().Order());
        Assert.Contains(result.Hits, h => h.ModuleKey == "autodesk" && h.Title.Contains("Aurora add-in"));
        Assert.Contains(result.Hits, h => h.ModuleKey == "recipes" && h.Title == "Aurora lentil soup");
        Assert.Contains(result.Hits, h => h.ModuleKey == "rf" && h.RoutePath == "/rf#rf-logbook");
        Assert.Contains(result.Hits, h => h.ModuleKey == "rf" && h.Title == "Aurora Borealis WebSDR" && h.ExternalUrl == receiver.Url);
        Assert.Empty((await client.GetFromJsonAsync<GlobalSearchResponseDto>("/api/search?q="))!.Hits);
    }

    public static TheoryData<string> UnsafeUrls =>
    [
        "http://127.0.0.1/feed.xml",
        "http://localhost:5180/health",
        "http://[::1]/feed",
        "http://10.1.2.3/feed",
        "http://192.168.0.10/rss",
        "http://169.254.169.254/latest/meta-data/",
        "https://intranet.private.test/feed.xml",
        "file:///C:/Windows/win.ini",
        "ftp://feeds.example.com/rss",
        "not a url",
    ];

    [Theory]
    [MemberData(nameof(UnsafeUrls))]
    public async Task Every_url_entry_point_rejects_unsafe_urls_the_same_way(string url)
    {
        var recorder = new OutboundRecorder();
        await using var factory = Host(recorder);
        var client = factory.CreateClient();

        async Task AssertRejected(HttpResponseMessage response, string field)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.True((await response.Content.ReadFromJsonAsync<ValidationProblemDetails>())!.Errors.ContainsKey(field));
        }

        await AssertRejected(await client.PostAsJsonAsync("/api/autodesk/sources",
            new { name = "Bad", feedUrl = url, kind = "RssAtom", defaultProductsCsv = "", defaultTagsCsv = "" }), "feedUrl");
        await AssertRejected(await client.PostAsJsonAsync("/api/recipes/seeds", new { name = "Bad", url, kind = "SinglePage" }), "url");
        await AssertRejected(await client.PostAsJsonAsync("/api/rf/bookmarks", new { name = "Bad", url }), "url");

        var opml = $"""<?xml version="1.0"?><opml version="2.0"><body><outline text="Bad" xmlUrl="{WebUtility.HtmlEncode(url)}"/></body></opml>""";
        var import = await client.PostAsync("/api/recipes/seeds/import-opml", new StringContent(opml, Encoding.UTF8, "text/x-opml"));
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        var imported = (await import.Content.ReadFromJsonAsync<OpmlImportResultDto>())!;
        Assert.Equal((0, 1), (imported.Added, imported.Rejected));

        // A receiver announcing itself is held to the same rule (its URL is built from hostname and port).
        await AssertRejected(await client.PostAsJsonAsync(RfReceiverEndpoints.PushRoute, new { name = "Bad", hostname = url, port = 8073 }), "hostname");

        Assert.Equal(0, await factory.WithDbAsync(async db =>
            await db.AutodeskFeedSources.CountAsync() + await db.RecipeSeeds.CountAsync() + await db.RfStationBookmarks.CountAsync()
            + await db.RfLiveReceivers.CountAsync()));
        Assert.Empty(recorder.Requests); // validation never fetches
    }

    [Fact]
    public async Task Backup_writes_a_queryable_snapshot_for_loopback_and_forbids_remote_callers()
    {
        await using var factory = Host();
        var client = factory.CreateClient();
        (await client.PostAsJsonAsync("/api/rf/logs", new
        {
            capturedUtc = "2026-03-01T03:00:00Z", moduleName = "APRS Tactical Tracker", frequencyHz = 144390000, mode = "NFM",
        })).EnsureSuccessStatusCode();
        var backups = Path.Combine(_temp.Root, SystemEndpoints.BackupFolderName);

        using var remote = new HttpRequestMessage(HttpMethod.Post, "/api/system/backup");
        remote.Headers.Add(PulseApiFactory.RemoteIpHeader, "203.0.113.9");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(remote)).StatusCode);
        Assert.False(Directory.Exists(backups) && Directory.EnumerateFiles(backups).Any());

        using var local = new HttpRequestMessage(HttpMethod.Post, "/api/system/backup");
        local.Headers.Add(PulseApiFactory.RemoteIpHeader, "127.0.0.1");
        var response = await client.SendAsync(local);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var snapshot = Assert.Single(Directory.GetFiles(backups, "*.db"));
        var snapshotConnection = $"Data Source={snapshot};Mode=ReadOnly;Pooling=False";
        Assert.Equal("ok", await ScalarAsync<string>(snapshotConnection, "PRAGMA integrity_check;"));
        Assert.Equal(10L, await ScalarAsync<long>(snapshotConnection, "SELECT COUNT(*) FROM rf_band_allocations"));
        Assert.Equal(1L, await ScalarAsync<long>(snapshotConnection, "SELECT COUNT(*) FROM rf_log_entries"));
    }

    [Fact]
    public async Task Cold_start_with_shipped_defaults_makes_no_outbound_requests()
    {
        var recorder = new OutboundRecorder();
        await using var factory = Host(recorder, new Dictionary<string, string?>
        {
            ["AutodeskPulse:SeedFeeds"] = null,
        });

        (await factory.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();
        await Task.Delay(1500); // let the Autodesk catch-up pass and the recipe scheduler run their first iteration

        Assert.Empty(recorder.Requests);
        Assert.Equal(0, recorder.DnsLookups);
    }

    [Fact]
    public async Task Kill_switch_off_means_zero_outbound_requests_even_with_every_module_configured_to_discover()
    {
        var recorder = new OutboundRecorder();
        await using var factory = Host(recorder, new Dictionary<string, string?>
        {
            ["AutoDiscovery:Enabled"] = "false",
            ["AutoDiscovery:StartupDelaySeconds"] = "0",
            // Everything else exactly as shipped: built-in feeds, every discovery provider, startup passes on.
            ["AutodeskPulse:SeedBuiltInSources"] = "true",
            ["AutodeskPulse:AutoDiscoverOnStartup"] = "true",
            ["AutodeskPulse:StackExchange:Enabled"] = "true",
            ["AutodeskPulse:GitHub:Enabled"] = "true",
            ["AutodeskPulse:BlogrollDiscovery:Enabled"] = "true",
            ["DeepRecipes:AutoDiscoverOnStartup"] = "true",
            ["DeepRecipes:LinkGraph:Enabled"] = "true",
            ["RfBench:AutoDiscoverOnStartup"] = "true",
        });

        (await factory.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();
        await Task.Delay(2000); // well past every 0-second startup delay

        Assert.Empty(recorder.Requests);
        Assert.Equal(0, recorder.DnsLookups);
        Assert.True(await factory.WithDbAsync(db => db.AutodeskFeedSources.AnyAsync())); // seeding is local; only fetching is off
    }

    [Fact]
    public async Task Reopening_after_being_closed_catches_up_stale_feeds_once_and_nothing_else()
    {
        const string feed = "https://feeds.example.com/revit.xml";
        var handler = new FakeFeedHandler().RespondXml(feed,
            AutodeskTestHost.Rss(("r1", "Revit 2026 API changes", "IUpdater notes", "Mon, 06 Jan 2025 10:00:00 GMT")));

        // Session 1: the source was last synced two days ago, then the app was closed.
        await using (var closed = Host(settings: new Dictionary<string, string?> { ["AutodeskPulse:EnableBackgroundSync"] = "false" }))
        {
            await closed.AddSourceAsync(feed, lastSynced: DateTimeOffset.UtcNow.AddDays(-2));
        }

        // Session 2: on startup the catch-up pass syncs it; recipes and RF stay silent.
        var recorder = new OutboundRecorder().Allow(feed);
        await using var reopened = Host(recorder, configure: services =>
            services.AddHttpClient(AutodeskFeedSyncService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler));
        (await reopened.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await reopened.WithDbAsync(db => db.AutodeskItems.CountAsync()) == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        Assert.Equal(1, await reopened.WithDbAsync(db => db.AutodeskItems.CountAsync()));
        Assert.Equal([feed], recorder.Requests);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/autodesk")]
    [InlineData("/recipes")]
    [InlineData("/recipes/0196f1a2-0000-7000-8000-000000000000")]
    [InlineData("/rf")]
    public async Task Spa_fallback_serves_index_html_for_client_routes(string path)
    {
        var webRoot = _temp.CreateWebRoot("<!doctype html><title>Pulse test shell</title>");
        await using var factory = Host(settings: new Dictionary<string, string?> { [WebHostDefaults.WebRootKey] = webRoot });

        var response = await factory.CreateClient().GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Pulse test shell", await response.Content.ReadAsStringAsync());
        // Revalidated on every load, so a rebuilt app is picked up without a hard refresh.
        Assert.True(response.Headers.CacheControl?.NoCache);
    }

    [Fact]
    public async Task Hashed_bundles_are_cached_as_immutable_and_other_files_are_left_alone()
    {
        var webRoot = _temp.CreateWebRoot("<!doctype html><title>Pulse test shell</title>");
        File.WriteAllText(Path.Combine(webRoot, "main-EHS7BQOH.js"), "export {};");
        File.WriteAllText(Path.Combine(webRoot, "3rdpartylicenses.txt"), "MIT");
        await using var factory = Host(settings: new Dictionary<string, string?> { [WebHostDefaults.WebRootKey] = webRoot });
        var client = factory.CreateClient();

        var bundle = await client.GetAsync("/main-EHS7BQOH.js");
        var licences = await client.GetAsync("/3rdpartylicenses.txt");

        Assert.Equal("public, max-age=31536000, immutable", bundle.Headers.CacheControl?.ToString());
        Assert.Null(licences.Headers.CacheControl);
    }

    [Fact]
    public async Task Spa_fallback_never_intercepts_api_or_health()
    {
        var webRoot = _temp.CreateWebRoot("<!doctype html><title>Pulse test shell</title>");
        await using var factory = Host(settings: new Dictionary<string, string?> { [WebHostDefaults.WebRootKey] = webRoot });
        var client = factory.CreateClient();

        var health = await client.GetAsync("/health");
        Assert.Equal("application/json", health.Content.Headers.ContentType?.MediaType);

        var known = await client.GetAsync("/api/rf/config");
        Assert.Equal("application/json", known.Content.Headers.ContentType?.MediaType);

        foreach (var path in new[] { "/api/does-not-exist", "/api/rf/nope", "/api/autodesk/items/not-a-guid/extra" })
        {
            var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.DoesNotContain("Pulse test shell", await response.Content.ReadAsStringAsync());
        }
    }
}

/// <summary>The temp directory really is removed, sidecars included.</summary>
public class TempPulseDirectoryTests
{
    [Fact]
    public async Task Dispose_deletes_the_database_and_its_wal_and_shm_sidecars()
    {
        var temp = new TempPulseDirectory();
        await using (var factory = new PulseApiFactory { ConnectionString = temp.ConnectionString })
        {
            (await factory.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();
            await using var holder = new SqliteConnection(temp.ConnectionString);
            await holder.OpenAsync();
            await using var write = holder.CreateCommand();
            write.CommandText = "PRAGMA journal_mode; CREATE TABLE IF NOT EXISTS t(x); INSERT INTO t VALUES (1);";
            await write.ExecuteNonQueryAsync();
            Assert.True(File.Exists(temp.DatabasePath + "-wal")); // WAL mode is live while a connection is open
        }

        temp.Dispose();

        Assert.All(temp.SqliteFiles, f => Assert.False(File.Exists(f), f));
        Assert.False(Directory.Exists(temp.Root));
    }
}
