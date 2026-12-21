using Hubertech.Pulse.Api.Persistence;
using Hubertech.Pulse.Api.Modules;
using Microsoft.EntityFrameworkCore;

namespace Hubertech.Pulse.Api.Endpoints;

public sealed record DatabaseHealthDto(string Provider, string Status);

public sealed record HealthResponseDto(string Status, DatabaseHealthDto Database, DateTimeOffset ServerTimeUtc);

public static class ShellEndpoints
{
    public const int DefaultSearchLimit = 20;

    public static IEndpointRouteBuilder MapShellEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", GetHealthAsync)
            .WithName("GetHealth")
            .WithTags("Shell")
            .Produces<HealthResponseDto>();

        var api = app.MapGroup("/api").WithTags("Shell");

        api.MapGet("/dashboard/summary", (DashboardAggregator aggregator, CancellationToken ct) =>
                aggregator.GetSummaryAsync(ct))
            .WithName("GetDashboardSummary")
            .WithSummary("Aggregates summary tiles from every registered dashboard module.");

        api.MapGet("/search", (string? q, int? limit, DashboardAggregator aggregator, CancellationToken ct) =>
                aggregator.SearchAsync(q, limit ?? DefaultSearchLimit, ct))
            .WithName("GlobalSearch")
            .WithSummary("Searches every registered module and returns normalized hits for the command palette.");

        // Unknown API routes must 404 as JSON rather than falling through to the SPA's index.html.
        api.MapFallback(() => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found"))
            .ExcludeFromDescription();

        return app;
    }

    private static async Task<HealthResponseDto> GetHealthAsync(
        PulseDbContext db, TimeProvider timeProvider, ILoggerFactory loggers, CancellationToken ct)
    {
        bool connected;
        try
        {
            connected = await db.Database.CanConnectAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            loggers.CreateLogger("Health").LogWarning(ex, "SQLite connectivity check failed");
            connected = false;
        }

        return new HealthResponseDto(
            connected ? "Healthy" : "Degraded",
            new DatabaseHealthDto("SQLite", connected ? "Connected" : "Unavailable"),
            timeProvider.GetUtcNow());
    }
}
