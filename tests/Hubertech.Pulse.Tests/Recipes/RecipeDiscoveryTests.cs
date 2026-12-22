using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Hubertech.Pulse.Api.Modules.Recipes;
using Hubertech.Pulse.Tests.Autodesk;
using Hubertech.Pulse.Tests.Discovery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Tests.Recipes;

/// <summary>
/// Scripted Marginalia API, recipe sites and DNS for the discovery orchestrator. Every outbound client
/// (pages, robots.txt, resilient fetch) goes to the <see cref="FakeFeedHandler"/>: no live network, no real DNS.
/// </summary>
internal static class RecipeDiscoveryHost
{
    public const string Api = "https://api2.marginalia-search.com";
    public static readonly string[] Soup = ["1 onion", "2 carrots", "1 litre stock", "salt"];

    public static (PulseApiFactory Factory, RecordingThrottle Throttle) Create(
        FakeFeedHandler handler, IDictionary<string, string?>? extra = null, params string[] queries)
    {
        var settings = new Dictionary<string, string?>
        {
            ["DeepRecipes:Discovery:ApiKey"] = "test-key",
            ["DeepRecipes:LinkGraph:Enabled"] = "false",
        };
        // Config arrays merge by index with appsettings.json's eight starter queries: blank the rest.
        var list = queries.Length == 0 ? ["soup recipe"] : queries;
        for (var i = 0; i < 8; i++)
        {
            settings[$"DeepRecipes:Discovery:StarterQueries:{i}"] = i < list.Length ? list[i] : "";
        }
        foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        var throttle = new RecordingThrottle();
        var factory = RecipeTestHost.Create(handler, settings, services =>
        {
            RecipeTestHost.FakeDns(services);
            services.AddSingleton<DiscoveryThrottle>(throttle);
        });
        return (factory, throttle);
    }

    public static string SearchUrl(string query, int page, int count = 20) =>
        $"{Api}/search?query={Uri.EscapeDataString(query)}&count={count}&timeout=150&dc=2&page={page}";

    public static string ResultsJson(params string[] urls) =>
        "{\"query\":\"q\",\"results\":["
        + string.Join(",", urls.Select(u => "{\"url\":\"" + u + "\",\"title\":\"T\",\"description\":\"D\"}"))
        + "]}";

    public static FakeFeedHandler RespondJson(this FakeFeedHandler handler, string url, string json) => handler.Respond(url, _ =>
        new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });

    public static FakeFeedHandler RespondStatus(this FakeFeedHandler handler, string url, HttpStatusCode status) =>
        handler.Respond(url, _ => new HttpResponseMessage(status));

    public static FakeFeedHandler DisallowAll(this FakeFeedHandler handler, string origin) => handler.Respond($"{origin}/robots.txt", _ =>
        new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("User-agent: *\nDisallow: /\n") });

    /// <summary>A home page that advertises <paramref name="feedPath"/> as its RSS feed.</summary>
    public static string HomeWithFeed(string feedPath) =>
        "<!doctype html><html><head><title>Home</title><link rel=\"alternate\" type=\"application/rss+xml\" href=\""
        + feedPath + "\"></head><body><p>Welcome.</p></body></html>";

    public static string Rss(params string[] links) =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?><rss version=\"2.0\"><channel><title>Feed</title>"
        + string.Concat(links.Select((l, i) => $"<item><title>Item {i}</title><link>{l}</link><guid>{l}</guid></item>"))
        + "</channel></rss>";

    /// <summary>A clean recipe page that also links out to <paramref name="links"/>.</summary>
    public static string CleanWithLinks(string name, params string[] links) =>
        RecipeTestHost.CleanRecipe(name, Soup).Replace(
            "</body>",
            "<p>Friends: " + string.Concat(links.Select(l => $"<a href=\"{l}\">a friend</a> ")) + "</p></body>");

    public static RecipeDiscoveryOrchestrator Orchestrator(this PulseApiFactory factory) =>
        factory.Services.GetRequiredService<RecipeDiscoveryOrchestrator>();

    public static async Task<RecipeDiscoveryRunResult> RunAsync(
        this PulseApiFactory factory, RecipeRunMode mode = RecipeRunMode.Scheduled, RecipeDiscoverRequest? request = null)
    {
        Assert.True(factory.Orchestrator().TryStart(request, mode, out var completion));
        return await completion.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public static Task<List<RecipeSeed>> SeedsAsync(this PulseApiFactory factory) =>
        factory.WithDbAsync(db => db.RecipeSeeds.AsNoTracking().OrderBy(s => s.Name).ToListAsync());

    public static Task<List<DiscoveryQueryState>> QueriesAsync(this PulseApiFactory factory) =>
        factory.WithDbAsync(db => db.RecipeDiscoveryQueries.AsNoTracking().ToListAsync());
}

public class MarginaliaClientTests
{
    [Fact]
    public async Task Search_sends_the_api_key_header_and_every_query_parameter()
    {
        var url = RecipeDiscoveryHost.SearchUrl("cast iron cornbread", page: 3, count: 7);
        var handler = new FakeFeedHandler().RespondJson(url, RecipeDiscoveryHost.ResultsJson("https://a.example.com/r/"));
        var (factory, _) = RecipeDiscoveryHost.Create(handler);
        await using var _f = factory;

        var outcome = await factory.Services.GetRequiredService<MarginaliaDiscoveryService>()
            .SearchAsync("cast iron cornbread", page: 3, count: 7, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(
            "https://api2.marginalia-search.com/search?query=cast%20iron%20cornbread&count=7&timeout=150&dc=2&page=3",
            request.RequestUri!.AbsoluteUri);
        Assert.Equal("test-key", Assert.Single(request.Headers.GetValues("API-Key")));
        Assert.Contains("application/json", request.Headers.Accept.ToString());
        Assert.Equal("https://a.example.com/r/", Assert.Single(outcome.Results).Url);
    }

    [Fact]
    public void Parsing_is_defensive_about_shape_types_schemes_and_duplicates()
    {
        var json = """
            {"results":[
              {"url":"https://a.example.com/one#comments","title":"One","description":"First"},
              {"url":"https://a.example.com/one","title":"Duplicate"},
              {"url":"javascript:alert(1)","title":"Script"},
              {"url":"/relative/path","title":"Relative"},
              {"url":42,"title":"Numeric url"},
              {"title":"Missing url"},
              "not an object",
              {"url":"http://b.example.com/two","title":7,"description":null}
            ]}
            """;

        var results = MarginaliaDiscoveryService.Parse(Encoding.UTF8.GetBytes(json));

        Assert.Equal(["https://a.example.com/one", "http://b.example.com/two"], results.Select(r => r.Url));
        Assert.Equal(("One", "First"), (results[0].Title, results[0].Description));
        Assert.Equal(("http://b.example.com/two", (string?)null), (results[1].Title, results[1].Description));

        Assert.Empty(MarginaliaDiscoveryService.Parse(Encoding.UTF8.GetBytes("{\"results\":{}}")));
        Assert.Empty(MarginaliaDiscoveryService.Parse(Encoding.UTF8.GetBytes("[1,2,3]")));
        Assert.Empty(MarginaliaDiscoveryService.Parse(Encoding.UTF8.GetBytes("<html>busy</html>")));
        Assert.Empty(MarginaliaDiscoveryService.Parse([]));
    }

    [Theory]
    [InlineData("http://api2.marginalia-search.com")]
    [InlineData("https://api.marginalia.nu")]
    [InlineData("https://api.marginalia-search.com")]
    [InlineData("not a url")]
    public void Base_url_must_be_https_and_never_a_deprecated_host(string configured)
    {
        var options = new DeepRecipesOptions { Discovery = { BaseUrl = configured } };
        options.Normalize();
        Assert.Equal(MarginaliaDiscoveryOptions.DefaultBaseUrl, options.Discovery.BaseUrl);
    }

    [Fact]
    public void Numeric_settings_are_clamped_and_blank_queries_dropped()
    {
        var options = new DeepRecipesOptions
        {
            Discovery = { DefaultCount = 500, TimeoutMs = 5, MaxPerDomain = 0, ApiKey = "  ", StarterQueries = ["a", "", "A", " b "] },
        };
        options.Normalize();
        var d = options.Discovery;
        Assert.Equal((100, 50, 1, "public", true), (d.DefaultCount, d.TimeoutMs, d.MaxPerDomain, d.ApiKey, d.UsesPublicKey));
        Assert.Equal(["a", "b"], d.StarterQueries);

        var high = new DeepRecipesOptions { Discovery = { TimeoutMs = 9000, MaxPerDomain = 1000, DefaultCount = 0 } };
        high.Normalize();
        Assert.Equal((1, 250, 100), (high.Discovery.DefaultCount, high.Discovery.TimeoutMs, high.Discovery.MaxPerDomain));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_rate_limit_status_retries_three_times_500ms_1s_2s_and_records_the_status_and_body(HttpStatusCode status)
    {
        var url = RecipeDiscoveryHost.SearchUrl("soup recipe", 1);
        var handler = new FakeFeedHandler().Respond(url, _ => new HttpResponseMessage(status)
        {
            Content = new StringContent("QPM Limit Exceeded\n\n  for key public " + new string('x', 400), Encoding.UTF8, "text/plain"),
        });
        var (factory, throttle) = RecipeDiscoveryHost.Create(handler, extra: new Dictionary<string, string?> { ["DeepRecipes:Discovery:ApiKey"] = "public" });
        await using var _f = factory;
        var marginalia = factory.Services.GetRequiredService<MarginaliaDiscoveryService>();

        var outcome = await marginalia.SearchAsync("soup recipe", 1, null, CancellationToken.None);

        Assert.Equal((false, true, (int)status, 4), (outcome.Succeeded, outcome.RateLimited, outcome.StatusCode, outcome.Attempts));
        Assert.Equal(4, handler.RequestedUrls.Count(u => u == url));
        Assert.Equal([TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], throttle.Delays);
        Assert.NotNull(marginalia.RateLimitedSinceUtc);
        // The exact status and the start of the body, whitespace collapsed and truncated.
        Assert.StartsWith($"Marginalia rate limited after 4 attempts: HTTP {(int)status}: QPM Limit Exceeded for key public xxx", outcome.Error);
        Assert.EndsWith("…", outcome.Error);
        Assert.True(outcome.Error!.Length < 300);
        // The how-to-fix text stays on the service (shown by the UI banner).
        Assert.Contains("DeepRecipes__Discovery__ApiKey", marginalia.RateLimitMessage);
        Assert.Contains("contact@marginalia-search.com", marginalia.RateLimitMessage);
    }

    [Fact]
    public async Task A_503_that_clears_on_retry_is_a_normal_success()
    {
        var url = RecipeDiscoveryHost.SearchUrl("soup recipe", 1);
        var calls = 0;
        var handler = new FakeFeedHandler().Respond(url, _ => ++calls == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RecipeDiscoveryHost.ResultsJson(), Encoding.UTF8, "application/json") });
        var (factory, throttle) = RecipeDiscoveryHost.Create(handler);
        await using var _f = factory;

        var outcome = await factory.Services.GetRequiredService<MarginaliaDiscoveryService>().SearchAsync("soup recipe", 1, null, CancellationToken.None);

        Assert.Equal((true, false, 2), (outcome.Succeeded, outcome.RateLimited, outcome.Attempts));
        Assert.Equal([TimeSpan.FromMilliseconds(500)], throttle.Delays);
    }
}

public class RecipeDiscoveryRunTests
{
    private const string Good = "https://good-kitchen.example.com";
    private const string Fat = "https://fat-kitchen.example.com";

    [Fact]
    public async Task Rate_limited_search_keeps_the_query_page_and_the_source_refresh_still_runs()
    {
        var feed = "https://feeds.example.com/kitchen.xml";
        var handler = new FakeFeedHandler()
            .RespondStatus(RecipeDiscoveryHost.SearchUrl("soup recipe", 1), HttpStatusCode.ServiceUnavailable)
            .RespondXml(feed, RecipeDiscoveryHost.Rss());
        var (factory, _) = RecipeDiscoveryHost.Create(handler, extra: new Dictionary<string, string?> { ["DeepRecipes:Discovery:ApiKey"] = "public" });
        await using var _f = factory;
        await factory.AddSeedAsync(feed, RecipeSeedKinds.RssAtom);

        var result = await factory.RunAsync();

        Assert.True(result.RateLimited);
        Assert.False(result.Cancelled);
        Assert.Null(result.Error);
        Assert.Equal(1, result.SourcesRefreshed);
        Assert.Contains(feed, handler.RequestedUrls);

        var query = Assert.Single(await factory.QueriesAsync());
        Assert.Equal((0, (DateTimeOffset?)null), (query.LastPageFetched, query.LastRunUtc));
        Assert.Equal("Marginalia rate limited after 4 attempts: HTTP 503", query.LastError);
        Assert.Null(result.Fallback);

        var status = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/recipes/discovery-status");
        Assert.True(status.GetProperty("rateLimited").GetBoolean());
        Assert.Equal("Marginalia rate limited after 4 attempts: HTTP 503", status.GetProperty("lastError").GetString());
        Assert.Contains("contact@marginalia-search.com", status.GetProperty("rateLimitMessage").GetString());
        Assert.Equal("soup recipe", status.GetProperty("nextQuery").GetString());
        Assert.Equal(1, status.GetProperty("nextQueryPage").GetInt32());
    }

    [Fact]
    public async Task Query_rotation_advances_only_after_a_successful_search()
    {
        var first = RecipeDiscoveryHost.SearchUrl("bread recipe", 1);
        var available = false;
        var handler = new FakeFeedHandler()
            .Respond(first, _ => available
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RecipeDiscoveryHost.ResultsJson(), Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
            .RespondJson(RecipeDiscoveryHost.SearchUrl("soup recipe", 1), RecipeDiscoveryHost.ResultsJson());
        var (factory, _) = RecipeDiscoveryHost.Create(handler, null, "bread recipe", "soup recipe");
        await using var _f = factory;

        // Rate limited: the same query and page stay first in line.
        Assert.Equal(("bread recipe", 1, true), Pick(await factory.RunAsync(RecipeRunMode.Manual)));
        Assert.Equal(("bread recipe", 1, true), Pick(await factory.RunAsync(RecipeRunMode.Manual)));

        available = true;
        Assert.Equal(("bread recipe", 1, false), Pick(await factory.RunAsync(RecipeRunMode.Manual)));
        // Success moved it to the back; the never-run query goes next.
        Assert.Equal(("soup recipe", 1, false), Pick(await factory.RunAsync(RecipeRunMode.Manual)));

        var bread = (await factory.QueriesAsync()).Single(q => q.QueryText == "bread recipe");
        Assert.Equal((1, (string?)null), (bread.LastPageFetched, bread.LastError));
        Assert.NotNull(bread.LastRunUtc);

        static (string?, int, bool) Pick(RecipeDiscoveryRunResult r) => (r.Query, r.Page, r.RateLimited);
    }

    [Fact]
    public async Task Clean_pages_are_admitted_their_site_becomes_an_active_feed_source_and_bloated_pages_are_not()
    {
        var handler = new FakeFeedHandler()
            .RespondJson(RecipeDiscoveryHost.SearchUrl("soup recipe", 1), RecipeDiscoveryHost.ResultsJson(
                $"{Good}/recipes/soup/", $"{Fat}/recipes/soup/", $"{Good}/about/", "https://inside.private.test/recipe/"))
            .RespondHtml($"{Good}/recipes/soup/", RecipeTestHost.CleanRecipe("Quiet soup", RecipeDiscoveryHost.Soup))
            .RespondHtml($"{Good}/about/", "<html><body><p>About us.</p></body></html>")
            .RespondHtml($"{Good}/", RecipeDiscoveryHost.HomeWithFeed("/feed.xml"))
            .RespondHtml($"{Fat}/recipes/soup/", RecipeTestHost.BloatedRecipe("Loud soup", RecipeDiscoveryHost.Soup));
        var (factory, _) = RecipeDiscoveryHost.Create(handler);
        await using var _f = factory;

        var result = await factory.RunAsync(RecipeRunMode.Manual);

        Assert.Equal((1, 1, 1, 3), (result.RecipesAdmitted, result.SourcesAdded, result.SourcesPromoted, result.PagesInspected));
        var document = await factory.WithDbAsync(db => db.RecipeDocuments.SingleAsync());
        Assert.Equal(("Quiet soup", "good-kitchen.example.com"), (document.Title, document.SourceDomain));
        Assert.True(document.AntiSeoScore >= 45);

        var seed = Assert.Single(await factory.SeedsAsync());
        Assert.Equal(
            (SourceLifecycleState.Active, DiscoveryChannel.Marginalia, RecipeSeedKinds.RssAtom, $"{Good}/feed.xml", "good-kitchen.example.com", 1),
            (seed.State, seed.DiscoveredVia, seed.Kind, seed.Url, seed.DomainHost, seed.RecipesYielded));
        Assert.Equal(document.SeedId, seed.Id);
        Assert.True(seed.AvgAntiSeoScore >= 45);
        // The private host never got past SafeUrlValidator; the feed was probed once via the home page.
        Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("private.test"));
        Assert.Equal(1, handler.RequestedUrls.Count(u => u == $"{Good}/"));
        Assert.Equal(1, (await factory.QueriesAsync()).Single().RecipesFound);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_rate_limited_search_falls_back_to_Wiby_admits_its_hits_and_still_does_not_advance_the_page(HttpStatusCode status)
    {
        var wiby = "https://wiby.me/json/?q=soup%20recipe&p=1";
        var handler = new FakeFeedHandler()
            .RespondStatus(RecipeDiscoveryHost.SearchUrl("soup recipe", 1), status)
            .RespondJson(wiby, $$"""[{"URL":"{{Good}}/recipes/soup/","Title":"Quiet soup","Snippet":"onion carrots"},{"URL":"{{Fat}}/recipes/soup/","Title":"Loud soup","Snippet":""}]""")
            .RespondHtml($"{Good}/recipes/soup/", RecipeTestHost.CleanRecipe("Quiet soup", RecipeDiscoveryHost.Soup))
            .RespondHtml($"{Good}/", RecipeDiscoveryHost.HomeWithFeed("/feed.xml"))
            .RespondHtml($"{Fat}/recipes/soup/", RecipeTestHost.BloatedRecipe("Loud soup", RecipeDiscoveryHost.Soup));
        var (factory, _) = RecipeDiscoveryHost.Create(handler, extra: new Dictionary<string, string?> { ["DeepRecipes:Discovery:WibyFallbackEnabled"] = "true" });
        await using var _f = factory;

        var result = await factory.RunAsync(RecipeRunMode.Manual);

        Assert.True(result.RateLimited);
        Assert.Equal(("Wiby", 2, 2), (result.Fallback, result.FallbackResults, result.CandidatesFound));
        Assert.Equal((1, 2, 1, 0, 0), (result.RecipesAdmitted, result.PagesInspected, result.RejectedLowScore, result.RejectedNoRecipe, result.RejectedByRobots));
        Assert.Equal(1, handler.RequestedUrls.Count(u => u == wiby));
        Assert.Equal("good-kitchen.example.com", (await factory.WithDbAsync(db => db.RecipeDocuments.SingleAsync())).SourceDomain);

        var query = Assert.Single(await factory.QueriesAsync());
        Assert.Equal((0, (DateTimeOffset?)null), (query.LastPageFetched, query.LastRunUtc));
        Assert.StartsWith($"Marginalia rate limited after 4 attempts: HTTP {(int)status}", query.LastError);
    }

    [Fact]
    public async Task Zero_Marginalia_results_try_Wiby_and_a_run_that_admits_nothing_reports_why()
    {
        var wiby = "https://wiby.me/json/?q=soup%20recipe&p=1";
        var handler = new FakeFeedHandler()
            .RespondJson(RecipeDiscoveryHost.SearchUrl("soup recipe", 1), RecipeDiscoveryHost.ResultsJson())
            .RespondJson(wiby, $$"""[{"URL":"{{Good}}/about/","Title":"About"},{"URL":"https://shy.example.org/soup/","Title":"Shy"},{"URL":"not a url"}]""")
            .RespondHtml($"{Good}/about/", "<html><body><p>About us.</p></body></html>")
            .DisallowAll("https://shy.example.org");
        var (factory, _) = RecipeDiscoveryHost.Create(handler, extra: new Dictionary<string, string?> { ["DeepRecipes:Discovery:WibyFallbackEnabled"] = "true" });
        await using var _f = factory;

        var result = await factory.RunAsync(RecipeRunMode.Manual);

        Assert.False(result.RateLimited);
        Assert.Null(result.SearchError);
        Assert.Equal(("Wiby", 2, 2), (result.Fallback, result.FallbackResults, result.CandidatesFound));
        Assert.Equal((0, 1, 1, 1), (result.RecipesAdmitted, result.PagesInspected, result.RejectedNoRecipe, result.RejectedByRobots));
        Assert.DoesNotContain("https://shy.example.org/soup/", handler.RequestedUrls);

        var status = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/recipes/discovery-status");
        var last = status.GetProperty("lastResult");
        Assert.Equal((2, 1, 1, 0), (last.GetProperty("candidatesFound").GetInt32(), last.GetProperty("rejectedByRobots").GetInt32(),
            last.GetProperty("rejectedNoRecipe").GetInt32(), last.GetProperty("rejectedLowScore").GetInt32()));
        Assert.True(status.GetProperty("wibyFallbackEnabled").GetBoolean());
    }

    [Fact]
    public async Task Wiby_is_not_asked_when_Marginalia_answers_or_when_the_fallback_is_off()
    {
        var handler = new FakeFeedHandler()
            .RespondJson(RecipeDiscoveryHost.SearchUrl("soup recipe", 1), RecipeDiscoveryHost.ResultsJson($"{Good}/about/"))
            .RespondHtml($"{Good}/about/", "<html><body><p>About us.</p></body></html>");
        var (factory, _) = RecipeDiscoveryHost.Create(handler, extra: new Dictionary<string, string?> { ["DeepRecipes:Discovery:WibyFallbackEnabled"] = "true" });
        await using var _f = factory;

        var result = await factory.RunAsync(RecipeRunMode.Manual);

        Assert.Null(result.Fallback);
        Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("wiby.me"));

        var offHandler = new FakeFeedHandler().RespondStatus(RecipeDiscoveryHost.SearchUrl("soup recipe", 1), HttpStatusCode.TooManyRequests);
        var (off, _) = RecipeDiscoveryHost.Create(offHandler);
        await using var _o = off;
        Assert.Null((await off.RunAsync(RecipeRunMode.Manual)).Fallback);
        Assert.DoesNotContain(offHandler.RequestedUrls, u => u.Contains("wiby.me"));
    }

    [Fact]
    public async Task Robots_disallowed_results_are_never_fetched()
    {
        var handler = new FakeFeedHandler()
            .RespondJson(RecipeDiscoveryHost.SearchUrl("soup recipe", 1), RecipeDiscoveryHost.ResultsJson($"{Good}/recipes/soup/"))
            .DisallowAll(Good)
            .RespondHtml($"{Good}/recipes/soup/", RecipeTestHost.CleanRecipe("Quiet soup", RecipeDiscoveryHost.Soup));
        var (factory, _) = RecipeDiscoveryHost.Create(handler);
        await using var _f = factory;

        var result = await factory.RunAsync(RecipeRunMode.Manual);

        Assert.Equal((0, 0), (result.RecipesAdmitted, result.PagesInspected));
        Assert.DoesNotContain($"{Good}/recipes/soup/", handler.RequestedUrls);
        Assert.Empty(await factory.SeedsAsync());
    }

    [Fact]
    public async Task Link_graph_honours_the_validator_robots_skip_lists_and_the_per_run_cap_then_probes_next_cycle()
    {
        string[] outbound =
        [
            "https://twitter.com/someone",
            "https://inside.private.test/recipes/",
            "https://shy-cook.example.org/recipes/",
            "https://first-friend.example.net/stew/",
            "https://first-friend.example.net/other/",
            "https://second-friend.example.net/bread/",
            "https://third-friend.example.net/pie/",
        ];
        var handler = new FakeFeedHandler()
            .RespondJson(RecipeDiscoveryHost.SearchUrl("soup recipe", 1), RecipeDiscoveryHost.ResultsJson($"{Good}/recipes/soup/"))
            .RespondJson(RecipeDiscoveryHost.SearchUrl("soup recipe", 2), RecipeDiscoveryHost.ResultsJson())
            .RespondHtml($"{Good}/recipes/soup/", RecipeDiscoveryHost.CleanWithLinks("Quiet soup", outbound))
            .DisallowAll("https://shy-cook.example.org")
            .RespondHtml("https://first-friend.example.net/stew/", RecipeTestHost.CleanRecipe("Friendly stew", RecipeDiscoveryHost.Soup))
            .RespondHtml("https://second-friend.example.net/bread/", "<html><body><p>Not a recipe.</p></body></html>");
        var (factory, _) = RecipeDiscoveryHost.Create(handler, new Dictionary<string, string?>
        {
            ["DeepRecipes:LinkGraph:Enabled"] = "true",
            ["DeepRecipes:LinkGraph:MaxNewDomainsPerRun"] = "2",
            ["DeepRecipes:CrawlIntervalHours"] = "0",
        });
        await using var _f = factory;

        var first = await factory.RunAsync();

        Assert.Equal(2, first.LinkCandidates);
        var candidates = (await factory.SeedsAsync()).Where(s => s.DiscoveredVia == DiscoveryChannel.LinkCrawl).ToList();
        Assert.Equal(["first-friend.example.net", "second-friend.example.net"], candidates.Select(c => c.DomainHost).Order());
        Assert.All(candidates, c => Assert.Equal((SourceLifecycleState.Candidate, RecipeSeedKinds.SinglePage), (c.State, c.Kind)));
        Assert.Equal("https://first-friend.example.net/stew/", candidates.Single(c => c.Name == "first-friend.example.net").Url);
        // Queued only: candidates are not fetched in the run that found them (robots.txt aside).
        Assert.DoesNotContain("https://first-friend.example.net/stew/", handler.RequestedUrls);
        Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("private.test") || u.Contains("twitter.com") || u.Contains("third-friend"));
        Assert.DoesNotContain("https://shy-cook.example.org/recipes/", handler.RequestedUrls);

        // Next cycle: each candidate is probed (feed autodiscovery, then the page itself).
        var second = await factory.RunAsync();

        Assert.Equal((2, 1), (second.CandidatesProbed, second.SourcesPromoted));
        var seeds = await factory.SeedsAsync();
        Assert.Equal(SourceLifecycleState.Active, seeds.Single(s => s.DomainHost == "first-friend.example.net").State);
        Assert.Equal(SourceLifecycleState.Retired, seeds.Single(s => s.DomainHost == "second-friend.example.net").State);
        Assert.Contains(await factory.WithDbAsync(db => db.RecipeDocuments.Select(d => d.Title).ToListAsync()), t => t == "Friendly stew");
    }

    [Fact]
    public async Task Cancelling_mid_run_keeps_every_saved_recipe_with_final_scores()
    {
        var pages = Enumerable.Range(1, 4).Select(i => $"https://site{i}.example.com/soup/").ToArray();
        var handler = new FakeFeedHandler()
            .RespondJson(RecipeDiscoveryHost.SearchUrl("soup recipe", 1), RecipeDiscoveryHost.ResultsJson(pages));
        PulseApiFactory? factoryRef = null;
        foreach (var (page, i) in pages.Select((p, i) => (p, i)))
        {
            handler.Respond(page, _ =>
            {
                if (i == 2) Assert.True(factoryRef!.Orchestrator().Cancel());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(RecipeTestHost.CleanRecipe($"Soup {i + 1}", RecipeDiscoveryHost.Soup), Encoding.UTF8, "text/html"),
                };
            });
        }
        var (factory, _) = RecipeDiscoveryHost.Create(handler);
        await using var _f = factory;
        factoryRef = factory;

        var result = await factory.RunAsync(RecipeRunMode.Manual);

        Assert.True(result.Cancelled);
        Assert.DoesNotContain(pages[3], handler.RequestedUrls);
        var documents = await factory.WithDbAsync(db => db.RecipeDocuments.OrderBy(d => d.Title).ToListAsync());
        Assert.True(documents.Count >= 2);
        Assert.Equal(["Soup 1", "Soup 2"], documents.Take(2).Select(d => d.Title));
        Assert.All(documents, d =>
        {
            Assert.InRange(d.AntiSeoScore, 1, 100);
            Assert.Contains("\"key\":\"obscurity\"", d.ScoreBreakdownJson);
        });
        Assert.All(await factory.SeedsAsync(), s => Assert.Equal((SourceLifecycleState.Active, 1), (s.State, s.RecipesYielded)));
        Assert.Equal(documents.Count, (await factory.QueriesAsync()).Single().RecipesFound);
        Assert.NotNull(await factory.Orchestrator().GetLastRunAsync(CancellationToken.None));
        Assert.False(factory.Orchestrator().IsRunning);
    }
}

public class RecipeSourceHealthTests
{
    private const string Site = RecipeTestHost.Site;

    [Theory]
    [InlineData(30, 0, "average anti-SEO score")]
    [InlineData(80, 4, "tracker-heavy")]
    [InlineData(50, 1, null)]
    [InlineData(36, 2.9, null)]
    public void Quarantine_rules_use_the_admission_bar_minus_ten_and_tracker_spikes(double average, double trackers, string? expected)
    {
        var reason = RecipeSourceHealth.QuarantineReason(new RecipeSourceStats(3, average, average, trackers), minAdmit: 45);
        if (expected is null) Assert.Null(reason);
        else Assert.Contains(expected, reason);
        Assert.Null(RecipeSourceHealth.QuarantineReason(null, 45));
    }

    [Fact]
    public async Task Bloated_sites_are_quarantined_and_hidden_but_pinned_sites_and_saved_recipes_stay()
    {
        var handler = new FakeFeedHandler()
            .RespondHtml($"{Site}/bloated/", RecipeTestHost.BloatedRecipe("Loud stew", RecipeDiscoveryHost.Soup))
            .RespondHtml("https://pinned.example.com/bloated/", RecipeTestHost.BloatedRecipe("Pinned stew", RecipeDiscoveryHost.Soup))
            .RespondHtml("https://clean.example.com/soup/", RecipeTestHost.CleanRecipe("Clean soup", RecipeDiscoveryHost.Soup));
        var (factory, _) = RecipeDiscoveryHost.Create(handler);
        await using var _f = factory;
        var bloated = await factory.AddSeedAsync($"{Site}/bloated/", RecipeSeedKinds.SinglePage, name: "Bloated");
        var pinned = await factory.AddSeedAsync("https://pinned.example.com/bloated/", RecipeSeedKinds.SinglePage, name: "Pinned");
        var clean = await factory.AddSeedAsync("https://clean.example.com/soup/", RecipeSeedKinds.SinglePage, name: "Clean");
        foreach (var id in new[] { bloated, pinned, clean }) await factory.CrawlAsync(id);
        var client = factory.CreateClient();
        (await client.PatchAsJsonAsync($"/api/recipes/seeds/{pinned}", new { userPinned = true })).EnsureSuccessStatusCode();

        Assert.Equal(1, await factory.Orchestrator().ApplyHealthAsync(CancellationToken.None));

        var seeds = (await factory.SeedsAsync()).ToDictionary(s => s.Id);
        Assert.Equal(SourceLifecycleState.Quarantined, seeds[bloated].State);
        Assert.Contains("Quarantined", seeds[bloated].LastError);
        Assert.Equal((SourceLifecycleState.Active, true), (seeds[pinned].State, seeds[pinned].UserPinned));
        Assert.Equal(SourceLifecycleState.Active, seeds[clean].State);
        Assert.Equal(1, seeds[bloated].RecipesYielded);
        Assert.True(seeds[bloated].AvgAntiSeoScore < seeds[clean].AvgAntiSeoScore);

        var titles = await Titles(client);
        Assert.Equal(["Clean soup", "Pinned stew"], titles.Order());

        // A saved recipe from a quarantined site stays visible; reinstating the site shows the rest again.
        var loud = await factory.WithDbAsync(db => db.RecipeDocuments.SingleAsync(d => d.Title == "Loud stew"));
        (await client.PatchAsJsonAsync($"/api/recipes/{loud.Id}", new { isSaved = true })).EnsureSuccessStatusCode();
        Assert.Contains("Loud stew", await Titles(client));
        (await client.PatchAsJsonAsync($"/api/recipes/{loud.Id}", new { isSaved = false })).EnsureSuccessStatusCode();
        (await client.PatchAsJsonAsync($"/api/recipes/seeds/{bloated}", new { state = "Active" })).EnsureSuccessStatusCode();
        Assert.Contains("Loud stew", await Titles(client));

        static async Task<List<string>> Titles(HttpClient client) =>
            (await client.GetFromJsonAsync<JsonElement>("/api/recipes")).GetProperty("items").EnumerateArray()
                .Select(i => i.GetProperty("title").GetString()!).ToList();
    }

    [Fact]
    public async Task Refresh_heals_a_permanently_moved_feed_and_recovers_a_deleted_one_from_the_home_page()
    {
        var moved = "https://moved.example.com/old-feed.xml";
        var gone = "https://gone.example.com/rss.xml";
        var handler = new FakeFeedHandler()
            .Respond(moved, _ => new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri("https://moved.example.com/feed/") } })
            .RespondXml("https://moved.example.com/feed/", RecipeDiscoveryHost.Rss())
            .RespondStatus(gone, HttpStatusCode.Gone)
            .RespondHtml("https://gone.example.com/", RecipeDiscoveryHost.HomeWithFeed("/feed.atom"))
            .RespondXml("https://gone.example.com/feed.atom", RecipeDiscoveryHost.Rss());
        var (factory, _) = RecipeDiscoveryHost.Create(handler);
        await using var _f = factory;
        var movedId = await factory.AddSeedAsync(moved, RecipeSeedKinds.RssAtom, name: "Moved");
        var goneId = await factory.AddSeedAsync(gone, RecipeSeedKinds.RssAtom, name: "Gone");

        var result = await factory.RunAsync(RecipeRunMode.RefreshOnly);

        Assert.Equal((2, 2), (result.Healed, result.SourcesRefreshed));
        var seeds = (await factory.SeedsAsync()).ToDictionary(s => s.Id);
        Assert.Equal("https://moved.example.com/feed/", seeds[movedId].Url);
        Assert.Equal("https://gone.example.com/feed.atom", seeds[goneId].Url);
        Assert.All(seeds.Values, s => Assert.Equal((SourceLifecycleState.Active, 0), (s.State, s.ConsecutiveFailures)));
    }

    [Fact]
    public async Task Unreadable_feeds_back_off_and_pinned_ones_are_never_quarantined()
    {
        var feed = "https://broken.example.com/feed.xml";
        var handler = new FakeFeedHandler().RespondStatus(feed, HttpStatusCode.InternalServerError);
        var (factory, _) = RecipeDiscoveryHost.Create(handler);
        await using var _f = factory;
        var id = await factory.AddSeedAsync(feed, RecipeSeedKinds.RssAtom, name: "Broken");

        await factory.RunAsync(RecipeRunMode.RefreshOnly);

        var seed = Assert.Single(await factory.SeedsAsync());
        Assert.Equal((1, 500, SourceLifecycleState.Active), (seed.ConsecutiveFailures, seed.LastHttpStatus, seed.State));
        Assert.NotNull(seed.NextRetryUtc);

        // Eight failures in a row would quarantine an unpinned feed; a pinned one stops at Stale.
        await factory.WithDbAsync(async db =>
        {
            var s = await db.RecipeSeeds.SingleAsync();
            s.UserPinned = true;
            for (var i = 0; i < 10; i++) BackoffPolicy.RecordFailure(s, DateTimeOffset.UtcNow, 500, "HTTP 500");
            return await db.SaveChangesAsync();
        });
        Assert.Equal(SourceLifecycleState.Stale, (await factory.SeedsAsync()).Single().State);
        Assert.Equal(0, await factory.Orchestrator().ApplyHealthAsync(CancellationToken.None));
        Assert.Equal(id, (await factory.SeedsAsync()).Single().Id);
    }
}

public class RecipeDiscoveryApiTests
{
    [Fact]
    public async Task Discover_validates_its_optional_body_and_starts_a_run()
    {
        var handler = new FakeFeedHandler()
            .RespondJson(RecipeDiscoveryHost.SearchUrl("soup recipe", 1), RecipeDiscoveryHost.ResultsJson())
            .RespondJson(RecipeDiscoveryHost.SearchUrl("galette", 2, count: 5), RecipeDiscoveryHost.ResultsJson("https://pastry.example.com/galette/"));
        var (factory, _) = RecipeDiscoveryHost.Create(handler);
        await using var _f = factory;
        var client = factory.CreateClient();

        var tooLong = await client.PostAsJsonAsync("/api/recipes/discover", new { query = new string('a', 201), page = 0, count = 101 });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        var errors = (await tooLong.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.True(errors.TryGetProperty("query", out _) && errors.TryGetProperty("page", out _) && errors.TryGetProperty("count", out _));

        // No body: the next query in the rotation.
        var accepted = await client.PostAsync("/api/recipes/discover", null);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        await WaitIdleAsync(factory);
        Assert.Equal("soup recipe", factory.Orchestrator().LastResult!.Query);

        // Custom keywords, page and count; the query joins the stored rotation.
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/recipes/discover", new { query = "  galette ", page = 2, count = 5 })).StatusCode);
        await WaitIdleAsync(factory);
        Assert.Equal(("galette", 2), (factory.Orchestrator().LastResult!.Query, factory.Orchestrator().LastResult!.Page));
        Assert.Contains(RecipeDiscoveryHost.SearchUrl("galette", 2, count: 5), handler.RequestedUrls);
        Assert.Contains(await factory.QueriesAsync(), q => q.QueryText == "galette" && q.LastPageFetched == 2);
    }

    [Fact]
    public async Task Status_reports_counts_by_state_and_seed_patch_accepts_pin_and_state_overrides()
    {
        var (factory, _) = RecipeDiscoveryHost.Create(new FakeFeedHandler());
        await using var _f = factory;
        var client = factory.CreateClient();
        var id = await factory.AddSeedAsync("https://one.example.com/feed.xml", RecipeSeedKinds.RssAtom);

        var status = await client.GetFromJsonAsync<JsonElement>("/api/recipes/discovery-status");
        Assert.False(status.GetProperty("isRunning").GetBoolean());
        Assert.False(status.GetProperty("rateLimited").GetBoolean());
        Assert.Equal(1, status.GetProperty("sourcesByState").GetProperty("Active").GetInt32());
        Assert.Equal(0, status.GetProperty("sourcesByState").GetProperty("Quarantined").GetInt32());

        var bad = await client.PatchAsJsonAsync($"/api/recipes/seeds/{id}", new { state = "Candidate" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var patched = await (await client.PatchAsJsonAsync($"/api/recipes/seeds/{id}", new { userPinned = true, state = "Quarantined" }))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(("Quarantined", true, "Manual", "one.example.com"), (
            patched.GetProperty("state").GetString(), patched.GetProperty("userPinned").GetBoolean(),
            patched.GetProperty("discoveredVia").GetString(), patched.GetProperty("domainHost").GetString()));

        var quarantined = await client.GetFromJsonAsync<JsonElement>("/api/recipes/seeds?state=quarantined");
        Assert.Equal(1, quarantined.GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/recipes/seeds?state=sleepy")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/recipes/discover/cancel", null)).StatusCode);
    }

    [Fact]
    public async Task Opml_imports_are_marked_and_discovery_never_runs_in_the_background_when_disabled()
    {
        var handler = new FakeFeedHandler();
        var (factory, _) = RecipeDiscoveryHost.Create(handler);
        await using var _f = factory;
        var opml = """<?xml version="1.0"?><opml version="2.0"><body><outline text="Kitchen" xmlUrl="https://kitchen.example.com/feed.xml"/></body></opml>""";
        var client = factory.CreateClient();

        (await client.PostAsync("/api/recipes/seeds/import-opml", new StringContent(opml, Encoding.UTF8, "text/x-opml"))).EnsureSuccessStatusCode();
        await Task.Delay(500);

        var seed = Assert.Single(await factory.SeedsAsync());
        Assert.Equal((DiscoveryChannel.OpmlImport, "kitchen.example.com"), (seed.DiscoveredVia, seed.DomainHost));
        Assert.Empty(handler.Requests);
        Assert.False(factory.Services.GetRequiredService<IOptions<AutoDiscoveryOptions>>().Value.Enabled);
    }

    private static async Task WaitIdleAsync(PulseApiFactory factory)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (factory.Orchestrator().IsRunning && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        Assert.False(factory.Orchestrator().IsRunning);
    }
}

public class RecipeDiscoverySchedulingTests
{
    [Fact]
    public async Task On_launch_discovery_runs_when_due_and_records_its_clock()
    {
        var search = RecipeDiscoveryHost.SearchUrl("soup recipe", 1);
        var handler = new FakeFeedHandler().RespondJson(search, RecipeDiscoveryHost.ResultsJson());
        var (factory, _) = RecipeDiscoveryHost.Create(handler, new Dictionary<string, string?>
        {
            ["AutoDiscovery:Enabled"] = "true",
            ["DeepRecipes:AutoDiscoverOnStartup"] = "true",
            ["DeepRecipes:StartupDelaySeconds"] = "0",
        });
        await using var _f = factory;

        (await factory.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (await factory.Orchestrator().GetLastRunAsync(CancellationToken.None) is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Contains(search, handler.RequestedUrls);
        Assert.False(await factory.Orchestrator().IsDiscoveryDueAsync(CancellationToken.None));
        // Nothing else is due until the interval passes.
        Assert.False(await factory.Orchestrator().RunCycleAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Kill_switch_off_means_no_request_on_launch_even_with_discovery_configured()
    {
        var handler = new FakeFeedHandler();
        var (factory, _) = RecipeDiscoveryHost.Create(handler, new Dictionary<string, string?>
        {
            ["DeepRecipes:AutoDiscoverOnStartup"] = "true",
            ["DeepRecipes:StartupDelaySeconds"] = "0",
        });
        await using var _f = factory;

        (await factory.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();
        await Task.Delay(1000);

        Assert.Empty(handler.Requests);
        Assert.Null(await factory.Orchestrator().GetLastRunAsync(CancellationToken.None));
    }
}

public class WibyClientTests
{
    [Fact]
    public void Parses_URL_Title_and_Snippet_and_drops_bad_or_duplicate_entries()
    {
        var json = """
            [
              {"URL":"http://wetleather.com/recipes/#top","Title":"  WetLeather Recipe Database ","Snippet":" Sourdough Biscuits ","Description":"x"},
              {"URL":"http://wetleather.com/recipes/","Title":"Duplicate"},
              {"URL":"https://nyx.example.net/~d/sourdough.html","Title":null,"Snippet":42},
              {"URL":"ftp://files.example.com/recipe.txt","Title":"Not http"},
              {"URL":"/relative/path","Title":"Relative"},
              {"Title":"No URL"},
              "not an object"
            ]
            """u8.ToArray();

        var hits = WibyDiscoveryService.Parse(json);

        Assert.Equal(
            [
                new MarginaliaResult("http://wetleather.com/recipes/", "WetLeather Recipe Database", "Sourdough Biscuits"),
                new MarginaliaResult("https://nyx.example.net/~d/sourdough.html", "https://nyx.example.net/~d/sourdough.html", null),
            ],
            hits);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"results\":[]}")]
    [InlineData("null")]
    public void Anything_but_a_JSON_array_yields_no_hits(string body) =>
        Assert.Empty(WibyDiscoveryService.Parse(Encoding.UTF8.GetBytes(body)));

    [Fact]
    public void Builds_an_escaped_https_url_and_only_accepts_an_https_base()
    {
        var on = new DeepRecipesOptions();
        on.Normalize();
        var service = new WibyDiscoveryService(null!, Options.Create(on), Microsoft.Extensions.Logging.Abstractions.NullLogger<WibyDiscoveryService>.Instance);
        Assert.Equal("https://wiby.me/json/?q=pie%20%26%20mash&p=2", service.BuildUrl("pie & mash", 2));
        Assert.True(service.Enabled);

        var insecure = new DeepRecipesOptions { Discovery = { WibyBaseUrl = "http://wiby.me/" } };
        insecure.Normalize();
        Assert.Equal(MarginaliaDiscoveryOptions.DefaultWibyBaseUrl, insecure.Discovery.WibyBaseUrl);
    }

    [Theory]
    [InlineData(429, "QPM Limit Exceeded", null, "HTTP 429: QPM Limit Exceeded")]
    [InlineData(503, "", null, "HTTP 503")]
    [InlineData(null, null, "Timeout", "Timeout")]
    public void Failures_are_described_by_status_and_body(int? status, string? body, string? error, string expected) =>
        Assert.Equal(expected, MarginaliaDiscoveryService.DescribeFailure(status, body is null ? null : Encoding.UTF8.GetBytes(body), error));
}
