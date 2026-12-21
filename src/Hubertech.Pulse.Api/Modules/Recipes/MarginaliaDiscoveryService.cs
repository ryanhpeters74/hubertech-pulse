using System.Text.Json;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Recipes;

public sealed record MarginaliaResult(string Url, string Title, string? Description);

/// <summary>One search: the query and page asked for, what came back, and whether the API was rate limiting.</summary>
public sealed record MarginaliaSearchOutcome(
    string Query, int Page, IReadOnlyList<MarginaliaResult> Results, bool Succeeded, bool RateLimited, int? StatusCode,
    string? Error, int Attempts);

/// <summary>
/// Client for the Marginalia Search API (<c>GET {BaseUrl}/search</c>), an independent search engine that favours
/// small, non-commercial sites. Requests go through <see cref="ResilientHttpFetcher"/> (SSRF checks, size and time
/// limits); the <c>API-Key</c> header is sent to the API host only.
/// <para>HTTP 429 or 503 means the key's rate-limit pool is exhausted (common with the shared <c>public</c> key): the
/// request is retried after 500 ms and 1 s (3 attempts in all), then reported as <see cref="MarginaliaSearchOutcome.RateLimited"/>.</para>
/// </summary>
public sealed class MarginaliaDiscoveryService(
    ResilientHttpFetcher fetcher,
    DiscoveryThrottle throttle,
    IOptions<DeepRecipesOptions> options,
    TimeProvider timeProvider,
    ILogger<MarginaliaDiscoveryService> logger)
{
    public const int MaxAttempts = 3;
    public const int MaxPage = 100;
    public const long MaxResponseBytes = 1024 * 1024;

    /// <summary>Waits before attempt 2 and attempt 3. The 2 s step of the schedule would only precede a fourth attempt.</summary>
    public static readonly IReadOnlyList<TimeSpan> RetryDelays =
        [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    /// <summary>Head-room over the API's own server-side <c>timeout</c> for the network round trip.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    private readonly MarginaliaDiscoveryOptions _options = options.Value.Discovery;
    private DateTimeOffset? _rateLimitedUtc;

    /// <summary>When the last search ended rate limited (HTTP 429 or 503 after every retry); cleared by a successful search.</summary>
    public DateTimeOffset? RateLimitedSinceUtc => _rateLimitedUtc;

    public bool UsesPublicKey => _options.UsesPublicKey;

    public string RateLimitMessage => UsesPublicKey
        ? "Marginalia's shared public API key is busy (rate limited), so web discovery found nothing new this time. "
          + "Set DeepRecipes__Discovery__ApiKey to your own key: it is free for non-commercial use from contact@marginalia-search.com."
        : "Marginalia is rate limiting this API key. Discovery will try again on its next run.";

    /// <summary>Marginalia answers HTTP 429 ("QPM Limit Exceeded") or, historically, 503 when a key's pool is spent.</summary>
    public static bool IsRateLimitStatus(int? status) => status is 429 or 503;

    public string BuildUrl(string query, int page, int? count = null) =>
        $"{_options.BaseUrl}/search?query={Uri.EscapeDataString(query)}"
        + $"&count={Math.Clamp(count ?? _options.DefaultCount, 1, 100)}"
        + $"&timeout={_options.TimeoutMs}"
        + $"&dc={_options.MaxPerDomain}"
        + $"&page={Math.Clamp(page, 1, MaxPage)}";

    public async Task<MarginaliaSearchOutcome> SearchAsync(string query, int page, int? count, CancellationToken ct)
    {
        page = Math.Clamp(page, 1, MaxPage);
        var request = new FetchRequest(BuildUrl(query, page, count))
        {
            Accept = "application/json",
            MaxResponseBytes = MaxResponseBytes,
            Timeout = RequestTimeout,
            Headers = new Dictionary<string, string> { ["API-Key"] = _options.ApiKey },
        };

        FetchResult result = null!;
        var attempts = 0;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            attempts = attempt;
            if (attempt > 1)
            {
                await throttle.DelayAsync(RetryDelays[attempt - 2], ct);
            }
            result = await fetcher.FetchAsync(request, ct);
            if (!IsRateLimitStatus(result.StatusCode))
            {
                break;
            }
            if (attempt == MaxAttempts)
            {
                _rateLimitedUtc = timeProvider.GetUtcNow();
                logger.LogWarning("Marginalia returned HTTP {Status} {Attempts} times for \"{Query}\"; discovery continues without it", result.StatusCode, MaxAttempts, query);
                return new MarginaliaSearchOutcome(query, page, [], false, true, result.StatusCode, RateLimitMessage, attempt);
            }
        }

        if (!result.IsSuccess || result.Body is null)
        {
            var error = result.StatusCode is { } status
                ? $"Marginalia search failed: HTTP {status}."
                : $"Marginalia search failed: {result.Error ?? result.Outcome.ToString()}.";
            return new MarginaliaSearchOutcome(query, page, [], false, false, result.StatusCode, error, attempts);
        }

        _rateLimitedUtc = null;
        return new MarginaliaSearchOutcome(query, page, Parse(result.Body), true, false, result.StatusCode, null, attempts);
    }

    /// <summary>
    /// Reads <c>results[]</c> (<c>url</c>, <c>title</c>, <c>description</c>), tolerating missing, null or mistyped
    /// fields. Entries without an absolute http(s) URL are dropped; invalid JSON yields no results.
    /// </summary>
    public static IReadOnlyList<MarginaliaResult> Parse(byte[] json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var parsed = new List<MarginaliaResult>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in results.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || Text(item, "url") is not { } raw
                    || !Uri.TryCreate(raw, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    continue;
                }
                var url = RecipeExtractor.WithoutFragment(uri);
                if (seen.Add(url))
                {
                    parsed.Add(new MarginaliaResult(url, Text(item, "title") ?? url, Text(item, "description")));
                }
            }
            return parsed;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text
            ? text.Trim()
            : null;

    // ------------------------------------------------------------------ Query rotation

    /// <summary>Adds any configured starter query that is not stored yet (case-insensitive). Safe to call every run.</summary>
    public async Task SeedStarterQueriesAsync(PulseDbContext db, CancellationToken ct)
    {
        var existing = (await db.RecipeDiscoveryQueries.Select(q => q.QueryText).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = false;
        foreach (var query in _options.StarterQueries.Where(q => !existing.Contains(q)))
        {
            db.RecipeDiscoveryQueries.Add(new DiscoveryQueryState { Id = Guid.CreateVersion7(), QueryText = query });
            existing.Add(query);
            added = true;
        }
        if (added)
        {
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>The least recently run query (never-run first, then oldest run, then alphabetical).</summary>
    public static async Task<DiscoveryQueryState?> NextQueryAsync(PulseDbContext db, CancellationToken ct) =>
        (await db.RecipeDiscoveryQueries.AsNoTracking().ToListAsync(ct))
            .OrderBy(q => q.LastRunUtc.HasValue)
            .ThenBy(q => q.LastRunUtc)
            .ThenBy(q => q.QueryText, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

    /// <summary>Stored state for <paramref name="query"/>, created when the user searches for something new.</summary>
    public static async Task<DiscoveryQueryState> GetOrAddQueryAsync(PulseDbContext db, string query, CancellationToken ct)
    {
        var all = await db.RecipeDiscoveryQueries.ToListAsync(ct);
        var state = all.FirstOrDefault(q => string.Equals(q.QueryText, query, StringComparison.OrdinalIgnoreCase));
        if (state is null)
        {
            state = new DiscoveryQueryState { Id = Guid.CreateVersion7(), QueryText = query };
            db.RecipeDiscoveryQueries.Add(state);
            await db.SaveChangesAsync(ct);
        }
        return state;
    }

    /// <summary>
    /// Records a search against its query. Rotation advances only on success: a failed or rate-limited search
    /// keeps its page and its place at the front of the queue, so the same page is asked for next time. An empty
    /// later page wraps the query back to page 1 for its next turn.
    /// </summary>
    public static void RecordRun(DiscoveryQueryState state, MarginaliaSearchOutcome outcome, DateTimeOffset now)
    {
        if (!outcome.Succeeded)
        {
            state.LastError = outcome.Error is { Length: > RecipeModel.MaxErrorLength } error
                ? error[..(RecipeModel.MaxErrorLength - 1)] + "…"
                : outcome.Error;
            return;
        }
        state.LastRunUtc = now;
        state.LastError = null;
        state.LastPageFetched = outcome.Results.Count == 0 && outcome.Page > 1 ? 0 : outcome.Page;
    }
}
