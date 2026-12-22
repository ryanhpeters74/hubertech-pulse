using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Recipes;

public static class DeepRecipesModule
{
    public static IServiceCollection AddDeepRecipes(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<DeepRecipesOptions>()
            .Bind(configuration.GetSection(DeepRecipesOptions.SectionName))
            .PostConfigure(o => o.Normalize());

        services.AddSingleton(sp => new HostRequestThrottle(sp.GetRequiredService<TimeProvider>(), HostRequestThrottle.DefaultSpacing));
        services.AddSingleton<RecipeFetcher>();
        services.AddSingleton<RobotsTxtChecker>();

        // Both crawler clients go through the SSRF-guarded handler (connect-time IP checks on every hop, no proxy).
        services.AddHttpClient(RecipeFetcher.PageClientName, client =>
            {
                client.Timeout = RecipeCrawlService.PageTimeout;
                client.MaxResponseContentBufferSize = RecipeCrawlService.MaxPageBytes;
            })
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SafeUrlValidator>().CreateHandler());
        services.AddHttpClient(RecipeFetcher.RobotsClientName, client =>
            {
                client.Timeout = RobotsTxtChecker.Timeout;
                client.MaxResponseContentBufferSize = RobotsTxtChecker.MaxBytes;
            })
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SafeUrlValidator>().CreateHandler());

        services.AddSingleton<RecipeCrawlService>();
        services.AddHostedService(sp => sp.GetRequiredService<RecipeCrawlService>());

        // Web discovery: Marginalia goes through ResilientHttpFetcher (registered by the discovery module).
        services.TryAddSingleton<DiscoveryThrottle>();
        services.AddSingleton<MarginaliaDiscoveryService>();
        services.AddSingleton<WibyDiscoveryService>();
        services.AddSingleton<RecipeDiscoveryOrchestrator>();
        services.AddHostedService(sp => sp.GetRequiredService<RecipeDiscoveryOrchestrator>());

        services.AddScoped<RecipeStatsService>();
        services.AddScoped<IDashboardModuleSummaryProvider, DeepRecipesDashboardProvider>();
        services.AddScoped<ISearchProvider, DeepRecipesSearchProvider>();
        return services;
    }

    /// <summary>
    /// Adds the built-in starter feeds (<see cref="RecipeStarterSources"/>, when <c>SeedBuiltInSources</c> is on) and the
    /// seeds listed in <c>DeepRecipes:SeedSources</c> (empty by default) that are not stored yet. A built-in feed is
    /// added only once, so one the user deleted is not re-added. Only syntax is checked here, so startup makes no
    /// network request; the crawler's handler still blocks private addresses.
    /// (Sources stored before <see cref="RecipeSeed.DomainHost"/> existed get it at the start of the next discovery run.)
    /// </summary>
    public static async Task EnsureRecipeSeedSourcesAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<DeepRecipesOptions>>().Value;
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DeepRecipesModule));

        if (options.SeedBuiltInSources)
        {
            var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();
            foreach (var starter in RecipeStarterSources.All)
            {
                var url = SafeUrlValidator.ValidateSyntax(starter.Url).Uri!.AbsoluteUri;
                var marker = RecipeStarterSources.SeededMarker(url);
                if (await AutodeskSettings.GetAsync(db, marker, ct) is not null)
                {
                    continue;
                }
                if (!await db.RecipeSeeds.AnyAsync(s => s.Url == url, ct))
                {
                    db.RecipeSeeds.Add(new RecipeSeed
                    {
                        Id = Guid.CreateVersion7(),
                        Name = starter.Name,
                        Url = url,
                        Kind = starter.Kind,
                        DiscoveredVia = DiscoveryChannel.Seed,
                        DomainHost = RecipeSourceHealth.DomainOf(url),
                    });
                    await db.SaveChangesAsync(ct);
                    logger.LogInformation("Added built-in recipe source {Name}", starter.Name);
                }
                await AutodeskSettings.SetAsync(db, marker, now.ToString("O", System.Globalization.CultureInfo.InvariantCulture), now, ct);
            }
        }

        if (options.SeedSources.Count == 0)
        {
            return;
        }

        foreach (var source in options.SeedSources)
        {
            var validation = SafeUrlValidator.ValidateSyntax(source.Url);
            var kind = RecipeSeedKinds.Normalize(source.Kind);
            if (!validation.IsAllowed || kind is null || string.IsNullOrWhiteSpace(source.Name)
                || source.MaxPagesPerCrawl is < 1 or > RecipeSeed.MaxPagesHardCap)
            {
                logger.LogWarning("Skipping invalid DeepRecipes seed {Name} ({Url})", source.Name, source.Url);
                continue;
            }

            var url = validation.Uri!.AbsoluteUri;
            if (await db.RecipeSeeds.AnyAsync(s => s.Url == url, ct))
            {
                continue;
            }
            db.RecipeSeeds.Add(new RecipeSeed
            {
                Id = Guid.CreateVersion7(),
                Name = source.Name.Trim(),
                Url = url,
                Kind = kind,
                MaxPagesPerCrawl = source.MaxPagesPerCrawl,
                DomainHost = RecipeSourceHealth.DomainOf(url),
            });
        }
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Built-in recipe sources added once each on startup (<c>DeepRecipes:SeedBuiltInSources</c>), so recipes appear on a first
/// run even when Marginalia's shared key is rate limited. Each was checked to serve its feed, allow crawling in
/// robots.txt and score above the anti-SEO quarantine floor (few scripts, no trackers). They follow the normal health rules like any other source.
/// </summary>
public static class RecipeStarterSources
{
    public static readonly IReadOnlyList<(string Name, string Url, string Kind)> All =
    [
        ("Public Domain Recipes", "https://publicdomainrecipes.com/index.xml", RecipeSeedKinds.RssAtom),
        ("based.cooking", "https://based.cooking/sitemap.xml", RecipeSeedKinds.Sitemap),
        ("Zero Waste Chef", "https://zerowastechef.com/feed/", RecipeSeedKinds.RssAtom),
    ];

    /// <summary>A built-in feed that was already added once (so deleting it sticks).</summary>
    public static string SeededMarker(string url) => $"recipes.builtin-seeded:{url}";
}
