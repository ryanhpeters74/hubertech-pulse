using System.Net;
using System.Text;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Modules.Recipes;
using Hubertech.Pulse.Api.Persistence;
using Hubertech.Pulse.Tests.Autodesk;
using Microsoft.Extensions.DependencyInjection;

namespace Hubertech.Pulse.Tests.Recipes;

public static class RecipeTestHost
{
    public const string Site = "https://quiet-kitchen.example.com";

    /// <summary>API host whose crawler talks to <paramref name="handler"/> with no per-host delay.</summary>
    public static PulseApiFactory Create(FakeFeedHandler handler, IDictionary<string, string?>? settings = null, Action<IServiceCollection>? configure = null) => new()
    {
        Settings = settings ?? new Dictionary<string, string?>(),
        ConfigureServices = services =>
        {
            services.AddHttpClient(RecipeFetcher.PageClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddHttpClient(RecipeFetcher.RobotsClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddHttpClient(ResilientHttpFetcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddSingleton(new HostRequestThrottle(TimeProvider.System, TimeSpan.Zero));
            configure?.Invoke(services);
        },
    };

    /// <summary>DNS stub: <c>*.private.test</c> resolves to RFC 1918 space, everything else to a public address.</summary>
    public static void FakeDns(IServiceCollection services) => services.AddSingleton(new SafeUrlValidator((host, _) => Task.FromResult(
        host.EndsWith(".private.test", StringComparison.OrdinalIgnoreCase)
            ? new[] { IPAddress.Parse("10.0.0.7") }
            : new[] { IPAddress.Parse("93.184.215.14") })));

    public static FakeFeedHandler RespondHtml(this FakeFeedHandler handler, string url, string html) => handler.Respond(url, _ =>
        new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") });

    public static async Task<Guid> AddSeedAsync(this PulseApiFactory factory, string url, string kind, int maxPages = 25, string name = "Test seed")
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var seed = new RecipeSeed { Id = Guid.CreateVersion7(), Name = name, Url = new Uri(url).AbsoluteUri, Kind = kind, MaxPagesPerCrawl = maxPages, DomainHost = RecipeSourceHealth.DomainOf(url) };
        db.RecipeSeeds.Add(seed);
        await db.SaveChangesAsync();
        return seed.Id;
    }

    public static RecipeCrawlService Crawler(this PulseApiFactory factory) => factory.Services.GetRequiredService<RecipeCrawlService>();

    public static async Task<RecipeCrawlResultDto> CrawlAsync(this PulseApiFactory factory, Guid seedId)
    {
        var (outcome, completion) = await factory.Crawler().StartCrawlAsync(seedId, CancellationToken.None);
        Assert.Equal(CrawlStartOutcome.Started, outcome);
        return await completion!.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public static string Sitemap(params string[] urls) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">"
        + string.Concat(urls.Select(u => $"<url><loc>{u}</loc></url>"))
        + "</urlset>";

    /// <summary>A lean recipe page with JSON-LD.</summary>
    public static string CleanRecipe(string name, string[] ingredients, int totalMinutes = 25) => $$"""
        <!doctype html><html><head><title>{{name}}</title>
        <script type="application/ld+json">
        {"@context":"https://schema.org","@type":"Recipe","name":"{{name}}","totalTime":"PT{{totalMinutes}}M",
         "recipeIngredient":[{{string.Join(",", ingredients.Select(i => $"\"{i}\""))}}],
         "recipeInstructions":[{"@type":"HowToStep","text":"Prep everything."},{"@type":"HowToStep","text":"Cook it."},{"@type":"HowToStep","text":"Serve."}]}
        </script></head>
        <body><h1>{{name}}</h1><h2>Ingredients</h2><ul>{{string.Concat(ingredients.Select(i => $"<li>{i}</li>"))}}</ul>
        <h2>Instructions</h2><ol><li>Prep everything.</li><li>Cook it.</li><li>Serve.</li></ol></body></html>
        """;

    /// <summary>A recipe buried under ad scripts, trackers, outbound links and a long life story.</summary>
    public static string BloatedRecipe(string name, string[] ingredients)
    {
        var sb = new StringBuilder("<!doctype html><html><head><title>").Append(name).Append("</title>");
        foreach (var tracker in new[] { "googlesyndication.com/pagead/js/adsbygoogle.js", "securepubads.g.doubleclick.net/tag/js/gpt.js",
                     "scripts.mediavine.com/tags/site.js", "ads.adthrive.com/sites/x/ads.min.js", "cdn.taboola.com/libtrc/loader.js",
                     "widgets.outbrain.com/outbrain.js", "www.googletagmanager.com/gtm.js" })
        {
            sb.Append("<script async src=\"https://").Append(tracker).Append("\"></script>");
        }
        for (var i = 0; i < 45; i++) sb.Append("<script>window.x").Append(i).Append("=1;</script>");
        sb.Append("</head><body><div class=\"post\">");
        for (var i = 0; i < 30; i++)
        {
            sb.Append("<p>When I was a child my grandmother would gather the whole family every single autumn evening and tell long stories about the old farm, the orchard and the dog. ")
              .Append("<a href=\"https://shop").Append(i).Append(".example.net/affiliate\">buy</a></p>");
        }
        for (var i = 0; i < 120; i++) sb.Append("<a href=\"https://partner").Append(i).Append(".example.org/\">partner</a>");
        sb.Append("<h2>Ingredients</h2><ul>").Append(string.Concat(ingredients.Select(i => $"<li>{i}</li>"))).Append("</ul>")
          .Append("<h2>Directions</h2><ol><li>Mix.</li><li>Bake.</li><li>Serve.</li></ol></div></body></html>");
        return sb.ToString();
    }
}
