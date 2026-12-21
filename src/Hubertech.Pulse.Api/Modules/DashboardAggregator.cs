namespace Hubertech.Pulse.Api.Modules;

/// <summary>
/// Fans out to every registered module provider. A failing provider never takes the whole
/// dashboard or search down: it is logged and surfaced as an error tile (summary) or skipped (search).
/// </summary>
public sealed class DashboardAggregator(
    IEnumerable<IDashboardModuleSummaryProvider> summaryProviders,
    IEnumerable<ISearchProvider> searchProviders,
    TimeProvider timeProvider,
    ILogger<DashboardAggregator> logger)
{
    public const int MaxSearchLimit = 50;
    public const int MaxQueryLength = 200;

    public async Task<DashboardSummaryDto> GetSummaryAsync(CancellationToken ct)
    {
        var providers = summaryProviders.ToList();
        var tiles = await Task.WhenAll(providers.Select(p => GetTileAsync(p, ct)));

        return new DashboardSummaryDto(
            timeProvider.GetUtcNow(),
            tiles.Length,
            tiles.OrderBy(t => t.DisplayName, StringComparer.OrdinalIgnoreCase).ToList());
    }

    public async Task<GlobalSearchResponseDto> SearchAsync(string? query, int limit, CancellationToken ct)
    {
        var normalized = (query ?? string.Empty).Trim();
        if (normalized.Length > MaxQueryLength)
        {
            normalized = normalized[..MaxQueryLength];
        }

        if (normalized.Length == 0)
        {
            return new GlobalSearchResponseDto(normalized, 0, []);
        }

        var cappedLimit = Math.Clamp(limit, 1, MaxSearchLimit);
        var providers = searchProviders.ToList();
        var perProvider = await Task.WhenAll(providers.Select(p => SearchProviderAsync(p, normalized, cappedLimit, ct)));

        // Round-robin interleave so a single chatty module cannot crowd out the others.
        var merged = new List<GlobalSearchHitDto>(cappedLimit);
        for (var i = 0; merged.Count < cappedLimit; i++)
        {
            var added = false;
            foreach (var hits in perProvider)
            {
                if (i < hits.Count && merged.Count < cappedLimit)
                {
                    merged.Add(hits[i]);
                    added = true;
                }
            }

            if (!added)
            {
                break;
            }
        }

        return new GlobalSearchResponseDto(normalized, merged.Count, merged);
    }

    private async Task<ModuleSummaryDto> GetTileAsync(IDashboardModuleSummaryProvider provider, CancellationToken ct)
    {
        try
        {
            var tile = await provider.GetSummaryAsync(ct);
            // The provider's identity is authoritative for routing, regardless of what the DTO says.
            return tile with
            {
                ModuleKey = provider.ModuleKey,
                DisplayName = provider.DisplayName,
                RoutePath = provider.RoutePath,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Dashboard summary provider {ModuleKey} failed", provider.ModuleKey);
            return new ModuleSummaryDto(
                provider.ModuleKey,
                provider.DisplayName,
                provider.RoutePath,
                ModuleSummaryStatus.Error,
                "Summary unavailable",
                [],
                timeProvider.GetUtcNow());
        }
    }

    private async Task<IReadOnlyList<GlobalSearchHitDto>> SearchProviderAsync(
        ISearchProvider provider, string query, int limit, CancellationToken ct)
    {
        try
        {
            var hits = await provider.SearchAsync(query, limit, ct);
            return hits
                .Take(limit)
                .Select(h => h with { ModuleKey = provider.ModuleKey })
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Search provider {ModuleKey} failed", provider.ModuleKey);
            return [];
        }
    }
}
