using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Hubertech.Pulse.Api.Modules.Recipes;

/// <summary>What a source's stored recipes add up to.</summary>
public sealed record RecipeSourceStats(int Count, double AverageScore, double BestScore, double AverageTrackerHits);

/// <summary>
/// Lifecycle rules for recipe sources, on top of the shared <see cref="BackoffPolicy"/> (failures → Stale →
/// Quarantined → Retired):
/// <list type="bullet">
/// <item>A Candidate becomes Active once one of its recipes scores at least <c>MinAntiSeoScoreToAdmit</c>; a candidate
/// that is readable but yields nothing that clean is retired.</item>
/// <item>An Active or Stale source is quarantined when its average score falls below the admission bar minus
/// <see cref="QuarantineMargin"/>, or when its pages average <see cref="TrackerSpikeThreshold"/> or more tracker hits.</item>
/// <item><see cref="RecipeSeed.UserPinned"/> sources are never quarantined or retired automatically.</item>
/// </list>
/// </summary>
public static class RecipeSourceHealth
{
    public const double QuarantineMargin = 10;

    /// <summary>Mean ad/analytics tracker hits per recipe page that marks a tracker-heavy site.</summary>
    public const double TrackerSpikeThreshold = 3;

    /// <summary>Lowercase host without <c>www.</c>, matching <see cref="RecipeDocument.SourceDomain"/>; null for a bad URL.</summary>
    public static string? DomainOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? RecipeExtractor.SourceDomainOf(uri) : null;

    public static async Task<Dictionary<Guid, RecipeSourceStats>> LoadStatsAsync(PulseDbContext db, Guid? seedId, CancellationToken ct)
    {
        var documents = db.RecipeDocuments.AsNoTracking();
        if (seedId is { } id)
        {
            documents = documents.Where(d => d.SeedId == id);
        }
        var rows = await documents
            .GroupBy(d => d.SeedId)
            .Select(g => new
            {
                SeedId = g.Key,
                Count = g.Count(),
                Average = g.Average(d => d.AntiSeoScore),
                Best = g.Max(d => d.AntiSeoScore),
                Trackers = g.Average(d => (double)d.TrackerHeuristicHits),
            })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.SeedId, r => new RecipeSourceStats(r.Count, r.Average, r.Best, r.Trackers));
    }

    public static void ApplyStats(RecipeSeed seed, RecipeSourceStats? stats)
    {
        seed.RecipesYielded = stats?.Count ?? 0;
        seed.AvgAntiSeoScore = stats is null ? 0 : Math.Round(stats.AverageScore, 1);
    }

    /// <summary>
    /// Records a crawl that read the source. Returns the reason when a candidate is turned away.
    /// A manual crawl never revives a source the system or the user set aside (Quarantined/Retired).
    /// </summary>
    public static string? RecordReadableCrawl(RecipeSeed seed, RecipeSourceStats? stats, double minAdmit, DateTimeOffset now)
    {
        if (seed.State == SourceLifecycleState.Candidate && (stats?.BestScore ?? 0) < minAdmit)
        {
            var reason = stats is null
                ? "No recipe was found on this candidate source."
                : $"No recipe met the anti-SEO bar of {minAdmit:0} (best {stats.BestScore:0}).";
            BackoffPolicy.RecordFailure(seed, now, 200, reason, contentDrift: true);
            return reason;
        }

        var (state, changed) = (seed.State, seed.StateChangedUtc);
        BackoffPolicy.RecordSuccess(seed, now, httpStatus: 200, enforceQuality: false);
        if (state is SourceLifecycleState.Quarantined or SourceLifecycleState.Retired)
        {
            (seed.State, seed.StateChangedUtc) = (state, changed);
        }
        return null;
    }

    /// <summary>Why the source should be quarantined, or null when it is fine (or has no recipes to judge).</summary>
    public static string? QuarantineReason(RecipeSourceStats? stats, double minAdmit)
    {
        if (stats is null || stats.Count == 0)
        {
            return null;
        }
        var floor = minAdmit - QuarantineMargin;
        if (stats.AverageScore < floor)
        {
            return $"Quarantined: average anti-SEO score {stats.AverageScore:0} is below {floor:0}.";
        }
        if (stats.AverageTrackerHits >= TrackerSpikeThreshold)
        {
            return $"Quarantined: tracker-heavy ({stats.AverageTrackerHits:0.#} ad/analytics hits per page).";
        }
        return null;
    }

    /// <summary>Moves an Active/Stale source to Quarantined. False for pinned sources and for other states.</summary>
    public static bool Quarantine(RecipeSeed seed, string reason, DateTimeOffset now)
    {
        if (seed.UserPinned || seed.State is not (SourceLifecycleState.Active or SourceLifecycleState.Stale))
        {
            return false;
        }
        seed.State = SourceLifecycleState.Quarantined;
        seed.StateChangedUtc = now;
        seed.NextRetryUtc = null;
        seed.LastError = reason;
        return true;
    }

    /// <summary>User override from the Sources &amp; Health drawer.</summary>
    public static void SetState(RecipeSeed seed, SourceLifecycleState state, DateTimeOffset now)
    {
        if (seed.State != state)
        {
            seed.State = state;
            seed.StateChangedUtc = now;
        }
        if (state == SourceLifecycleState.Active)
        {
            seed.ConsecutiveFailures = 0;
            seed.NextRetryUtc = null;
            seed.LastError = null;
        }
    }
}
