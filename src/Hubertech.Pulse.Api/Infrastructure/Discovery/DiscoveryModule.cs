using Hubertech.Pulse.Api.Infrastructure.Security;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Infrastructure.Discovery;

public static class DiscoveryModule
{
    public const string ActivityRoute = "/api/system/activity";

    /// <summary>Shared discovery services. Registers no hosted service: modules own their background loops.</summary>
    public static IServiceCollection AddAutoDiscovery(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AutoDiscoveryOptions>().Bind(configuration.GetSection(AutoDiscoveryOptions.SectionName));
        services.AddSingleton<LiveActivityTracker>();

        // Redirects are followed by ResilientHttpFetcher itself; the per-call timeout is enforced there, so the
        // client timeout is only a backstop.
        services.AddHttpClient(ResilientHttpFetcher.HttpClientName, client => client.Timeout = TimeSpan.FromMinutes(5))
            .ConfigurePrimaryHttpMessageHandler(sp => ResilientHttpFetcher.CreatePrimaryHandler(sp.GetRequiredService<SafeUrlValidator>()));
        services.AddSingleton<ResilientHttpFetcher>();
        services.AddSingleton<FeedAutodiscoveryService>();
        return services;
    }

    public static IEndpointRouteBuilder MapActivityEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(ActivityRoute, (LiveActivityTracker tracker, IOptions<AutoDiscoveryOptions> options) =>
                TypedResults.Ok(tracker.Snapshot(options.Value.Enabled)))
            .WithName("GetBackgroundActivity")
            .WithTags("System")
            .WithSummary("What automatic background discovery and sync is doing right now (in-memory, not persisted).");
        return app;
    }
}
