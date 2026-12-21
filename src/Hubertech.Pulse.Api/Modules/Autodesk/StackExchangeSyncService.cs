using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

public sealed record StackExchangeRunResult(
    int TagsQueried, int Inserted, int Updated, int? QuotaRemaining, bool StoppedForQuota, bool StoppedForBackoff,
    IReadOnlyList<string> Errors)
{
    public static readonly StackExchangeRunResult Skipped = new(0, 0, 0, null, false, false, []);
}

/// <summary>One page of <c>/2.3/questions</c> (or an error wrapper).</summary>
public sealed record StackExchangePage(
    IReadOnlyList<ParsedFeedEntry> Questions, int? QuotaRemaining, int? BackoffSeconds, int? ErrorId, string? ErrorMessage);

/// <summary>
/// Stack Overflow questions for the configured tags through the Stack Exchange API v2.3. Each tag is a synthetic
/// <see cref="FeedSourceKinds.StackExchange"/> source, so questions land in the unified feed with the usual
/// classification, read/bookmark state and FTS search, plus score/answer counts.
/// <list type="bullet">
/// <item>Responses are gzip-compressed; <see cref="ResilientHttpFetcher"/> decompresses them.</item>
/// <item>Stops cleanly when <c>quota_remaining</c> falls below <c>MinQuotaRemaining</c> (until the next UTC day) or
/// when the API sends <c>backoff</c> / a throttle error (for that many seconds); the wait is persisted.</item>
/// <item>A question already stored under another tag's source is not duplicated.</item>
/// </list>
/// </summary>
public sealed partial class StackExchangeSyncService(
    IServiceScopeFactory scopeFactory,
    ResilientHttpFetcher fetcher,
    AutodeskClassifier classifier,
    IOptions<AutodeskPulseOptions> options,
    IOptions<AutoDiscoveryOptions> discoveryOptions,
    TimeProvider timeProvider,
    ILogger<StackExchangeSyncService> logger)
{
    public const string ApiBase = "https://api.stackexchange.com/2.3/questions";
    private const int ThrottleViolation = 502;

    private static readonly Dictionary<string, string> TagProducts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["revit-api"] = "Revit",
        ["autocad-plugin"] = "AutoCAD",
        ["autocad"] = "AutoCAD",
        ["autodesk-forge"] = "APS",
        ["autodesk-designautomation"] = "APS",
        ["autodesk-aec-data-model"] = "APS",
        ["autodesk-construction-cloud"] = "APS",
    };

    /// <summary>The stored (key-free) URL identifying a tag's synthetic source.</summary>
    public static string SourceUrl(string tag, string site) =>
        new Uri($"{ApiBase}?tagged={Uri.EscapeDataString(tag)}&site={Uri.EscapeDataString(site)}").AbsoluteUri;

    public static string RequestUrl(string tag, StackExchangeOptions o) =>
        $"{ApiBase}?tagged={Uri.EscapeDataString(tag)}&site={Uri.EscapeDataString(o.Site)}&order=desc&pagesize={Math.Clamp(o.PageSize, 1, 100)}&filter=withbody"
        + (string.IsNullOrWhiteSpace(o.ApiKey) ? string.Empty : $"&key={Uri.EscapeDataString(o.ApiKey.Trim())}");

    /// <param name="onlyTag">Refresh just this tag (manual "Sync now" on its source); null = every configured tag.</param>
    public async Task<StackExchangeRunResult> RunAsync(Action<int>? onInserted, string? onlyTag, CancellationToken ct)
    {
        var o = options.Value.StackExchange;
        var tags = o.Tags.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(t => onlyTag is null || t.Equals(onlyTag, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (onlyTag is not null && tags.Count == 0)
        {
            tags.Add(onlyTag); // A tag removed from config can still be refreshed by hand.
        }
        if ((!o.Enabled && onlyTag is null) || tags.Count == 0)
        {
            return StackExchangeRunResult.Skipped;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var now = timeProvider.GetUtcNow();
        if (await AutodeskSettings.GetTimeAsync(db, AutodeskSettings.StackExchangeBackoffUntil, ct) is { } until && until > now)
        {
            logger.LogInformation("Stack Exchange requests paused until {Until:u}", until);
            return StackExchangeRunResult.Skipped with { StoppedForBackoff = true };
        }

        int queried = 0, inserted = 0, updated = 0;
        int? quota = null;
        bool stoppedForQuota = false, stoppedForBackoff = false;
        var errors = new List<string>();

        foreach (var tag in tags)
        {
            ct.ThrowIfCancellationRequested();
            var source = await EnsureSourceAsync(db, tag, o.Site, ct);
            if (source is null
                || (onlyTag is null && (!source.IsEnabled || !BackoffPolicy.IsDue(source, now)
                    || source.State is SourceLifecycleState.Quarantined)))
            {
                continue;
            }

            var fetch = await fetcher.FetchAsync(new FetchRequest(RequestUrl(tag, o))
            {
                ClientName = AutodeskFeedSyncService.HttpClientName,
                Accept = "application/json",
                MaxResponseBytes = AutodeskFeedSyncService.MaxResponseBytes,
                Timeout = AutodeskFeedSyncService.RequestTimeout,
            }, ct);
            queried++;

            StackExchangePage? page = null;
            string? error = null;
            if (fetch.Body is { Length: > 0 } body)
            {
                try
                {
                    page = Parse(body);
                }
                catch (JsonException ex)
                {
                    error = $"Stack Exchange returned invalid JSON: {ex.Message}";
                }
            }

            error ??= page?.ErrorId is { } id ? $"Stack Exchange error {id}: {page.ErrorMessage}"
                : !fetch.IsSuccess ? fetch.Error ?? "Request failed."
                : null;
            quota = page?.QuotaRemaining ?? quota;
            now = timeProvider.GetUtcNow();

            if (error is not null)
            {
                errors.Add($"{tag}: {error}");
                BackoffPolicy.RecordFailure(source, now, fetch.StatusCode, Truncate(error));
                await db.SaveChangesAsync(ct);

                var throttled = page?.ErrorId == ThrottleViolation || fetch.StatusCode == 429;
                if (throttled)
                {
                    var wait = page?.BackoffSeconds ?? ParseSeconds(page?.ErrorMessage) ?? (int)(fetch.RetryAfter?.TotalSeconds ?? 600);
                    await PauseAsync(db, now.AddSeconds(Math.Max(1, wait)), ct);
                    stoppedForBackoff = true;
                    break;
                }
                continue;
            }

            var counts = await IngestAsync(scope, db, source.Id, page!.Questions, now, ct);
            inserted += counts.Inserted;
            updated += counts.Updated;
            onInserted?.Invoke(counts.Inserted);

            if (page.BackoffSeconds is > 0 and var backoff)
            {
                await PauseAsync(db, now.AddSeconds(backoff), ct);
                stoppedForBackoff = true;
                break;
            }
            if (page.QuotaRemaining is { } remaining && remaining < o.MinQuotaRemaining)
            {
                // The daily quota resets at midnight UTC.
                await PauseAsync(db, new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero), ct);
                stoppedForQuota = true;
                break;
            }
        }

        return new StackExchangeRunResult(queried, inserted, updated, quota, stoppedForQuota, stoppedForBackoff, errors);
    }

    private async Task PauseAsync(PulseDbContext db, DateTimeOffset until, CancellationToken ct)
    {
        logger.LogInformation("Stack Exchange asked us to pause; next request after {Until:u}", until);
        await AutodeskSettings.SetTimeAsync(db, AutodeskSettings.StackExchangeBackoffUntil, until, timeProvider.GetUtcNow(), ct);
    }

    private async Task<AutodeskFeedSource?> EnsureSourceAsync(PulseDbContext db, string tag, string site, CancellationToken ct)
    {
        var url = SourceUrl(tag, site);
        var source = await db.AutodeskFeedSources.FirstOrDefaultAsync(s => s.FeedUrl == url, ct);
        if (source is not null)
        {
            return source.State == SourceLifecycleState.Retired ? null : source;
        }
        if (await AutodeskSettings.GetAsync(db, AutodeskSettings.Removed(url), ct) is not null)
        {
            return null; // The user deleted this tag's source.
        }

        var product = TagProducts.TryGetValue(tag, out var p) ? options.Value.CanonicalProduct(p) : null;
        source = new AutodeskFeedSource
        {
            Id = Guid.CreateVersion7(),
            Name = $"Stack Overflow [{tag}]",
            FeedUrl = url,
            Kind = FeedSourceKinds.StackExchange,
            OriginChannel = AutodeskOriginChannel.StackExchangeApi,
            DiscoveredVia = DiscoveryChannel.StackExchange,
            DefaultProductsCsv = product ?? string.Empty,
            SiteRootUrl = $"https://stackoverflow.com/questions/tagged/{Uri.EscapeDataString(tag)}",
            StateChangedUtc = timeProvider.GetUtcNow(),
        };
        db.AutodeskFeedSources.Add(source);
        await db.SaveChangesAsync(ct);
        return source;
    }

    private async Task<UpsertCounts> IngestAsync(
        AsyncServiceScope scope, PulseDbContext db, Guid sourceId, IReadOnlyList<ParsedFeedEntry> questions,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var source = await db.AutodeskFeedSources.FirstAsync(s => s.Id == sourceId, ct);

        // The same question under two tags is stored once (under the tag that saw it first).
        var ids = questions.Select(q => q.ExternalId).ToList();
        var elsewhere = await db.AutodeskItems
            .Where(i => i.FeedSourceId != sourceId && i.FeedSource!.Kind == FeedSourceKinds.StackExchange && ids.Contains(i.ExternalId))
            .Select(i => i.ExternalId)
            .ToListAsync(ct);
        var fresh = questions.Where(q => !elsewhere.Contains(q.ExternalId)).ToList();

        var ingestion = scope.ServiceProvider.GetRequiredService<AutodeskIngestionService>();
        var counts = await ingestion.UpsertAsync(source, fresh, ct);
        source.LastSyncedUtc = now;
        BackoffPolicy.RecordSuccess(source, now, questions.Max(q => q.PublishedUtc),
            AutodeskQuality.Score(questions, classifier, now, discoveryOptions.Value.Dormancy), 200, enforceQuality: false);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return counts;
    }

    /// <summary>Parses a <c>/questions</c> response (already decompressed). Throws <see cref="JsonException"/> on bad JSON.</summary>
    public static StackExchangePage Parse(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        int? Int(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
        string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var questions = new List<ParsedFeedEntry>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var q in items.EnumerateArray())
            {
                if (!q.TryGetProperty("question_id", out var idElement) || !idElement.TryGetInt64(out var id)
                    || Str(q, "link") is not { } link
                    || !Uri.TryCreate(link, UriKind.Absolute, out var url)
                    || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
                {
                    continue;
                }

                var title = HtmlText.ToPlainText(Str(q, "title"), AutodeskModel.MaxTitleLength);
                var summary = HtmlText.ToPlainText(Str(q, "body"), AutodeskModel.MaxSummaryLength);
                var author = q.TryGetProperty("owner", out var owner) ? HtmlText.ToPlainText(Str(owner, "display_name"), 200) : null;
                DateTimeOffset? created = q.TryGetProperty("creation_date", out var c) && c.TryGetInt64(out var unix)
                    ? DateTimeOffset.FromUnixTimeSeconds(unix)
                    : null;
                var score = q.TryGetProperty("score", out var s) && s.TryGetInt32(out var sv) ? sv : 0;
                var answers = q.TryGetProperty("answer_count", out var a) && a.TryGetInt32(out var av) ? av : 0;
                var answered = q.TryGetProperty("is_answered", out var ia) && ia.ValueKind == JsonValueKind.True;

                questions.Add(new ParsedFeedEntry(
                    $"so:{id.ToString(CultureInfo.InvariantCulture)}",
                    string.IsNullOrWhiteSpace(title) ? $"Question {id}" : title,
                    url.AbsoluteUri,
                    string.IsNullOrWhiteSpace(author) ? null : author,
                    created,
                    summary,
                    new QaStats(score, answers, answered)));
            }
        }

        return new StackExchangePage(
            questions, Int("quota_remaining"), Int("backoff"), Int("error_id"),
            root.TryGetProperty("error_message", out var m) ? m.GetString() : null);
    }

    /// <summary>"too many requests from this IP, more requests available in 82196 seconds" → 82196.</summary>
    private static int? ParseSeconds(string? message) =>
        message is not null && SecondsPattern().Match(message) is { Success: true } match
            && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? seconds
            : null;

    [GeneratedRegex(@"(\d+)\s+seconds", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecondsPattern();

    private static string Truncate(string message) => message.Length <= 1000 ? message : message[..999] + "…";
}
