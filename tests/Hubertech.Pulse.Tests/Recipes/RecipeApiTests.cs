using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Hubertech.Pulse.Api.Modules;
using Hubertech.Pulse.Api.Modules.Recipes;
using Hubertech.Pulse.Api.Persistence;
using Hubertech.Pulse.Tests.Autodesk;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Hubertech.Pulse.Tests.Recipes;

public class RecipeApiTests
{
    private static async Task<(PulseApiFactory Factory, Guid SeedId)> SeededAsync()
    {
        var factory = RecipeTestHost.Create(new FakeFeedHandler());
        var seedId = await factory.AddSeedAsync($"{RecipeTestHost.Site}/sitemap.xml", RecipeSeedKinds.Sitemap);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();

        RecipeDocument Doc(string slug, string domain, string[] ingredients, int? minutes, bool jsonLd, int trackers, int daysAgo) => new()
        {
            Id = Guid.CreateVersion7(), SeedId = seedId, CanonicalUrl = $"https://{domain}/{slug}", SourceDomain = domain, Title = slug,
            IngredientsJson = RecipeJson.Serialize(ingredients), InstructionsJson = RecipeJson.Serialize(["Cook.", "Eat."]),
            TotalMinutes = minutes, HasStructuredJsonLd = jsonLd, TrackerHeuristicHits = trackers, TextToHtmlRatio = 0.2,
            CrawledUtc = DateTimeOffset.UtcNow.AddDays(-daysAgo), PublishedUtc = DateTimeOffset.UtcNow.AddDays(-daysAgo),
            AntiSeoScore = -1, ScoreBreakdownJson = "{}",
        };

        db.RecipeDocuments.AddRange(
            Doc("garlic-chicken", "big.example.com", ["2 chicken thighs", "4 cloves garlic", "1 tbsp butter"], 45, true, 6, 1),
            Doc("peanut-noodles", "big.example.com", ["200 g noodles", "3 tbsp peanut butter", "1 lime"], 20, true, 6, 2),
            Doc("garlic-bread", "big.example.com", ["1 baguette", "3 cloves garlic", "50 g butter"], 15, false, 6, 3),
            Doc("chicken-soup", "small.example.org", ["1 whole chicken", "2 carrots", "1 onion"], 150, true, 0, 4),
            Doc("100%_rye", "small.example.org", ["500 g rye flour", "10 g salt"], null, true, 0, 5));
        await db.SaveChangesAsync();
        await factory.Crawler().RecalculateAllScoresAsync(CancellationToken.None);
        return (factory, seedId);
    }

    private static async Task<RecipePageDto> ListAsync(HttpClient client, string query)
    {
        var response = await client.GetAsync($"/api/recipes{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RecipePageDto>())!;
    }

    private static IEnumerable<string> Titles(RecipePageDto page) => page.Items.Select(i => i.Title);

    [Fact]
    public async Task Include_and_exclude_ingredient_filters_combine()
    {
        var (factory, _) = await SeededAsync();
        await using var _f = factory;
        var client = factory.CreateClient();

        Assert.Equal(["chicken-soup", "garlic-chicken"], Titles(await ListAsync(client, "?includeIngredients=chicken&sort=newest")).Reverse());
        Assert.Equal(["garlic-chicken"], Titles(await ListAsync(client, "?includeIngredients=chicken,%20GARLIC")));
        Assert.Equal(["chicken-soup"], Titles(await ListAsync(client, "?includeIngredients=chicken&excludeIngredients=garlic")));
        // "butter" also matches "peanut butter": substring semantics, every exclusion must be absent.
        Assert.Equal(["chicken-soup", "100%_rye"], Titles(await ListAsync(client, "?excludeIngredients=butter,noodles&sort=newest")));
        // LIKE wildcards in user input are literal.
        Assert.Empty((await ListAsync(client, "?includeIngredients=%25")).Items);
        Assert.Equal(["100%_rye"], Titles(await ListAsync(client, "?q=100%25_")));
    }

    [Fact]
    public async Task Time_json_ld_score_and_saved_filters_and_sorts()
    {
        var (factory, _) = await SeededAsync();
        await using var _f = factory;
        var client = factory.CreateClient();

        Assert.Equal(["garlic-bread", "peanut-noodles"], Titles(await ListAsync(client, "?maxTotalMinutes=30&sort=fastest")));
        Assert.Equal(["garlic-bread", "peanut-noodles", "garlic-chicken", "chicken-soup", "100%_rye"], Titles(await ListAsync(client, "?sort=fastest")));
        Assert.DoesNotContain("garlic-bread", Titles(await ListAsync(client, "?jsonLdOnly=true")));

        var byScore = await ListAsync(client, "");
        Assert.Equal(["small.example.org", "small.example.org"], byScore.Items.Take(2).Select(i => i.SourceDomain));
        Assert.True(byScore.Items.Zip(byScore.Items.Skip(1)).All(p => p.First.AntiSeoScore >= p.Second.AntiSeoScore));
        var min = byScore.Items[1].AntiSeoScore;
        Assert.Equal(2, (await ListAsync(client, $"?minScore={min}")).Total);

        Assert.Equal(["small.example.org", "small.example.org", "big.example.com"], (await ListAsync(client, "?sort=obscurity")).Items.Take(3).Select(i => i.SourceDomain));

        var soup = byScore.Items.Single(i => i.Title == "chicken-soup");
        var patch = await client.PatchAsJsonAsync($"/api/recipes/{soup.Id}", new { isSaved = true });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        Assert.Equal(["chicken-soup"], Titles(await ListAsync(client, "?savedOnly=true")));

        var page2 = await ListAsync(client, "?pageSize=2&page=2");
        Assert.Equal((2, 2, 5, 3), (page2.Page, page2.PageSize, page2.Total, page2.TotalPages));
        Assert.Equal(100, (await ListAsync(client, "?pageSize=500")).PageSize);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/recipes?sort=random")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/recipes?minScore=101")).StatusCode);
    }

    [Fact]
    public async Task Recalculate_scores_repairs_rows_and_detail_exposes_the_breakdown()
    {
        var (factory, _) = await SeededAsync();
        await using var _f = factory;
        var client = factory.CreateClient();
        // Simulate rows left behind by a killed process.
        await factory.WithDbAsync(db => db.RecipeDocuments.ExecuteUpdateAsync(s => s
            .SetProperty(d => d.AntiSeoScore, 0).SetProperty(d => d.ScoreBreakdownJson, "{}")));

        var response = await client.PostAsync("/api/recipes/recalculate-scores", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(5, (await response.Content.ReadFromJsonAsync<RecalculateScoresResultDto>())!.Updated);
        var item = (await ListAsync(client, "?includeIngredients=rye")).Items.Single();
        var detail = (await client.GetFromJsonAsync<RecipeDetailDto>($"/api/recipes/{item.Id}"))!;
        Assert.True(detail.AntiSeoScore > 0);
        Assert.Equal(8, detail.ScoreBreakdown!.Components.Count);
        Assert.Equal(detail.AntiSeoScore, detail.ScoreBreakdown.Score);
        Assert.Equal(["500 g rye flour", "10 g salt"], detail.Ingredients);
        // A clean page from the less crowded domain beats tracker-heavy pages from the crowded one.
        var big = (await ListAsync(client, "?q=big.example.com")).Items;
        Assert.All(big, b => Assert.True(b.AntiSeoScore < item.AntiSeoScore));
    }

    [Fact]
    public async Task Deleting_a_recipe_or_seed_rescores_and_cascades()
    {
        var (factory, seedId) = await SeededAsync();
        await using var _f = factory;
        var client = factory.CreateClient();
        var rye = (await ListAsync(client, "?includeIngredients=rye")).Items.Single();
        var soupBefore = (await ListAsync(client, "?q=chicken-soup")).Items.Single().AntiSeoScore;

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/recipes/{rye.Id}")).StatusCode);
        Assert.True((await ListAsync(client, "?q=chicken-soup")).Items.Single().AntiSeoScore > soupBefore);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/recipes/{rye.Id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/recipes/seeds/{seedId}")).StatusCode);
        Assert.Equal(0, (await ListAsync(client, "")).Total);
    }

    [Fact]
    public async Task Stats_dashboard_tile_and_global_search()
    {
        var (factory, _) = await SeededAsync();
        await using var _f = factory;
        var client = factory.CreateClient();

        var stats = (await client.GetFromJsonAsync<RecipeStatsDto>("/api/recipes/stats"))!;
        Assert.Equal((5, 0, 1, 1, 2, 6.0), (stats.TotalRecipes, stats.SavedRecipes, stats.Seeds, stats.ActiveSeeds, stats.Domains, stats.CrawlIntervalHours));

        var summary = (await client.GetFromJsonAsync<DashboardSummaryDto>("/api/dashboard/summary"))!;
        var tile = summary.Modules.Single(m => m.ModuleKey == "recipes");
        Assert.Equal("/recipes", tile.RoutePath);
        Assert.Equal("5", tile.Metrics.Single(m => m.Label == "Recipes").Value);
        Assert.Equal("Idle", tile.Metrics.Single(m => m.Label == "Crawl").Value);
        Assert.Equal("Never", tile.Metrics.Single(m => m.Label == "Last crawl").Value);

        var search = (await client.GetFromJsonAsync<GlobalSearchResponseDto>("/api/search?q=noodles"))!;
        var hit = Assert.Single(search.Hits);
        Assert.Equal("recipes", hit.ModuleKey);
        Assert.StartsWith("/recipes/", hit.RoutePath);
        Assert.Null(hit.ExternalUrl);
    }
}

public class RecipeSeedApiTests
{
    private static PulseApiFactory Create(FakeFeedHandler? handler = null) =>
        RecipeTestHost.Create(handler ?? new FakeFeedHandler(), configure: RecipeTestHost.FakeDns);

    [Fact]
    public async Task Creates_validates_updates_and_lists_seeds()
    {
        await using var factory = Create();
        var client = factory.CreateClient();

        var created = await client.PostAsJsonAsync("/api/recipes/seeds", new { name = "Quiet", url = "https://quiet.example.com/sitemap.xml", kind = "sitemap" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var seed = (await created.Content.ReadFromJsonAsync<RecipeSeedDto>())!;
        Assert.Equal((RecipeSeedKinds.Sitemap, 25, true), (seed.Kind, seed.MaxPagesPerCrawl, seed.IsEnabled));

        var duplicate = await client.PostAsJsonAsync("/api/recipes/seeds", new { name = "Again", url = "https://quiet.example.com/sitemap.xml", kind = "Sitemap" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var tooMany = await client.PostAsJsonAsync("/api/recipes/seeds", new { name = "Big", url = "https://b.example.com/", kind = "Sitemap", maxPagesPerCrawl = 101 });
        var problem = (await tooMany.Content.ReadFromJsonAsync<ValidationProblemDetails>())!;
        Assert.True(problem.Errors.ContainsKey("maxPagesPerCrawl"));

        var patch = await client.PatchAsJsonAsync($"/api/recipes/seeds/{seed.Id}", new { maxPagesPerCrawl = 100, isEnabled = false });
        var updated = (await patch.Content.ReadFromJsonAsync<RecipeSeedDto>())!;
        Assert.Equal((100, false), (updated.MaxPagesPerCrawl, updated.IsEnabled));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PatchAsJsonAsync($"/api/recipes/seeds/{seed.Id}", new { maxPagesPerCrawl = 0 })).StatusCode);
        Assert.Single((await client.GetFromJsonAsync<List<RecipeSeedDto>>("/api/recipes/seeds"))!);
    }

    [Theory]
    [InlineData("http://127.0.0.1/feed.xml")]
    [InlineData("http://localhost:5180/api/recipes")]
    [InlineData("http://[::1]/")]
    [InlineData("http://192.168.1.20/sitemap.xml")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("https://nas.private.test/recipes.xml")]
    [InlineData("file:///C:/Windows/win.ini")]
    public async Task Rejects_private_loopback_and_non_http_seed_urls(string url)
    {
        await using var factory = Create();

        var response = await factory.CreateClient().PostAsJsonAsync("/api/recipes/seeds", new { name = "Bad", url, kind = "SinglePage" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<ValidationProblemDetails>())!.Errors.ContainsKey("url"));
    }

    private const string Opml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <opml version="2.0"><head><title>Food</title></head><body>
          <outline text="Food blogs">
            <outline type="rss" text="Quiet Kitchen" xmlUrl="https://quiet.example.com/feed.xml" htmlUrl="https://quiet.example.com/"/>
            <outline type="rss" title="Small Bakes" xmlUrl="https://bakes.example.org/rss"/>
            <outline text="Just a page" htmlUrl="https://page.example.net/recipes/soup"/>
            <outline text="Duplicate" xmlUrl="https://quiet.example.com/feed.xml"/>
            <outline text="Loopback" xmlUrl="http://127.0.0.1:5180/feed"/>
            <outline text="LAN" xmlUrl="http://10.0.0.5/feed"/>
            <outline text="Private DNS" xmlUrl="https://router.private.test/feed"/>
            <outline text="Local file" xmlUrl="file:///etc/passwd"/>
          </outline>
        </body></opml>
        """;

    [Fact]
    public async Task Opml_import_adds_valid_feeds_skips_duplicates_and_rejects_private_urls()
    {
        await using var factory = Create();
        var client = factory.CreateClient();

        var response = await client.PostAsync("/api/recipes/seeds/import-opml", new StringContent(Opml, Encoding.UTF8, "text/x-opml"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<OpmlImportResultDto>())!;
        Assert.Equal((3, 1, 4), (result.Added, result.Skipped, result.Rejected));
        Assert.Equal(["Loopback", "LAN", "Private DNS", "Local file"], result.Rejections.Select(r => r.Name));

        var seeds = (await client.GetFromJsonAsync<List<RecipeSeedDto>>("/api/recipes/seeds"))!;
        Assert.Equal(
            [("Just a page", RecipeSeedKinds.SinglePage), ("Quiet Kitchen", RecipeSeedKinds.RssAtom), ("Small Bakes", RecipeSeedKinds.RssAtom)],
            seeds.Select(s => (s.Name, s.Kind)));

        // Importing again skips everything that already exists.
        var again = (await (await client.PostAsync("/api/recipes/seeds/import-opml", new StringContent(Opml))).Content.ReadFromJsonAsync<OpmlImportResultDto>())!;
        Assert.Equal((0, 4), (again.Added, again.Skipped));
    }

    [Fact]
    public async Task Opml_import_accepts_a_multipart_upload()
    {
        await using var factory = Create();
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(Opml));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/x-opml");
        form.Add(file, "file", "subscriptions.opml");

        var response = await factory.CreateClient().PostAsync("/api/recipes/seeds/import-opml", form);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, (await response.Content.ReadFromJsonAsync<OpmlImportResultDto>())!.Added);
    }

    [Theory]
    [InlineData("""<?xml version="1.0"?><!DOCTYPE opml [<!ENTITY xxe SYSTEM "file:///C:/Windows/win.ini">]><opml><body><outline text="&xxe;" xmlUrl="https://a.example.com/feed"/></body></opml>""")]
    [InlineData("""<?xml version="1.0"?><!DOCTYPE lolz [<!ENTITY lol "lol"><!ENTITY lol2 "&lol;&lol;&lol;&lol;">]><opml><body><outline text="&lol2;" xmlUrl="https://a.example.com/feed"/></body></opml>""")]
    public async Task Opml_import_rejects_dtd_and_xxe_payloads(string payload)
    {
        await using var factory = Create();

        var response = await factory.CreateClient().PostAsync("/api/recipes/seeds/import-opml", new StringContent(payload, Encoding.UTF8, "application/xml"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("DTDs are not allowed", (await response.Content.ReadFromJsonAsync<ProblemDetails>())!.Detail);
        Assert.Equal(0, await factory.WithDbAsync(db => db.RecipeSeeds.CountAsync()));
    }

    [Fact]
    public async Task Opml_import_rejects_oversized_and_non_opml_bodies()
    {
        await using var factory = Create();
        var client = factory.CreateClient();

        var huge = "<opml><body>" + new string(' ', RecipeEndpoints.MaxOpmlBytes) + "</body></opml>";
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await client.PostAsync("/api/recipes/seeds/import-opml", new StringContent(huge))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsync("/api/recipes/seeds/import-opml", new StringContent("<rss/>"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsync("/api/recipes/seeds/import-opml", new StringContent("not xml"))).StatusCode);
    }

    [Fact]
    public async Task Crawl_endpoint_reports_status_rejects_a_second_crawl_and_can_be_cancelled()
    {
        using var release = new SemaphoreSlim(0);
        var handler = new FakeFeedHandler()
            .RespondXml($"{RecipeTestHost.Site}/sitemap.xml", RecipeTestHost.Sitemap($"{RecipeTestHost.Site}/a", $"{RecipeTestHost.Site}/b"))
            .Respond($"{RecipeTestHost.Site}/a", _ =>
            {
                release.Wait(TimeSpan.FromSeconds(20));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(RecipeTestHost.CleanRecipe("A", ["1 egg"]), Encoding.UTF8, "text/html"),
                };
            });
        await using var factory = Create(handler);
        var client = factory.CreateClient();
        var seedId = await factory.AddSeedAsync($"{RecipeTestHost.Site}/sitemap.xml", RecipeSeedKinds.Sitemap);

        var crawl = client.PostAsync($"/api/recipes/seeds/{seedId}/crawl", null);
        List<CrawlStatusDto> status = [];
        for (var i = 0; i < 200 && status.Count == 0; i++)
        {
            await Task.Delay(25);
            status = (await client.GetFromJsonAsync<List<CrawlStatusDto>>("/api/recipes/crawl-status"))!;
        }

        var active = Assert.Single(status);
        Assert.Equal(seedId, active.SeedId);
        Assert.True((await client.GetFromJsonAsync<List<RecipeSeedDto>>("/api/recipes/seeds"))!.Single().IsCrawling);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/recipes/seeds/{seedId}/crawl", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/recipes/seeds/{seedId}/cancel", null)).StatusCode);
        release.Release();

        var result = (await (await crawl).Content.ReadFromJsonAsync<RecipeCrawlResultDto>())!;
        Assert.True(result.Cancelled);
        Assert.DoesNotContain($"{RecipeTestHost.Site}/b", handler.RequestedUrls);
        Assert.Empty((await client.GetFromJsonAsync<List<CrawlStatusDto>>("/api/recipes/crawl-status"))!);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/recipes/seeds/{seedId}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/recipes/seeds/{Guid.NewGuid()}/crawl", null)).StatusCode);
    }
}
