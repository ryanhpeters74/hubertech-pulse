using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

public static class AutodeskPulseModule
{
    public static IServiceCollection AddAutodeskPulse(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AutodeskPulseOptions>()
            .Bind(configuration.GetSection(AutodeskPulseOptions.SectionName))
            .PostConfigure(o => o.ApplyDefaults());

        services.AddSingleton<AutodeskClassifier>();
        services.AddScoped<AutodeskIngestionService>();
        services.AddScoped<AutodeskStatsService>();
        services.AddScoped<IDashboardModuleSummaryProvider, AutodeskPulseDashboardProvider>();
        services.AddScoped<ISearchProvider, AutodeskPulseSearchProvider>();

        // Every feed request goes through the SSRF-guarded handler (connect-time IP checks, no proxy). Redirects
        // are followed by ResilientHttpFetcher, which re-validates each Location and reports permanent moves.
        services.AddHttpClient(AutodeskFeedSyncService.HttpClientName, client => client.Timeout = TimeSpan.FromMinutes(2))
            .ConfigurePrimaryHttpMessageHandler(sp => ResilientHttpFetcher.CreatePrimaryHandler(sp.GetRequiredService<SafeUrlValidator>()));

        services.TryAddSingleton<DiscoveryThrottle>();
        services.AddSingleton<StackExchangeSyncService>();
        services.AddSingleton<GitHubDiscoveryService>();
        services.AddSingleton<AutodeskBlogrollDiscoveryService>();
        services.AddSingleton<AutodeskFeedSyncService>();
        services.AddHostedService(sp => sp.GetRequiredService<AutodeskFeedSyncService>());
        return services;
    }

    /// <summary>
    /// Adds the built-in starter sources (<see cref="AutodeskStarterSources"/>, when <c>SeedBuiltInSources</c> is on)
    /// and the feeds listed in <c>AutodeskPulse:SeedFeeds</c> that are not stored yet. Idempotent by normalized feed
    /// URL: existing rows (their pins, state and items) are never touched. A built-in source is added only once, so
    /// one the user deleted, or whose URL was healed to a new address, is not re-added. Invalid entries are skipped.
    /// </summary>
    public static async Task EnsureAutodeskSeedFeedsAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<AutodeskPulseOptions>>().Value;
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AutodeskPulseModule));
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();

        if (options.SeedBuiltInSources)
        {
            foreach (var starter in AutodeskStarterSources.All)
            {
                var url = AutodeskSourceRegistry.Normalize(starter.FeedUrl)!;
                var marker = AutodeskSettings.BuiltInSeeded(url);
                if (await AutodeskSettings.GetAsync(db, marker, ct) is not null
                    || await AutodeskSourceRegistry.IsKnownAsync(db, url, ct))
                {
                    continue;
                }

                db.AutodeskFeedSources.Add(new AutodeskFeedSource
                {
                    Id = Guid.CreateVersion7(),
                    Name = starter.Name,
                    FeedUrl = url,
                    Kind = FeedSourceKinds.RssAtom,
                    DefaultProductsCsv = Csv.Join(Csv.Split(starter.DefaultProductsCsv).Select(p => options.CanonicalProduct(p) ?? p)),
                    DiscoveredVia = DiscoveryChannel.Seed,
                    OriginChannel = starter.Channel,
                    SiteRootUrl = AutodeskSourceRegistry.SiteRootFor(url),
                    StateChangedUtc = now,
                });
                await db.SaveChangesAsync(ct);
                await AutodeskSettings.SetAsync(db, marker, now.ToString("O", System.Globalization.CultureInfo.InvariantCulture), now, ct);
                logger.LogInformation("Added built-in Autodesk Pulse source {Name}", starter.Name);
            }
        }

        if (options.SeedFeeds.Count == 0)
        {
            return;
        }

        foreach (var seed in options.SeedFeeds)
        {
            var validation = SafeUrlValidator.ValidateSyntax(seed.FeedUrl);
            var kind = FeedSourceKinds.Normalize(seed.Kind);
            var products = Csv.Split(seed.DefaultProductsCsv).Select(options.CanonicalProduct).ToList();
            if (!validation.IsAllowed || kind is null || string.IsNullOrWhiteSpace(seed.Name) || products.Any(p => p is null))
            {
                logger.LogWarning("Skipping invalid Autodesk Pulse seed feed {Name} ({Url})", seed.Name, seed.FeedUrl);
                continue;
            }

            var url = validation.Uri!.AbsoluteUri;
            if (await db.AutodeskFeedSources.AnyAsync(s => s.FeedUrl == url, ct))
            {
                continue;
            }

            db.AutodeskFeedSources.Add(new AutodeskFeedSource
            {
                Id = Guid.CreateVersion7(),
                Name = seed.Name.Trim(),
                FeedUrl = url,
                Kind = kind,
                DefaultProductsCsv = Csv.Join(products!),
                DefaultTagsCsv = Csv.Join(Csv.Split(seed.DefaultTagsCsv)),
                DiscoveredVia = DiscoveryChannel.Seed,
                OriginChannel = AutodeskSourceRegistry.ChannelFor(kind, url),
                SiteRootUrl = AutodeskSourceRegistry.SiteRootFor(url),
                StateChangedUtc = now,
            });
            logger.LogInformation("Added Autodesk Pulse seed feed {Name}", seed.Name);
        }

        await db.SaveChangesAsync(ct);
    }
}
