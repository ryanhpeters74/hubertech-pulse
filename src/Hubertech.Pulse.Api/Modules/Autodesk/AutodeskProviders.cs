using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

public sealed record ProductCountDto(string Product, int Unread);

public sealed record AutodeskStatsDto(
    int Unread,
    int Bookmarked,
    int ActiveSources,
    int TotalSources,
    int SourcesWithErrors,
    DateTimeOffset? LastSyncUtc,
    IReadOnlyList<ProductCountDto> ProductUnread);

public sealed class AutodeskStatsService(PulseDbContext db, IOptions<AutodeskPulseOptions> options)
{
    public async Task<AutodeskStatsDto> GetStatsAsync(CancellationToken ct)
    {
        var unread = await db.AutodeskItems.CountAsync(i => !i.IsRead, ct);
        var bookmarked = await db.AutodeskItems.CountAsync(i => i.IsBookmarked, ct);
        var activeSources = await db.AutodeskFeedSources.CountAsync(
            s => s.IsEnabled && (s.State == SourceLifecycleState.Active || s.State == SourceLifecycleState.Stale), ct);
        var totalSources = await db.AutodeskFeedSources.CountAsync(ct);
        var withErrors = await db.AutodeskFeedSources.CountAsync(
            s => s.IsEnabled && s.LastError != null && (s.State == SourceLifecycleState.Active || s.State == SourceLifecycleState.Stale), ct);
        var lastSync = await db.AutodeskFeedSources.MaxAsync(s => s.LastSyncedUtc, ct);

        var perProduct = new List<ProductCountDto>();
        foreach (var product in options.Value.Products)
        {
            var count = await db.AutodeskItems
                .Where(i => !i.IsRead)
                .Where(AutodeskItemFilter.CsvContainsAny<AutodeskPulseItem>(i => i.DetectedProductsCsv, [product]))
                .CountAsync(ct);
            perProduct.Add(new ProductCountDto(product, count));
        }

        return new AutodeskStatsDto(unread, bookmarked, activeSources, totalSources, withErrors, lastSync, perProduct);
    }
}

public sealed class AutodeskPulseDashboardProvider(AutodeskStatsService stats, TimeProvider timeProvider) : IDashboardModuleSummaryProvider
{
    public string ModuleKey => "autodesk";
    public string DisplayName => "Autodesk";
    public string RoutePath => "/autodesk";

    public async Task<ModuleSummaryDto> GetSummaryAsync(CancellationToken ct)
    {
        var s = await stats.GetStatsAsync(ct);

        var headline = s.TotalSources == 0
            ? "No feeds yet. Add a feed to start collecting Autodesk developer news."
            : $"{s.Unread} unread across {s.ActiveSources} active {(s.ActiveSources == 1 ? "feed" : "feeds")}"
              + (s.LastSyncUtc is { } last ? $", last synced {last:yyyy-MM-dd HH:mm} UTC" : ", not synced yet");

        List<ModuleMetricDto> metrics =
        [
            new("Unread", s.Unread.ToString()),
            new("Bookmarked", s.Bookmarked.ToString()),
            new("Active feeds", s.ActiveSources.ToString()),
            .. s.ProductUnread.Where(p => p.Unread > 0).Select(p => new ModuleMetricDto($"{p.Product} unread", p.Unread.ToString())),
        ];

        return new ModuleSummaryDto(
            ModuleKey, DisplayName, RoutePath,
            s.SourcesWithErrors > 0 ? ModuleSummaryStatus.Warning : ModuleSummaryStatus.Ok,
            s.SourcesWithErrors > 0 ? $"{headline}. {s.SourcesWithErrors} feed(s) reported errors." : headline,
            metrics,
            s.LastSyncUtc ?? timeProvider.GetUtcNow());
    }
}

public sealed class AutodeskPulseSearchProvider(PulseDbContext db) : ISearchProvider
{
    public string ModuleKey => "autodesk";

    public async Task<IReadOnlyList<GlobalSearchHitDto>> SearchAsync(string query, int limit, CancellationToken ct)
    {
        if (AutodeskFts.BuildMatchQuery(query) is not { } match)
        {
            return [];
        }

        var ids = AutodeskFts.MatchingItemIds(db, match);
        var items = await db.AutodeskItems
            .Where(i => ids.Contains(i.Id))
            .OrderByDescending(i => i.PublishedUtc ?? i.FetchedUtc)
            .Take(limit)
            .Select(i => new { i.Title, i.Url, i.DetectedProductsCsv, SourceName = i.FeedSource!.Name, i.IsRead })
            .ToListAsync(ct);

        return items.Select(i => new GlobalSearchHitDto(
                ModuleKey,
                i.Title,
                $"{i.SourceName}{(i.IsRead ? string.Empty : " · Unread")}",
                RoutePath: null,
                ExternalUrl: i.Url,
                Badge: Csv.Split(i.DetectedProductsCsv).FirstOrDefault() ?? "Autodesk"))
            .ToList();
    }
}
