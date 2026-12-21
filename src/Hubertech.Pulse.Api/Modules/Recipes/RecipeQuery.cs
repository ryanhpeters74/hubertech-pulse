using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Hubertech.Pulse.Api.Modules.Recipes;

public static class RecipeSort
{
    public const string AntiSeo = "antiSeo";
    public const string Newest = "newest";
    public const string Fastest = "fastest";
    public const string Obscurity = "obscurity";

    public static readonly IReadOnlyList<string> All = [AntiSeo, Newest, Fastest, Obscurity];

    public static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value)
        ? AntiSeo
        : All.FirstOrDefault(s => s.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase));
}

public sealed record RecipeFilter(
    IReadOnlyList<string> Terms,
    IReadOnlyList<string> IncludeIngredients,
    IReadOnlyList<string> ExcludeIngredients,
    int? MaxTotalMinutes,
    bool JsonLdOnly,
    double? MinScore,
    bool SavedOnly);

/// <summary>
/// Substring filters run as parameterized <c>LIKE</c> with <c>%</c>, <c>_</c> and <c>\</c> escaped, so user input is
/// always matched literally. Ingredient filters search the stored ingredient list.
/// </summary>
public static class RecipeQuery
{
    public const int MaxTerms = 12;
    public const int MaxIngredientTokens = 20;
    public const int MaxTokenLength = 100;

    public static IReadOnlyList<string> Tokens(string? csv, int max) =>
        (csv ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length is > 0 and <= MaxTokenLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .ToList();

    public static IReadOnlyList<string> Terms(string? q) =>
        (q ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length <= MaxTokenLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxTerms)
            .ToList();

    public static string ContainsPattern(string value) =>
        "%" + value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    /// <summary>
    /// Hides recipes from Quarantined or Retired sources (bloated, tracker-heavy or rejected sites) unless the user
    /// saved them; un-quarantining the source brings them back.
    /// </summary>
    public static IQueryable<RecipeDocument> Visible(IQueryable<RecipeDocument> query) =>
        query.Where(d => d.IsSaved
            || (d.Seed!.State != SourceLifecycleState.Quarantined && d.Seed.State != SourceLifecycleState.Retired));

    public static IQueryable<RecipeDocument> Apply(IQueryable<RecipeDocument> query, RecipeFilter filter)
    {
        foreach (var term in filter.Terms)
        {
            var p = ContainsPattern(term);
            query = query.Where(d => EF.Functions.Like(d.Title, p, "\\")
                || EF.Functions.Like(d.IngredientsJson, p, "\\")
                || EF.Functions.Like(d.SourceDomain, p, "\\")
                || (d.Author != null && EF.Functions.Like(d.Author, p, "\\")));
        }
        foreach (var ingredient in filter.IncludeIngredients)
        {
            var p = ContainsPattern(ingredient);
            query = query.Where(d => EF.Functions.Like(d.IngredientsJson, p, "\\"));
        }
        foreach (var ingredient in filter.ExcludeIngredients)
        {
            var p = ContainsPattern(ingredient);
            query = query.Where(d => !EF.Functions.Like(d.IngredientsJson, p, "\\"));
        }
        if (filter.MaxTotalMinutes is { } max)
        {
            query = query.Where(d => d.TotalMinutes != null && d.TotalMinutes <= max);
        }
        if (filter.JsonLdOnly)
        {
            query = query.Where(d => d.HasStructuredJsonLd);
        }
        if (filter.MinScore is { } min)
        {
            query = query.Where(d => d.AntiSeoScore >= min);
        }
        if (filter.SavedOnly)
        {
            query = query.Where(d => d.IsSaved);
        }
        return query;
    }

    public static IQueryable<RecipeDocument> Sort(IQueryable<RecipeDocument> query, string sort, PulseDbContext db) => sort switch
    {
        RecipeSort.Newest => query.OrderByDescending(d => d.PublishedUtc ?? d.CrawledUtc).ThenByDescending(d => d.AntiSeoScore).ThenBy(d => d.Id),
        RecipeSort.Fastest => query.OrderBy(d => d.TotalMinutes == null).ThenBy(d => d.TotalMinutes).ThenByDescending(d => d.AntiSeoScore).ThenBy(d => d.Id),
        RecipeSort.Obscurity => query
            .OrderBy(d => db.RecipeDocuments.Count(x => x.SourceDomain == d.SourceDomain))
            .ThenByDescending(d => d.AntiSeoScore).ThenBy(d => d.Id),
        _ => query.OrderByDescending(d => d.AntiSeoScore).ThenByDescending(d => d.CrawledUtc).ThenBy(d => d.Id),
    };
}
