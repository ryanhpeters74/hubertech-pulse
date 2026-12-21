namespace Hubertech.Pulse.Api.Modules;

/// <summary>
/// Implemented by each feature module (Autodesk, Recipes, RF, ...) to contribute a tile to the
/// dashboard overview. Register implementations as <see cref="IDashboardModuleSummaryProvider"/>
/// in DI; the shell aggregates every registration without needing to change.
/// </summary>
public interface IDashboardModuleSummaryProvider
{
    /// <summary>Stable, lowercase identifier, e.g. <c>autodesk</c>.</summary>
    string ModuleKey { get; }

    /// <summary>Human-readable module name shown on the tile.</summary>
    string DisplayName { get; }

    /// <summary>SPA route for the module, e.g. <c>/autodesk</c>.</summary>
    string RoutePath { get; }

    Task<ModuleSummaryDto> GetSummaryAsync(CancellationToken ct);
}

/// <summary>
/// Implemented by each feature module to contribute results to the global command palette.
/// </summary>
public interface ISearchProvider
{
    string ModuleKey { get; }

    Task<IReadOnlyList<GlobalSearchHitDto>> SearchAsync(string query, int limit, CancellationToken ct);
}

public static class ModuleSummaryStatus
{
    public const string Ok = "ok";
    public const string Warning = "warning";
    public const string Error = "error";
}

public sealed record ModuleMetricDto(string Label, string Value, string? Unit = null);

public sealed record ModuleSummaryDto(
    string ModuleKey,
    string DisplayName,
    string RoutePath,
    string Status,
    string Headline,
    IReadOnlyList<ModuleMetricDto> Metrics,
    DateTimeOffset UpdatedUtc);

public sealed record DashboardSummaryDto(
    DateTimeOffset GeneratedUtc,
    int ModuleCount,
    IReadOnlyList<ModuleSummaryDto> Modules);

public sealed record GlobalSearchHitDto(
    string ModuleKey,
    string Title,
    string? Subtitle,
    string? RoutePath,
    string? ExternalUrl,
    string? Badge);

public sealed record GlobalSearchResponseDto(
    string Query,
    int Total,
    IReadOnlyList<GlobalSearchHitDto> Hits);
