using System.Globalization;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Recipes;

public sealed record RecipeStatsDto(
    int TotalRecipes, int SavedRecipes, int Seeds, int ActiveSeeds, int SeedsWithErrors, int Domains,
    DateTimeOffset? LastCrawlUtc, double CrawlIntervalHours, IReadOnlyList<CrawlStatusDto> ActiveCrawls,
    int CandidateSeeds, int QuarantinedSeeds);

public sealed class RecipeStatsService(PulseDbContext db, RecipeCrawlService crawler, IOptions<DeepRecipesOptions> options)
{
    public async Task<RecipeStatsDto> GetStatsAsync(CancellationToken ct)
    {
        // Recipes hidden with a quarantined/retired source are not counted (matches the list).
        var visible = RecipeQuery.Visible(db.RecipeDocuments.AsNoTracking());
        var total = await visible.CountAsync(ct);
        var saved = await db.RecipeDocuments.CountAsync(d => d.IsSaved, ct);
        var domains = await visible.Select(d => d.SourceDomain).Distinct().CountAsync(ct);
        var seeds = await db.RecipeSeeds.AsNoTracking()
            .Select(s => new { s.IsEnabled, HasError = s.LastError != null, s.LastCrawledUtc, s.State })
            .ToListAsync(ct);
        // Retired sources are history; candidates are on trial and their rejections are not the user's problem.
        var tracked = seeds.Where(s => s.State is SourceLifecycleState.Active or SourceLifecycleState.Stale).ToList();

        return new RecipeStatsDto(
            total, saved, seeds.Count(s => s.State != SourceLifecycleState.Retired), tracked.Count(s => s.IsEnabled),
            tracked.Count(s => s.IsEnabled && s.HasError), domains,
            seeds.Max(s => s.LastCrawledUtc), options.Value.CrawlIntervalHours, crawler.GetActiveCrawls(),
            seeds.Count(s => s.State == SourceLifecycleState.Candidate),
            seeds.Count(s => s.State == SourceLifecycleState.Quarantined));
    }
}

public sealed class DeepRecipesDashboardProvider(RecipeStatsService stats) : IDashboardModuleSummaryProvider
{
    public string ModuleKey => "recipes";
    public string DisplayName => "Recipes";
    public string RoutePath => "/recipes";

    public async Task<ModuleSummaryDto> GetSummaryAsync(CancellationToken ct)
    {
        var s = await stats.GetStatsAsync(ct);
        var crawl = s.ActiveCrawls.FirstOrDefault();
        var headline = crawl is not null
            ? $"Crawling {crawl.SeedName}: {crawl.PagesProcessed} of {crawl.PagesLimit} pages"
            : s.TotalRecipes == 0
                ? "No recipes yet. Discovery finds clean recipe sites on its own; Discover More starts it now."
                : $"{s.TotalRecipes} recipes from {s.Domains} {(s.Domains == 1 ? "site" : "sites")}";

        return new ModuleSummaryDto(
            ModuleKey, DisplayName, RoutePath,
            s.SeedsWithErrors > 0 ? ModuleSummaryStatus.Warning : ModuleSummaryStatus.Ok,
            headline,
            [
                new("Recipes", s.TotalRecipes.ToString(CultureInfo.InvariantCulture)),
                new("Saved", s.SavedRecipes.ToString(CultureInfo.InvariantCulture)),
                new("Active sources", s.ActiveSeeds.ToString(CultureInfo.InvariantCulture)),
                new("Crawl", s.ActiveCrawls.Count == 0 ? "Idle" : $"{s.ActiveCrawls.Count} running"),
                new("Last crawl", s.LastCrawlUtc?.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "Never",
                    s.LastCrawlUtc is null ? null : "UTC"),
            ],
            s.LastCrawlUtc ?? DateTimeOffset.UtcNow);
    }
}

public sealed class DeepRecipesSearchProvider(PulseDbContext db) : ISearchProvider
{
    public string ModuleKey => "recipes";

    public async Task<IReadOnlyList<GlobalSearchHitDto>> SearchAsync(string query, int limit, CancellationToken ct)
    {
        var terms = RecipeQuery.Terms(query);
        if (terms.Count == 0)
        {
            return [];
        }

        var filter = new RecipeFilter(terms, [], [], null, false, null, false);
        var hits = await RecipeQuery.Apply(RecipeQuery.Visible(db.RecipeDocuments.AsNoTracking()), filter)
            .OrderByDescending(d => d.AntiSeoScore)
            .Take(limit)
            .Select(d => new { d.Id, d.Title, d.SourceDomain, d.TotalMinutes, d.AntiSeoScore })
            .ToListAsync(ct);

        return hits.Select(h => new GlobalSearchHitDto(
            ModuleKey,
            h.Title,
            h.TotalMinutes is { } minutes ? $"{h.SourceDomain} · {minutes} min" : h.SourceDomain,
            $"/recipes/{h.Id}",
            null,
            $"Score {h.AntiSeoScore.ToString("0", CultureInfo.InvariantCulture)}")).ToList();
    }
}
