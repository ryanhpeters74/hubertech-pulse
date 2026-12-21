using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Modules;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Hubertech.Pulse.Api.Modules.Recipes;
using Hubertech.Pulse.Api.Persistence;
using Hubertech.Pulse.Tests.Autodesk;
using Hubertech.Pulse.Tests.Discovery;
using Hubertech.Pulse.Tests.Recipes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace Hubertech.Pulse.Tests.Integration;

/// <summary>
/// A scripted internet for every named <see cref="HttpClient"/> at once: each route is matched on the full URL and
/// anything unscripted gets 404. Records every request so tests can see exactly what a cold start fetched.
/// </summary>
public sealed class FakeInternet : HttpMessageHandler
{
    private readonly List<(Func<Uri, bool> Match, Func<HttpRequestMessage, HttpResponseMessage> Respond)> _routes = [];
    private readonly ConcurrentQueue<string> _requests = new();

    public IReadOnlyList<string> Requests => _requests.ToList();

    public FakeInternet On(Func<Uri, bool> match, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        _routes.Add((match, respond));
        return this;
    }

    public FakeInternet On(string urlPrefix, string body, string mediaType) =>
        On(u => u.AbsoluteUri.StartsWith(urlPrefix, StringComparison.Ordinal),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) });

    /// <summary>Makes this handler the primary handler of every client the app creates.</summary>
    public void Install(IServiceCollection services) =>
        services.ConfigureAll<HttpClientFactoryOptions>(o => o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = this));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _requests.Enqueue($"{request.Method} {request.RequestUri!.AbsoluteUri}");
        foreach (var (match, respond) in _routes)
        {
            if (match(request.RequestUri!))
            {
                return Task.FromResult(respond(request));
            }
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
    }

    // One handler instance serves every client pipeline; the factory must not dispose it when a pipeline expires.
    protected override void Dispose(bool disposing)
    {
    }
}

/// <summary>
/// The desktop pattern end to end: the app is launched on a fresh file with automatic discovery on, and with no click
/// at all every module fills itself from (scripted) upstreams; and an older database file is upgraded in place.
/// </summary>
public sealed class StartupCatchUpTests : IDisposable
{
    private const string RssFeed = "https://feeds.example.com/revit-news.xml";
    private const string Repo = "https://github.com/acme/revit-addin-kit";
    private const string Kitchen = "https://good-kitchen.example.com";
    private const string Receiver = "http://rx.example.org:8073/";

    private readonly TempPulseDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static FakeInternet Upstreams()
    {
        var question = "{\"question_id\":901,\"title\":\"Revit API: collect rooms by level\",\"link\":\"https://stackoverflow.com/questions/901/q\","
            + "\"body\":\"<p>FilteredElementCollector in Revit 2026</p>\",\"score\":4,\"answer_count\":1,\"is_answered\":true,"
            + "\"creation_date\":" + DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds() + ",\"owner\":{\"display_name\":\"Dev\"}}";
        var stackExchange = "{\"items\":[" + question + "],\"has_more\":false,\"quota_max\":300,\"quota_remaining\":250}";
        var releases = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <id>tag:github.com,2008:{Repo}/releases</id>
              <title>Release notes from revit-addin-kit</title>
              <updated>{DateTimeOffset.UtcNow.AddDays(-1):yyyy-MM-ddTHH:mm:ssZ}</updated>
              <entry>
                <id>tag:github.com,2008:Repository/1/v1.2.0</id>
                <updated>{DateTimeOffset.UtcNow.AddDays(-1):yyyy-MM-ddTHH:mm:ssZ}</updated>
                <link rel="alternate" type="text/html" href="{Repo}/releases/tag/v1.2.0"/>
                <title>v1.2.0: Revit 2026 support</title>
                <content type="html">Adds Revit 2026 and the new ribbon API.</content>
              </entry>
            </feed>
            """;
        var registry = """
            [{"id":1,"name":"Borealis OpenWebRX","hostname":"rx.example.org","port":8073,"range_start_hz":0,"range_end_hz":30000000,
              "users":2,"max_users":8,"grid_locator":"IO91wm","software":"OpenWebRX"}]
            """;

        return new FakeInternet()
            .On(RssFeed, AutodeskTestHost.Rss(("n1", "Revit 2026.1 update released", "What changed for add-ins", null)), "application/rss+xml")
            .On(u => u.Host == "api.stackexchange.com", _ => DiscoveryHost.Json(stackExchange, gzip: true))
            .On("https://api.github.com/search/repositories",
                $$"""{"total_count":1,"items":[{"full_name":"acme/revit-addin-kit","html_url":"{{Repo}}","description":"Revit add-in toolkit","fork":false,"archived":false,"topics":["revit"]}]}""",
                "application/json")
            .On($"{Repo}/releases.atom", releases, "application/atom+xml")
            .On($"{RecipeDiscoveryHost.Api}/search", RecipeDiscoveryHost.ResultsJson($"{Kitchen}/recipes/soup/"), "application/json")
            .On($"{Kitchen}/recipes/soup/", RecipeTestHost.CleanRecipe("Quiet barley soup", RecipeDiscoveryHost.Soup), "text/html")
            .On("https://sdr-list.xyz/api/v1/receivers", registry, "application/json")
            .On("https://sdr-list.xyz/api/v1/stats", """{"total_receivers":1}""", "application/json")
            .On(u => u.AbsoluteUri == Receiver, _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><title>OpenWebRX</title></html>", Encoding.UTF8, "text/html"),
            });
    }

    private static Dictionary<string, string?> EverythingOn()
    {
        var settings = new Dictionary<string, string?>
        {
            ["AutoDiscovery:Enabled"] = "true",
            ["AutoDiscovery:StartupDelaySeconds"] = "0",
            ["AutodeskPulse:EnableBackgroundSync"] = "true",
            ["AutodeskPulse:StartupDelaySeconds"] = "0",
            ["AutodeskPulse:AutoDiscoverOnStartup"] = "true",
            ["AutodeskPulse:SeedFeeds:0:Name"] = "Revit news",
            ["AutodeskPulse:SeedFeeds:0:FeedUrl"] = RssFeed,
            ["AutodeskPulse:StackExchange:Enabled"] = "true",
            ["AutodeskPulse:StackExchange:Tags:0"] = "revit-api",
            ["AutodeskPulse:GitHub:Enabled"] = "true",
            ["AutodeskPulse:GitHub:SearchQueries:0"] = "revit api addin",
            ["DeepRecipes:AutoDiscoverOnStartup"] = "true",
            ["DeepRecipes:StartupDelaySeconds"] = "0",
            ["DeepRecipes:Discovery:ApiKey"] = "public",
            ["DeepRecipes:Discovery:StarterQueries:0"] = "soup recipe",
            ["RfBench:AutoDiscoverOnStartup"] = "true",
        };
        // Configuration arrays merge by index with appsettings.json: blank out the shipped entries beyond ours.
        for (var i = 1; i < 12; i++)
        {
            settings[$"AutodeskPulse:StackExchange:Tags:{i}"] = "";
            settings[$"AutodeskPulse:GitHub:SearchQueries:{i}"] = "";
            settings[$"DeepRecipes:Discovery:StarterQueries:{i}"] = "";
        }
        return settings;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for: {what}");
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task Cold_start_with_auto_discovery_fills_all_three_modules_without_a_click()
    {
        var internet = Upstreams();
        await using var factory = new PulseApiFactory
        {
            ConnectionString = _temp.ConnectionString,
            Settings = EverythingOn(),
            ConfigureServices = services =>
            {
                internet.Install(services);
                RecipeTestHost.FakeDns(services);
                services.AddSingleton(new HostRequestThrottle(TimeProvider.System, TimeSpan.Zero));
                services.AddSingleton<DiscoveryThrottle>(new RecordingThrottle());
            },
        };
        var client = factory.CreateClient();
        (await client.GetAsync("/health")).EnsureSuccessStatusCode(); // starts the host; nothing else is called

        Task<bool> Items(AutodeskOriginChannel channel) => factory.WithDbAsync(db =>
            db.AutodeskItems.AnyAsync(i => i.FeedSource!.OriginChannel == channel));
        await WaitUntilAsync(() => Items(AutodeskOriginChannel.RssAtom), "RSS items");
        await WaitUntilAsync(() => Items(AutodeskOriginChannel.StackExchangeApi), "Stack Overflow questions");
        await WaitUntilAsync(() => Items(AutodeskOriginChannel.GitHubReleasesAtom), "GitHub release items");
        await WaitUntilAsync(() => factory.WithDbAsync(db => db.RecipeDocuments.AnyAsync()), "an admitted recipe");
        await WaitUntilAsync(() => factory.WithDbAsync(db => db.RfLiveReceivers.AnyAsync(n => n.IsOnline)), "an online receiver");

        var titles = await factory.WithDbAsync(db => db.AutodeskItems.Select(i => i.Title).ToListAsync());
        Assert.Contains("Revit 2026.1 update released", titles);
        Assert.Contains("Revit API: collect rooms by level", titles);
        Assert.Contains(titles, t => t.Contains("v1.2.0", StringComparison.Ordinal));
        var github = await factory.WithDbAsync(db => db.AutodeskFeedSources.SingleAsync(s => s.FeedUrl == $"{Repo}/releases.atom"));
        Assert.Equal(SourceLifecycleState.Active, github.State);
        Assert.Equal("Quiet barley soup", (await factory.WithDbAsync(db => db.RecipeDocuments.SingleAsync())).Title);
        var receiver = await factory.WithDbAsync(db => db.RfLiveReceivers.SingleAsync());
        Assert.Equal(("Borealis OpenWebRX", Receiver), (receiver.Name, receiver.Url));

        // Every request went to a scripted upstream: Stack Exchange arrived gzip-compressed and was decoded above.
        Assert.Contains(internet.Requests, r => r.Contains("api.stackexchange.com/2.3/questions?tagged=revit-api", StringComparison.Ordinal));
        Assert.Contains(internet.Requests, r => r.EndsWith(" " + Receiver, StringComparison.Ordinal));
        Assert.DoesNotContain(internet.Requests, r => r.Contains("://localhost", StringComparison.Ordinal) || r.Contains("127.0.0.1", StringComparison.Ordinal));

        // The overview reflects it: every module reported activity, and the cards are no longer empty.
        var activity = await client.GetFromJsonAsync<JsonElement>(DiscoveryModule.ActivityRoute);
        Assert.True(activity.GetProperty("autoDiscoveryEnabled").GetBoolean());
        var reported = activity.GetProperty("modules").EnumerateArray().Select(m => m.GetProperty("moduleKey").GetString()).ToHashSet();
        Assert.Superset(new HashSet<string?> { "autodesk", "recipes", "rf" }, reported);
        Assert.Contains(activity.GetProperty("modules").EnumerateArray(), m => m.GetProperty("added").GetInt32() > 0);

        var summary = (await client.GetFromJsonAsync<DashboardSummaryDto>("/api/dashboard/summary"))!;
        Assert.Equal(3, summary.ModuleCount);
        Assert.All(summary.Modules, m => Assert.Equal(ModuleSummaryStatus.Ok, m.Status));
        var rf = summary.Modules.Single(m => m.ModuleKey == "rf");
        Assert.DoesNotContain("No receivers yet", rf.Headline, StringComparison.Ordinal);
    }

    /// <summary>The last migration before the discovery refactor: databases created by earlier builds stop here.</summary>
    private const string PreRefactorMigration = "20261221011841_AddRfBench";

    [Fact]
    public async Task A_pre_refactor_database_is_upgraded_in_place_and_keeps_snippets_recipes_bands_and_logs()
    {
        await using (var old = new PulseDbContext(new DbContextOptionsBuilder<PulseDbContext>().UseSqlite(_temp.ConnectionString).Options))
        {
            await old.GetService<IMigrator>().MigrateAsync(PreRefactorMigration);
            await old.Database.ExecuteSqlRawAsync("""
                INSERT INTO autodesk_snippets (Id, PulseItemId, Title, Language, Code, ProductsCsv, VersionsCsv, Notes, CreatedUtc, UpdatedUtc)
                VALUES ('0196F1A2-0000-7000-8000-000000000001', NULL, 'Saved wall collector', 'csharp', 'new FilteredElementCollector(doc)', 'Revit', '2025', 'mine', 1735689600000, 1735689600000);
                INSERT INTO recipe_seeds (Id, Name, Url, Kind, IsEnabled, MaxPagesPerCrawl, LastCrawledUtc, LastError)
                VALUES ('0196F1A2-0000-7000-8000-000000000002', 'Grandma', 'https://grandma.example.com/', 'SinglePage', 1, 25, NULL, NULL);
                INSERT INTO recipe_documents (Id, SeedId, CanonicalUrl, SourceDomain, Title, Author, PublishedUtc, CrawledUtc, PrepMinutes, CookMinutes,
                    TotalMinutes, YieldText, IngredientsJson, InstructionsJson, NotesText, HasStructuredJsonLd, PreambleWordCount, TextToHtmlRatio,
                    ScriptTagCount, ExternalLinkCount, TrackerHeuristicHits, AntiSeoScore, ScoreBreakdownJson, IsSaved)
                VALUES ('0196F1A2-0000-7000-8000-000000000003', '0196F1A2-0000-7000-8000-000000000002', 'https://grandma.example.com/stew',
                    'grandma.example.com', 'Saved stew', NULL, NULL, 1735689600000, 10, 60, 70, '4', '["1 onion"]', '["Simmer."]', NULL, 1, 20, 0.6,
                    1, 2, 0, 88.5, '{{}}', 1);
                INSERT INTO rf_band_allocations (Id, ModuleName, Label, StartHz, EndHz, Modulation, DipoleSuitability, Notes)
                VALUES ('0196F1A2-0000-7000-8000-000000000004', 'My Scanner', 'Custom airband', 118000000, 137000000, 'AM', 'Good', 'user added');
                INSERT INTO rf_log_entries (Id, CapturedUtc, ModuleName, FrequencyHz, Mode, Notes)
                VALUES ('0196F1A2-0000-7000-8000-000000000005', 1735689600000, 'Wideband CW Skimmer', 14025000, 'CW', 'kept log');
                INSERT INTO rf_station_bookmarks (Id, Name, Url, CreatedUtc)
                VALUES ('0196F1A2-0000-7000-8000-000000000006', 'Kept bookmark', 'https://websdr.example.net/', 1735689600000);
                """);
        }
        SqliteConnection.ClearAllPools();

        await using var factory = new PulseApiFactory { ConnectionString = _temp.ConnectionString };
        (await factory.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal("new FilteredElementCollector(doc)", (await db.AutodeskSnippets.SingleAsync()).Code);
        var recipe = await db.RecipeDocuments.SingleAsync();
        Assert.Equal(("Saved stew", true, 88.5), (recipe.Title, recipe.IsSaved, recipe.AntiSeoScore));
        Assert.Equal("Grandma", (await db.RecipeSeeds.SingleAsync()).Name);
        Assert.Equal("user added", (await db.RfBandAllocations.SingleAsync(b => b.Label == "Custom airband")).Notes);
        Assert.Equal(11, await db.RfBandAllocations.CountAsync()); // the user's band plus the ten seeded ones
        Assert.Equal("kept log", (await db.RfLogEntries.SingleAsync()).Notes);
        Assert.Equal("Kept bookmark", (await db.RfStationBookmarks.SingleAsync()).Name);
        Assert.Empty(await db.RfLiveReceivers.ToListAsync());

        // The upgraded rows are live in the API, not just present in the file.
        var client = factory.CreateClient();
        var search = (await client.GetFromJsonAsync<GlobalSearchResponseDto>("/api/search?q=saved"))!;
        Assert.Contains(search.Hits, h => h.ModuleKey == "recipes" && h.Title == "Saved stew");
    }
}
