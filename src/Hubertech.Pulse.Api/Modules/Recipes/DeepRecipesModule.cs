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
        services.AddSingleton<RecipeDiscoveryOrchestrator>();
        services.AddHostedService(sp => sp.GetRequiredService<RecipeDiscoveryOrchestrator>());

        services.AddScoped<RecipeStatsService>();
        services.AddScoped<IDashboardModuleSummaryProvider, DeepRecipesDashboardProvider>();
        services.AddScoped<ISearchProvider, DeepRecipesSearchProvider>();
        return services;
    }

    /// <summary>
    /// Adds seeds listed in <c>DeepRecipes:SeedSources</c> (empty by default) that are not stored yet. Only syntax is
    /// checked here, so startup makes no network request; the crawler's handler still blocks private addresses.
    /// (Sources stored before <see cref="RecipeSeed.DomainHost"/> existed get it at the start of the next discovery run.)
    /// </summary>
    public static async Task EnsureRecipeSeedSourcesAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<DeepRecipesOptions>>().Value;
        if (options.SeedSources.Count == 0)
        {
            return;
        }

        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DeepRecipesModule));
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
