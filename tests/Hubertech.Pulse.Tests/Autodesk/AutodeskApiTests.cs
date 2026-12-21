using System.Net;
using System.Net.Http.Json;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Modules;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Hubertech.Pulse.Tests.Autodesk;

public class AutodeskApiTests
{
    private const string FeedUrl = "https://feeds.example.com/mixed.xml";

    /// <summary>Six posts spanning products, versions and topics.</summary>
    private static readonly string MixedFeed = AutodeskTestHost.Rss(
        ("revit-2025", "Revit 2025: FilteredElementCollector and Transaction tips", "C# samples with Transaction.Commit()", "Mon, 06 Jan 2025 10:00:00 GMT"),
        ("revit-2024", "Revit 2024 DirectShape import", "Using an IUpdater", "Sun, 05 Jan 2025 10:00:00 GMT"),
        ("acad-2025", "AutoCAD 2025 AcDb.Line jig", "CommandMethod plus Transaction usage", "Sat, 04 Jan 2025 10:00:00 GMT"),
        ("civil-2026", "Civil 3D 2026 TinSurface API", "CivilDocument access from AutoCAD", "Fri, 03 Jan 2025 10:00:00 GMT"),
        ("aps", "Design Automation quotas", "APS news", "Thu, 02 Jan 2025 10:00:00 GMT"),
        ("misc", "Navisworks roundup", "Nothing else", "Wed, 01 Jan 2025 10:00:00 GMT"));

    private static async Task<PulseApiFactory> SeededAsync()
    {
        var handler = new FakeFeedHandler().RespondXml(FeedUrl, MixedFeed);
        var factory = AutodeskTestHost.Create(handler);
        var sourceId = await factory.AddSourceAsync(FeedUrl, name: "Mixed");
        await factory.Sync().SyncSourceAsync(sourceId, CancellationToken.None);
        return factory;
    }

    private static async Task<AutodeskItemPageDto> ItemsAsync(HttpClient client, string query)
    {
        var response = await client.GetAsync($"/api/autodesk/items{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AutodeskItemPageDto>())!;
    }

    private static IEnumerable<string> Ids(AutodeskItemPageDto page) => page.Items.Select(i => i.Url[(i.Url.LastIndexOf('/') + 1)..]);

    [Fact]
    public async Task Config_exposes_products_versions_and_topics_from_settings()
    {
        await using var factory = new PulseApiFactory();

        var config = await factory.CreateClient().GetFromJsonAsync<AutodeskConfigDto>("/api/autodesk/config");

        Assert.Equal(["Revit", "AutoCAD", "Civil 3D", "APS", "General"], config!.Products);
        Assert.Equal(["2023", "2024", "2025", "2026", "2027"], config.Versions);
        Assert.Contains("FilteredElementCollector", config.TopicKeywords);
        Assert.Equal(["csharp", "powershell", "lisp", "xml", "json", "text"], config.Languages);
    }

    [Fact]
    public async Task Product_filter_is_an_or_across_comma_separated_values()
    {
        await using var factory = await SeededAsync();
        var client = factory.CreateClient();

        Assert.Equal(["revit-2025", "revit-2024"], Ids(await ItemsAsync(client, "?product=Revit")));
        Assert.Equal(["acad-2025", "civil-2026"], Ids(await ItemsAsync(client, "?product=Civil%203D,AutoCAD")));
        Assert.Equal(["aps"], Ids(await ItemsAsync(client, "?product=aps")));
        Assert.Equal(["misc"], Ids(await ItemsAsync(client, "?product=General")));
    }

    [Fact]
    public async Task Version_tag_read_and_bookmark_filters_combine()
    {
        await using var factory = await SeededAsync();
        var client = factory.CreateClient();

        Assert.Equal(["revit-2025", "acad-2025"], Ids(await ItemsAsync(client, "?version=2025")));
        Assert.Equal(["revit-2025", "acad-2025"], Ids(await ItemsAsync(client, "?tag=Transaction")));
        Assert.Equal(["revit-2025"], Ids(await ItemsAsync(client, "?product=Revit&version=2025&tag=transaction")));

        var revit2025 = (await ItemsAsync(client, "?product=Revit&version=2025")).Items.Single();
        var patch = await client.PatchAsJsonAsync($"/api/autodesk/items/{revit2025.Id}", new { isRead = true, isBookmarked = true });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);

        Assert.Equal(["acad-2025"], Ids(await ItemsAsync(client, "?version=2025&unreadOnly=true")));
        Assert.Equal(["revit-2025"], Ids(await ItemsAsync(client, "?bookmarkedOnly=true")));
        Assert.Empty((await ItemsAsync(client, "?bookmarkedOnly=true&unreadOnly=true")).Items);
        Assert.Equal(5, (await ItemsAsync(client, "?unreadOnly=true")).Total);
    }

    [Theory]
    [InlineData("C#", "revit-2025")]
    [InlineData("AcDb", "acad-2025")]
    [InlineData("AcDb.Line", "acad-2025")]
    [InlineData("Transaction.Commit", "revit-2025")]
    [InlineData("tinsurf", "civil-2026")]
    [InlineData("\"Design Automation\"", "aps")]
    public async Task Full_text_search_handles_punctuated_identifiers(string q, string expected)
    {
        await using var factory = await SeededAsync();

        var page = await ItemsAsync(factory.CreateClient(), $"?q={Uri.EscapeDataString(q)}");

        Assert.Equal([expected], Ids(page));
    }

    [Theory]
    [InlineData("\"unbalanced")]
    [InlineData("a AND (")]
    [InlineData("NEAR(revit")]
    [InlineData("title:revit")]
    [InlineData("-")]
    [InlineData("*")]
    [InlineData("revit^")]
    [InlineData("'; DROP TABLE autodesk_pulse_items; --")]
    public async Task Hostile_search_input_never_errors(string q)
    {
        await using var factory = await SeededAsync();

        await ItemsAsync(factory.CreateClient(), $"?q={Uri.EscapeDataString(q)}");

        Assert.Equal(6, await factory.WithDbAsync(db => db.AutodeskItems.CountAsync()));
    }

    [Fact]
    public async Task Search_combines_with_filters_sorting_and_paging()
    {
        await using var factory = await SeededAsync();
        var client = factory.CreateClient();

        Assert.Equal(["acad-2025"], Ids(await ItemsAsync(client, "?q=transaction&product=AutoCAD")));
        Assert.Equal(["misc", "aps", "civil-2026"], Ids(await ItemsAsync(client, "?sort=oldest&pageSize=3")));

        var page2 = await ItemsAsync(client, "?pageSize=4&page=2");
        Assert.Equal((2, 4, 6, 2), (page2.Page, page2.PageSize, page2.Total, page2.TotalPages));
        Assert.Equal(["aps", "misc"], Ids(page2));

        Assert.Equal(100, (await ItemsAsync(client, "?pageSize=1000")).PageSize);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/autodesk/items?sort=random")).StatusCode);
    }

    [Fact]
    public async Task Mark_all_read_respects_filters()
    {
        await using var factory = await SeededAsync();
        var client = factory.CreateClient();

        var response = await client.PostAsync("/api/autodesk/items/mark-all-read?product=Revit", null);
        var result = await response.Content.ReadFromJsonAsync<MarkAllReadResultDto>();

        Assert.Equal(2, result!.Updated);
        Assert.Equal(4, (await ItemsAsync(client, "?unreadOnly=true")).Total);
        Assert.Empty((await ItemsAsync(client, "?unreadOnly=true&product=Revit")).Items);
    }

    [Fact]
    public async Task Stats_dashboard_tile_and_global_search_reflect_items()
    {
        await using var factory = await SeededAsync();
        var client = factory.CreateClient();

        var stats = await client.GetFromJsonAsync<AutodeskStatsDto>("/api/autodesk/stats");
        Assert.Equal((6, 0, 1), (stats!.Unread, stats.Bookmarked, stats.ActiveSources));
        Assert.Equal(2, stats.ProductUnread.Single(p => p.Product == "Revit").Unread);
        Assert.NotNull(stats.LastSyncUtc);

        var summary = await client.GetFromJsonAsync<DashboardSummaryDto>("/api/dashboard/summary");
        var tile = summary!.Modules.Single(m => m.ModuleKey == "autodesk");
        Assert.Equal("6", tile.Metrics.Single(m => m.Label == "Unread").Value);
        Assert.Contains(tile.Metrics, m => m.Label == "Civil 3D unread" && m.Value == "1");

        var search = await client.GetFromJsonAsync<GlobalSearchResponseDto>("/api/search?q=TinSurface");
        var hit = Assert.Single(search!.Hits);
        Assert.Equal("autodesk", hit.ModuleKey);
        Assert.Equal("https://blog.example.com/civil-2026", hit.ExternalUrl);
    }

    [Fact]
    public async Task Deleting_a_source_removes_its_items_and_search_rows_and_unlinks_snippets()
    {
        await using var factory = await SeededAsync();
        var client = factory.CreateClient();
        var source = (await client.GetFromJsonAsync<List<AutodeskSourceDto>>("/api/autodesk/sources"))!.Single();
        var item = (await ItemsAsync(client, "?product=Revit&version=2025")).Items.Single();
        var snippet = await (await client.PostAsJsonAsync("/api/autodesk/snippets", new
        {
            title = "Collector", language = "csharp", code = "new FilteredElementCollector(doc)", products = new[] { "Revit" },
            versions = new[] { "2025" }, notes = "", pulseItemId = item.Id,
        })).Content.ReadFromJsonAsync<AutodeskSnippetDto>();

        var delete = await client.DeleteAsync($"/api/autodesk/sources/{source.Id}");

        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Equal(0, await factory.WithDbAsync(db => db.AutodeskItems.CountAsync()));
        Assert.Equal(0, await factory.WithDbAsync(db =>
            db.Database.SqlQuery<int>($"SELECT COUNT(*) AS \"Value\" FROM autodesk_pulse_items_fts").SingleAsync()));
        var kept = (await client.GetFromJsonAsync<List<AutodeskSnippetDto>>("/api/autodesk/snippets"))!.Single();
        Assert.Equal(snippet!.Id, kept.Id);
        Assert.Null(kept.PulseItemId);
    }

    [Fact]
    public async Task Changing_source_default_products_reclassifies_its_items()
    {
        await using var factory = await SeededAsync();
        var client = factory.CreateClient();
        var source = (await client.GetFromJsonAsync<List<AutodeskSourceDto>>("/api/autodesk/sources"))!.Single();

        var patch = await client.PatchAsJsonAsync($"/api/autodesk/sources/{source.Id}", new { defaultProductsCsv = "Civil 3D", isEnabled = false });

        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        Assert.Equal(6, (await ItemsAsync(client, "?product=Civil%203D")).Total);
        Assert.False((await patch.Content.ReadFromJsonAsync<AutodeskSourceDto>())!.IsEnabled);
    }
}

public class AutodeskSourceValidationTests
{
    /// <summary>DNS stub: *.private.test resolves to an RFC1918 address, everything else to a public one.</summary>
    private static PulseApiFactory CreateFactory() => new()
    {
        ConfigureServices = services => services.AddSingleton(new SafeUrlValidator((host, _) => Task.FromResult(
            host.EndsWith(".private.test", StringComparison.OrdinalIgnoreCase)
                ? new[] { IPAddress.Parse("10.0.0.7") }
                : new[] { IPAddress.Parse("93.184.215.14") }))),
    };

    [Theory]
    [InlineData("http://127.0.0.1/feed.xml")]
    [InlineData("http://localhost:5180/api/autodesk/sources")]
    [InlineData("http://[::1]/feed")]
    [InlineData("http://10.1.2.3/feed")]
    [InlineData("http://192.168.0.10/rss")]
    [InlineData("http://172.16.5.4/rss")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("https://intranet.private.test/feed.xml")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("ftp://feeds.example.com/rss")]
    public async Task Rejects_private_loopback_and_non_http_feed_urls(string url)
    {
        await using var factory = CreateFactory();

        var response = await factory.CreateClient().PostAsJsonAsync("/api/autodesk/sources",
            new { name = "Bad", feedUrl = url, kind = "RssAtom", defaultProductsCsv = "", defaultTagsCsv = "" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ValidationProblemDetails>();
        Assert.True(problem!.Errors.ContainsKey("feedUrl"));
        Assert.Equal(0, await factory.WithDbAsync(db => db.AutodeskFeedSources.CountAsync()));
    }

    [Fact]
    public async Task Accepts_a_public_feed_normalizes_products_and_rejects_duplicates()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();
        var body = new { name = "Civil blog", feedUrl = "https://civil.example.com/feed", kind = "rssatom", defaultProductsCsv = "civil 3d, autocad", defaultTagsCsv = "Tips" };

        var created = await client.PostAsJsonAsync("/api/autodesk/sources", body);
        var duplicate = await client.PostAsJsonAsync("/api/autodesk/sources", body);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var source = await created.Content.ReadFromJsonAsync<AutodeskSourceDto>();
        Assert.Equal("Civil 3D,AutoCAD", source!.DefaultProductsCsv);
        Assert.Equal(FeedSourceKinds.RssAtom, source.Kind);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
    }

    [Theory]
    [InlineData("", "https://ok.example.com/feed", "RssAtom", "", "name")]
    [InlineData("Feed", "https://ok.example.com/feed", "Podcast", "", "kind")]
    [InlineData("Feed", "https://ok.example.com/feed", "RssAtom", "Revit,Maya", "defaultProductsCsv")]
    public async Task Rejects_invalid_fields(string name, string url, string kind, string products, string field)
    {
        await using var factory = CreateFactory();

        var response = await factory.CreateClient().PostAsJsonAsync("/api/autodesk/sources",
            new { name, feedUrl = url, kind, defaultProductsCsv = products, defaultTagsCsv = "" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ValidationProblemDetails>();
        Assert.True(problem!.Errors.ContainsKey(field));
    }

    [Fact]
    public async Task Snippet_crud_with_filters_and_validation()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();

        var lisp = await client.PostAsJsonAsync("/api/autodesk/snippets", new { title = "Layer list", language = "LISP", code = "(tblnext \"LAYER\")", products = new[] { "autocad" }, versions = new[] { "2025" }, notes = "" });
        var cs = await client.PostAsJsonAsync("/api/autodesk/snippets", new { title = "Collector", language = "csharp", code = "var c = new FilteredElementCollector(doc);", products = new[] { "Revit" }, versions = Array.Empty<string>(), notes = "From blog" });
        var invalid = await client.PostAsJsonAsync("/api/autodesk/snippets", new { title = "", language = "cobol", code = " ", products = new[] { "Maya" }, versions = new[] { "1999" } });

        Assert.Equal(HttpStatusCode.Created, lisp.StatusCode);
        Assert.Equal(HttpStatusCode.Created, cs.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var errors = (await invalid.Content.ReadFromJsonAsync<ValidationProblemDetails>())!.Errors;
        Assert.Equal(["code", "language", "products", "title", "versions"], errors.Keys.Order());

        var created = (await lisp.Content.ReadFromJsonAsync<AutodeskSnippetDto>())!;
        Assert.Equal("lisp", created.Language);
        Assert.Equal(["AutoCAD"], created.Products);

        Assert.Equal(["Layer list"], (await client.GetFromJsonAsync<List<AutodeskSnippetDto>>("/api/autodesk/snippets?product=AutoCAD"))!.Select(s => s.Title));
        Assert.Equal(["Collector"], (await client.GetFromJsonAsync<List<AutodeskSnippetDto>>("/api/autodesk/snippets?language=csharp"))!.Select(s => s.Title));

        var put = await client.PutAsJsonAsync($"/api/autodesk/snippets/{created.Id}", new { title = "Layers", language = "lisp", code = "(tblsearch \"LAYER\" \"0\")", products = new[] { "AutoCAD", "Civil 3D" }, versions = new[] { "2026" }, notes = "edited" });
        var updated = (await put.Content.ReadFromJsonAsync<AutodeskSnippetDto>())!;
        Assert.Equal(("Layers", "edited"), (updated.Title, updated.Notes));
        Assert.Equal(["AutoCAD", "Civil 3D"], updated.Products);
        Assert.True(updated.UpdatedUtc >= created.UpdatedUtc);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/autodesk/snippets/{created.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/autodesk/snippets/{created.Id}")).StatusCode);
    }
}
