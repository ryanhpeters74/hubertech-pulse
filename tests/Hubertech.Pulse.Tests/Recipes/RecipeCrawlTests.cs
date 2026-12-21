using System.Net;
using System.Text.Json;
using Hubertech.Pulse.Api.Modules.Recipes;
using Hubertech.Pulse.Tests.Autodesk;
using Microsoft.EntityFrameworkCore;

namespace Hubertech.Pulse.Tests.Recipes;

public class RecipeCrawlTests
{
    private const string Site = RecipeTestHost.Site;
    private static readonly string[] Pancake = ["1 cup flour", "1 egg", "1 cup milk"];

    private static string PageUrl(int i) => $"{Site}/recipes/r{i}/";

    private static FakeFeedHandler SiteWithPages(int count, string? robots = null)
    {
        var handler = new FakeFeedHandler()
            .RespondXml($"{Site}/sitemap.xml", RecipeTestHost.Sitemap(Enumerable.Range(1, count).Select(PageUrl).ToArray()));
        if (robots is not null)
        {
            handler.Respond($"{Site}/robots.txt", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(robots) });
        }
        for (var i = 1; i <= count; i++)
        {
            handler.RespondHtml(PageUrl(i), RecipeTestHost.CleanRecipe($"Recipe {i}", Pancake));
        }
        return handler;
    }

    [Fact]
    public async Task Crawls_a_sitemap_stores_scored_recipes_and_clears_last_error()
    {
        var handler = SiteWithPages(3);
        await using var factory = RecipeTestHost.Create(handler);
        var seedId = await factory.AddSeedAsync($"{Site}/sitemap.xml", RecipeSeedKinds.Sitemap);

        var result = await factory.CrawlAsync(seedId);

        Assert.Equal((3, 3, 0, 0, false, (string?)null), (result.PagesProcessed, result.Inserted, result.Updated, result.Failed, result.Cancelled, result.LastError));
        var documents = await factory.WithDbAsync(db => db.RecipeDocuments.OrderBy(d => d.Title).ToListAsync());
        Assert.Equal(["Recipe 1", "Recipe 2", "Recipe 3"], documents.Select(d => d.Title));
        Assert.All(documents, d =>
        {
            Assert.Equal("quiet-kitchen.example.com", d.SourceDomain);
            Assert.Equal(25, d.TotalMinutes);
            // Final pass: 2 other recipes from the domain → obscurity 35 / log2(4) = 17.5.
            Assert.Contains("\"key\":\"obscurity\",\"label\":\"Domain obscurity\",\"points\":17.5", d.ScoreBreakdownJson);
        });
        var seed = await factory.WithDbAsync(db => db.RecipeSeeds.SingleAsync());
        Assert.NotNull(seed.LastCrawledUtc);
        Assert.Null(seed.LastError);
        Assert.Contains($"{Site}/robots.txt", handler.RequestedUrls);
    }

    [Fact]
    public async Task Robots_disallow_rules_are_honored_and_pages_are_never_requested()
    {
        var handler = SiteWithPages(3, robots: "User-agent: *\nDisallow: /recipes/r2/\n");
        await using var factory = RecipeTestHost.Create(handler);
        var seedId = await factory.AddSeedAsync($"{Site}/sitemap.xml", RecipeSeedKinds.Sitemap);

        var result = await factory.CrawlAsync(seedId);

        Assert.Equal((2, 1), (result.Inserted, result.Skipped));
        Assert.DoesNotContain(PageUrl(2), handler.RequestedUrls);
        Assert.Equal(1, handler.RequestedUrls.Count(u => u.EndsWith("/robots.txt", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Robots_disallowing_the_seed_records_an_error()
    {
        var handler = SiteWithPages(1, robots: "User-agent: HubertechPulse\nDisallow: /\n\nUser-agent: *\nAllow: /\n");
        await using var factory = RecipeTestHost.Create(handler);
        var seedId = await factory.AddSeedAsync($"{Site}/sitemap.xml", RecipeSeedKinds.Sitemap);

        var result = await factory.CrawlAsync(seedId);

        Assert.Contains("robots.txt disallows", result.LastError);
        Assert.Contains("robots.txt disallows", (await factory.WithDbAsync(db => db.RecipeSeeds.SingleAsync())).LastError);
    }

    [Fact]
    public async Task Max_pages_bounds_a_crawl_and_the_next_crawl_continues_with_unseen_pages()
    {
        var handler = SiteWithPages(5);
        await using var factory = RecipeTestHost.Create(handler);
        var seedId = await factory.AddSeedAsync($"{Site}/sitemap.xml", RecipeSeedKinds.Sitemap, maxPages: 2);

        Assert.Equal(2, (await factory.CrawlAsync(seedId)).Inserted);
        Assert.Equal(2, (await factory.CrawlAsync(seedId)).Inserted);
        Assert.Equal(4, await factory.WithDbAsync(db => db.RecipeDocuments.CountAsync()));
        Assert.Equal(1, handler.RequestedUrls.Count(u => u == PageUrl(1)));
    }

    [Fact]
    public async Task Rss_seed_discovers_links_and_single_page_seed_updates_in_place()
    {
        var feed = AutodeskTestHost.Rss(("a", "Soup", "x", null)).Replace("https://blog.example.com/a", PageUrl(1));
        var handler = SiteWithPages(1).RespondXml($"{Site}/feed.xml", feed);
        await using var factory = RecipeTestHost.Create(handler);
        var rss = await factory.AddSeedAsync($"{Site}/feed.xml", RecipeSeedKinds.RssAtom);
        var single = await factory.AddSeedAsync(PageUrl(1), RecipeSeedKinds.SinglePage, name: "Single");

        Assert.Equal(1, (await factory.CrawlAsync(rss)).Inserted);
        var again = await factory.CrawlAsync(single);

        Assert.Equal((0, 1), (again.Inserted, again.Updated));
        Assert.Equal(1, await factory.WithDbAsync(db => db.RecipeDocuments.CountAsync()));
    }

    [Fact]
    public async Task Failed_pages_and_non_recipes_are_counted_and_summarized_in_last_error()
    {
        var handler = SiteWithPages(3)
            .Respond(PageUrl(2), _ => new HttpResponseMessage(HttpStatusCode.InternalServerError))
            .RespondHtml(PageUrl(3), "<html><body><h1>About us</h1></body></html>");
        await using var factory = RecipeTestHost.Create(handler);
        var seedId = await factory.AddSeedAsync($"{Site}/sitemap.xml", RecipeSeedKinds.Sitemap);

        var result = await factory.CrawlAsync(seedId);

        Assert.Equal((1, 1, 1), (result.Inserted, result.Failed, result.Skipped));
        Assert.Equal($"1 of 3 pages failed. Last error: HTTP 500 for {PageUrl(2)}", result.LastError);
    }

    [Fact]
    public async Task Oversized_pages_are_rejected()
    {
        var huge = "<html><body>" + new string('x', (int)RecipeCrawlService.MaxPageBytes + 10) + "</body></html>";
        var handler = SiteWithPages(1).RespondHtml(PageUrl(1), huge);
        await using var factory = RecipeTestHost.Create(handler);
        var seedId = await factory.AddSeedAsync(PageUrl(1), RecipeSeedKinds.SinglePage);

        var result = await factory.CrawlAsync(seedId);

        Assert.Equal(1, result.Failed);
        Assert.Contains("exceeds the 2 MB limit", result.LastError);
    }

    [Fact]
    public async Task Cancelling_mid_crawl_keeps_every_committed_recipe_with_a_valid_score()
    {
        var handler = SiteWithPages(5);
        await using var factory = RecipeTestHost.Create(handler);
        var seedId = await factory.AddSeedAsync($"{Site}/sitemap.xml", RecipeSeedKinds.Sitemap);
        // The user presses Stop while the third page is being downloaded.
        handler.Respond(PageUrl(3), _ =>
        {
            Assert.True(factory.Crawler().Cancel(seedId));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RecipeTestHost.CleanRecipe("Recipe 3", Pancake), System.Text.Encoding.UTF8, "text/html") };
        });

        var result = await factory.CrawlAsync(seedId);

        Assert.True(result.Cancelled);
        Assert.Null(result.LastError);
        Assert.DoesNotContain(PageUrl(4), handler.RequestedUrls);
        Assert.DoesNotContain(PageUrl(5), handler.RequestedUrls);

        var documents = await factory.WithDbAsync(db => db.RecipeDocuments.OrderBy(d => d.Title).ToListAsync());
        Assert.Equal(["Recipe 1", "Recipe 2"], documents.Select(d => d.Title));
        Assert.All(documents, d =>
        {
            Assert.InRange(d.AntiSeoScore, 1, 100);
            var breakdown = JsonSerializer.Deserialize<ScoreBreakdown>(d.ScoreBreakdownJson, RecipeRanker.JsonOptions)!;
            Assert.Equal(d.AntiSeoScore, breakdown.Score);
            Assert.Equal(8, breakdown.Components.Count);
            // The post-cancel recompute sees both recipes: 1 other on the domain → 35 / log2(3).
            Assert.Equal(Math.Round(35 / Math.Log2(3), 1), breakdown.Components.Single(c => c.Key == "obscurity").Points);
        });
        Assert.Empty(factory.Crawler().GetActiveCrawls());
        Assert.NotNull((await factory.WithDbAsync(db => db.RecipeSeeds.SingleAsync())).LastCrawledUtc);
    }

    [Fact]
    public async Task Preliminary_scores_are_written_per_document_before_the_final_pass()
    {
        // Simulates an abrupt kill: rows written by the per-document commits alone already carry valid scores.
        var handler = SiteWithPages(2);
        await using var factory = RecipeTestHost.Create(handler);
        var seedId = await factory.AddSeedAsync($"{Site}/sitemap.xml", RecipeSeedKinds.Sitemap);
        var snapshots = new List<(int Count, double MinScore)>();
        handler.Respond(PageUrl(2), _ =>
        {
            snapshots.Add(factory.WithDbAsync(async db => (await db.RecipeDocuments.CountAsync(), await db.RecipeDocuments.MinAsync(d => d.AntiSeoScore))).GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RecipeTestHost.CleanRecipe("Recipe 2", Pancake), System.Text.Encoding.UTF8, "text/html") };
        });

        await factory.CrawlAsync(seedId);

        var (count, minScore) = Assert.Single(snapshots);
        Assert.Equal(1, count);
        Assert.True(minScore > 0);
    }
}

public class RecipeSchedulingTests
{
    private static Dictionary<string, string?> SeedSettings(string interval) => new()
    {
        ["AutoDiscovery:Enabled"] = "true",
        ["DeepRecipes:CrawlIntervalHours"] = interval,
        ["DeepRecipes:StartupDelaySeconds"] = "0",
        ["DeepRecipes:SeedSources:0:Name"] = "Configured seed",
        ["DeepRecipes:SeedSources:0:Url"] = $"{RecipeTestHost.Site}/sitemap.xml",
        ["DeepRecipes:SeedSources:0:Kind"] = "Sitemap",
    };

    [Fact]
    public async Task Default_interval_of_zero_makes_no_http_requests_on_startup()
    {
        var handler = new FakeFeedHandler().RespondXml($"{RecipeTestHost.Site}/sitemap.xml", RecipeTestHost.Sitemap());
        await using var factory = RecipeTestHost.Create(handler, SeedSettings("0"));

        (await factory.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();
        await Task.Delay(1500);

        Assert.Equal(1, await factory.WithDbAsync(db => db.RecipeSeeds.CountAsync()));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Positive_interval_catches_up_stale_seeds_after_startup()
    {
        var handler = new FakeFeedHandler().RespondXml($"{RecipeTestHost.Site}/sitemap.xml", RecipeTestHost.Sitemap());
        await using var factory = RecipeTestHost.Create(handler, SeedSettings("6"));

        (await factory.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await factory.WithDbAsync(db => db.RecipeSeeds.Select(s => s.LastCrawledUtc).SingleAsync()) is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Contains($"{RecipeTestHost.Site}/sitemap.xml", handler.RequestedUrls);
    }

    [Fact]
    public void Staleness_uses_the_configured_interval()
    {
        var now = DateTimeOffset.UtcNow;
        RecipeSeed Seed(DateTimeOffset? last, bool enabled = true) => new() { Name = "s", Url = "https://a.example.com/", Kind = RecipeSeedKinds.SinglePage, LastCrawledUtc = last, IsEnabled = enabled };

        Assert.True(RecipeCrawlService.IsStale(Seed(null), now, TimeSpan.FromHours(6)));
        Assert.True(RecipeCrawlService.IsStale(Seed(now.AddHours(-6)), now, TimeSpan.FromHours(6)));
        Assert.False(RecipeCrawlService.IsStale(Seed(now.AddHours(-5)), now, TimeSpan.FromHours(6)));
        Assert.False(RecipeCrawlService.IsStale(Seed(null, enabled: false), now, TimeSpan.FromHours(6)));
    }
}

public class HostRequestThrottleTests
{
    [Fact]
    public async Task Requests_to_the_same_host_are_spaced_and_other_hosts_are_not_delayed()
    {
        var throttle = new HostRequestThrottle(TimeProvider.System, TimeSpan.FromMilliseconds(300));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await throttle.RunAsync("a.example.com", _ => Task.FromResult(1), CancellationToken.None);
        await throttle.RunAsync("b.example.com", _ => Task.FromResult(1), CancellationToken.None);
        var otherHost = watch.Elapsed;
        await throttle.RunAsync("a.example.com", _ => Task.FromResult(1), CancellationToken.None);

        Assert.True(otherHost < TimeSpan.FromMilliseconds(250), $"other host waited {otherHost}");
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(280), $"same host waited only {watch.Elapsed}");
    }

    [Fact]
    public async Task Waiting_for_a_host_slot_is_cancellable()
    {
        var throttle = new HostRequestThrottle(TimeProvider.System, TimeSpan.FromMinutes(5));
        await throttle.RunAsync("a.example.com", _ => Task.FromResult(1), CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            throttle.RunAsync("a.example.com", _ => Task.FromResult(1), cts.Token));
    }

    [Fact]
    public void Production_spacing_is_two_seconds()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(2000), HostRequestThrottle.DefaultSpacing);
        Assert.Equal(4, RecipeFetcher.MaxConcurrentRequests);
    }
}

public class RobotsRulesTests
{
    private static bool Allowed(string robots, string path) =>
        RobotsRules.Parse(robots, "HubertechPulse").IsAllowed(new Uri("https://a.example.com" + path));

    [Theory]
    [InlineData("/recipes/soup", true)]
    [InlineData("/private/x", false)]
    [InlineData("/private/open/x", true)]
    [InlineData("/search?q=soup", false)]
    [InlineData("/print/soup.pdf", false)]
    [InlineData("/print/soup.pdf?x=1", true)]
    [InlineData("/robots.txt", true)]
    public void Star_group_disallow_allow_wildcards_and_longest_match(string path, bool expected)
    {
        const string robots = """
            # comment
            User-agent: SomeOtherBot
            Disallow: /

            User-agent: *
            Disallow: /private/
            Allow: /private/open/
            Disallow: /search
            Disallow: /*.pdf$
            Disallow:
            """;

        Assert.Equal(expected, Allowed(robots, path));
    }

    [Fact]
    public void A_group_for_our_product_token_replaces_the_star_group()
    {
        const string robots = "User-agent: *\nDisallow: /\n\nUser-agent: hubertechpulse\nUser-agent: other\nDisallow: /drafts/\n";

        Assert.True(Allowed(robots, "/recipes/soup"));
        Assert.False(Allowed(robots, "/drafts/soup"));
    }

    [Fact]
    public void Empty_or_unrelated_files_allow_everything()
    {
        Assert.True(Allowed("", "/x"));
        Assert.True(Allowed("Sitemap: https://a.example.com/sitemap.xml", "/x"));
        Assert.False(RobotsRules.DisallowAll.IsAllowed(new Uri("https://a.example.com/x")));
    }
}

public class RecipeStarterSourceTests
{
    [Fact]
    public async Task Built_in_feeds_are_added_once_each_without_network_and_a_deleted_one_stays_deleted()
    {
        var handler = new FakeFeedHandler();
        await using var factory = RecipeTestHost.Create(handler, new Dictionary<string, string?> { ["DeepRecipes:SeedBuiltInSources"] = "true" });

        (await factory.CreateClient().GetAsync("/health")).EnsureSuccessStatusCode();
        var seeds = await factory.WithDbAsync(db => db.RecipeSeeds.AsNoTracking().ToListAsync());
        Assert.Equal(RecipeStarterSources.All.Select(s => s.Url).Order(), seeds.Select(s => s.Url).Order());
        Assert.All(seeds, s => Assert.Equal(Hubertech.Pulse.Api.Infrastructure.Discovery.DiscoveryChannel.Seed, s.DiscoveredVia));
        Assert.Equal(RecipeStarterSources.All.Select(s => s.Kind).Order(), seeds.Select(s => s.Kind).Order());
        Assert.Empty(handler.Requests);

        await factory.WithDbAsync(db => db.RecipeSeeds.Where(s => s.Url == RecipeStarterSources.All[0].Url).ExecuteDeleteAsync());
        await factory.Services.EnsureRecipeSeedSourcesAsync();
        await factory.Services.EnsureRecipeSeedSourcesAsync();

        Assert.Equal(RecipeStarterSources.All.Count - 1, await factory.WithDbAsync(db => db.RecipeSeeds.CountAsync()));
    }
}
