using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Infrastructure.Hosting;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

public sealed record AutodeskConfigDto(
    IReadOnlyList<string> Products,
    IReadOnlyList<string> Versions,
    IReadOnlyList<string> TopicKeywords,
    IReadOnlyList<string> Languages,
    IReadOnlyList<string> SourceKinds,
    int SyncIntervalMinutes);

public sealed record AutodeskSourceDto(
    Guid Id, string Name, string FeedUrl, string Kind, string DefaultProductsCsv, string DefaultTagsCsv,
    bool IsEnabled, DateTimeOffset? LastModifiedUtc, DateTimeOffset? LastSyncedUtc, string? LastError, int ItemCount,
    string State, int ConsecutiveFailures, DateTimeOffset? NextRetryUtc, DateTimeOffset? LastSuccessUtc,
    DateTimeOffset? LastPublishedUtc, int? LastHttpStatus, double? QualityScore, bool UserPinned, string DiscoveredVia,
    string OriginChannel, string Channel, string? SiteRootUrl, DateTimeOffset? StateChangedUtc,
    string? HealedFromUrl, DateTimeOffset? HealedUtc)
{
    public static AutodeskSourceDto From(AutodeskFeedSource s) => new(
        s.Id, s.Name, s.FeedUrl, s.Kind, s.DefaultProductsCsv, s.DefaultTagsCsv,
        s.IsEnabled, s.LastModifiedUtc, s.LastSyncedUtc, s.LastError, s.ItemCount,
        s.State.ToString(), s.ConsecutiveFailures, s.NextRetryUtc, s.LastSuccessUtc,
        s.LastPublishedUtc, s.LastHttpStatus, s.QualityScore, s.UserPinned, s.DiscoveredVia.ToString(),
        s.OriginChannel.ToString(), AutodeskChannels.For(s.OriginChannel), s.SiteRootUrl, s.StateChangedUtc,
        s.HealedFromUrl, s.HealedUtc);
}

public sealed record SourceQueryParameters(string? State);

/// <summary>Discovery settings shown in the UI (never the API key or token themselves).</summary>
public sealed record AutodeskDiscoveryConfigDto(
    bool AutoDiscoveryEnabled, bool AutoDiscoverOnStartup, double DiscoveryIntervalHours,
    bool StackExchangeEnabled, bool StackExchangeKeyConfigured, IReadOnlyList<string> StackExchangeTags,
    bool GitHubEnabled, bool GitHubTokenConfigured, bool BlogrollEnabled, int MinKeywordMatches,
    bool IsDiscovering, DateTimeOffset? LastDiscoveryUtc);

public sealed record CreateSourceRequest(
    string? Name, string? FeedUrl, string? Kind, string? DefaultProductsCsv, string? DefaultTagsCsv, bool? IsEnabled);

/// <param name="UserPinned">Pinned sources are never quarantined or retired automatically.</param>
/// <param name="State">Manual lifecycle override: <c>Active</c> (reinstate now, clearing failures) or <c>Retired</c>.</param>
public sealed record UpdateSourceRequest(
    string? Name, bool? IsEnabled, string? DefaultProductsCsv, string? DefaultTagsCsv, bool? UserPinned = null, string? State = null);

public sealed record AutodeskItemDto(
    Guid Id, Guid SourceId, string SourceName, string Title, string Url, string? Author,
    DateTimeOffset? PublishedUtc, DateTimeOffset FetchedUtc, string Summary,
    IReadOnlyList<string> Products, IReadOnlyList<string> Versions, IReadOnlyList<string> Tags,
    bool IsRead, bool IsBookmarked, string Channel, int? ScoreOrVotes, int? AnswerCount, bool? IsAnswered);

public sealed record AutodeskItemPageDto(int Page, int PageSize, int Total, int TotalPages, IReadOnlyList<AutodeskItemDto> Items);

public sealed record UpdateItemRequest(bool? IsRead, bool? IsBookmarked);

public sealed record MarkAllReadResultDto(int Updated);

public sealed record AutodeskSnippetDto(
    Guid Id, Guid? PulseItemId, string Title, string Language, string Code,
    IReadOnlyList<string> Products, IReadOnlyList<string> Versions, string Notes,
    DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc)
{
    public static AutodeskSnippetDto From(AutodeskSnippet s) => new(
        s.Id, s.PulseItemId, s.Title, s.Language, s.Code, Csv.Split(s.ProductsCsv), Csv.Split(s.VersionsCsv),
        s.Notes, s.CreatedUtc, s.UpdatedUtc);
}

public sealed record SnippetRequest(
    string? Title, string? Language, string? Code, IReadOnlyList<string>? Products, IReadOnlyList<string>? Versions,
    string? Notes, Guid? PulseItemId);

public sealed record ItemQueryParameters(
    string? Q, string? Product, string? Version, string? Tag, Guid? SourceId, bool? UnreadOnly, bool? BookmarkedOnly,
    DateTimeOffset? SinceUtc, string? Sort, int? Page, int? PageSize, string? Channel = null);

public sealed record MarkAllReadParameters(string? Q, string? Product, string? Version, string? Tag, Guid? SourceId, string? Channel = null);

public static class AutodeskEndpoints
{
    public const int DefaultPageSize = 30;
    public const int MaxPageSize = 100;
    private const int MaxTags = 20;
    private const int MaxTagLength = 50;

    public static IEndpointRouteBuilder MapAutodeskPulseEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/autodesk").WithTags("Autodesk Pulse");

        api.MapGet("/config", GetConfig);
        api.MapGet("/stats", (AutodeskStatsService stats, CancellationToken ct) => stats.GetStatsAsync(ct));

        api.MapGet("/sources", GetSources);
        api.MapPost("/sources", CreateSource).RequireRateLimiting(RateLimitPolicies.WriteEndpoints);
        api.MapPatch("/sources/{id:guid}", UpdateSource).RequireRateLimiting(RateLimitPolicies.WriteEndpoints);
        api.MapDelete("/sources/{id:guid}", DeleteSource).RequireRateLimiting(RateLimitPolicies.WriteEndpoints);
        api.MapPost("/sources/{id:guid}/sync", SyncSource).RequireRateLimiting(RateLimitPolicies.WriteEndpoints);
        api.MapGet("/discovery", GetDiscoveryConfig);
        api.MapPost("/discover", StartDiscovery).RequireRateLimiting(RateLimitPolicies.WriteEndpoints);
        api.MapPost("/sync", (AutodeskFeedSyncService sync, CancellationToken ct) => sync.SyncAllEnabledAsync(ct))
            .RequireRateLimiting(RateLimitPolicies.WriteEndpoints);

        api.MapGet("/items", GetItems);
        // Read/bookmark toggles are high-frequency keyboard actions, so they are not rate-limited.
        api.MapPatch("/items/{id:guid}", UpdateItem);
        api.MapPost("/items/mark-all-read", MarkAllRead).RequireRateLimiting(RateLimitPolicies.WriteEndpoints);

        api.MapGet("/snippets", GetSnippets);
        api.MapPost("/snippets", CreateSnippet).RequireRateLimiting(RateLimitPolicies.WriteEndpoints);
        api.MapPut("/snippets/{id:guid}", UpdateSnippet).RequireRateLimiting(RateLimitPolicies.WriteEndpoints);
        api.MapDelete("/snippets/{id:guid}", DeleteSnippet).RequireRateLimiting(RateLimitPolicies.WriteEndpoints);

        return app;
    }

    private static AutodeskConfigDto GetConfig(IOptions<AutodeskPulseOptions> options)
    {
        var o = options.Value;
        return new AutodeskConfigDto(o.Products, o.Versions, o.TopicKeywords, SnippetLanguages.All, FeedSourceKinds.All, o.SyncIntervalMinutes);
    }

    // ---------------------------------------------------------------- Sources

    private static async Task<Results<Ok<List<AutodeskSourceDto>>, ValidationProblem>> GetSources(
        [AsParameters] SourceQueryParameters p, PulseDbContext db, CancellationToken ct)
    {
        var sources = db.AutodeskFeedSources.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(p.State))
        {
            var states = new List<SourceLifecycleState>();
            foreach (var raw in Csv.Split(p.State))
            {
                if (!Enum.TryParse<SourceLifecycleState>(raw, ignoreCase: true, out var state) || !Enum.IsDefined(state))
                {
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["state"] = [$"State must be one of: {string.Join(", ", Enum.GetNames<SourceLifecycleState>())}."],
                    });
                }
                states.Add(state);
            }
            sources = sources.Where(s => states.Contains(s.State));
        }
        return TypedResults.Ok((await sources.OrderBy(s => s.Name).ToListAsync(ct)).Select(AutodeskSourceDto.From).ToList());
    }

    private static async Task<AutodeskDiscoveryConfigDto> GetDiscoveryConfig(
        PulseDbContext db, AutodeskFeedSyncService sync, IOptions<AutodeskPulseOptions> options,
        IOptions<AutoDiscoveryOptions> discovery, CancellationToken ct)
    {
        var o = options.Value;
        return new AutodeskDiscoveryConfigDto(
            discovery.Value.Enabled, o.AutoDiscoverOnStartup, o.DiscoveryIntervalHours,
            o.StackExchange.Enabled, !string.IsNullOrWhiteSpace(o.StackExchange.ApiKey), o.StackExchange.Tags,
            o.GitHub.Enabled, !string.IsNullOrWhiteSpace(o.GitHub.Token), o.BlogrollDiscovery.Enabled,
            o.BlogrollDiscovery.MinKeywordMatches, sync.IsDiscovering,
            await AutodeskSettings.GetTimeAsync(db, AutodeskSettings.LastDiscoveryUtc, ct));
    }

    /// <summary>Starts a discovery pass in the background (202); progress shows in <c>GET /api/system/activity</c>.</summary>
    private static Results<Accepted, ProblemHttpResult> StartDiscovery(AutodeskFeedSyncService sync, IHostApplicationLifetime lifetime) =>
        sync.TryStartDiscovery(lifetime.ApplicationStopping)
            ? TypedResults.Accepted(DiscoveryModule.ActivityRoute)
            : TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Discovery already running",
                detail: "A discovery pass is already in progress.");

    private static async Task<Results<Created<AutodeskSourceDto>, ValidationProblem, ProblemHttpResult>> CreateSource(
        CreateSourceRequest request, PulseDbContext db, SafeUrlValidator urlValidator,
        IOptions<AutodeskPulseOptions> options, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();

        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length is 0 or > 200) errors["name"] = ["Name is required (up to 200 characters)."];

        var kind = FeedSourceKinds.Normalize(request.Kind ?? FeedSourceKinds.RssAtom);
        if (kind is null) errors["kind"] = [$"Kind must be one of: {string.Join(", ", FeedSourceKinds.All)}."];

        var products = NormalizeProducts(request.DefaultProductsCsv, options.Value, errors, "defaultProductsCsv");
        var tags = NormalizeTags(request.DefaultTagsCsv, errors, "defaultTagsCsv");

        string? feedUrl = null;
        if (string.IsNullOrWhiteSpace(request.FeedUrl) || request.FeedUrl.Length > AutodeskModel.MaxUrlLength)
        {
            errors["feedUrl"] = ["Feed URL is required."];
        }
        else
        {
            var validation = await urlValidator.ValidateAsync(request.FeedUrl, ct);
            if (!validation.IsAllowed) errors["feedUrl"] = [validation.Reason ?? "Feed URL is not allowed."];
            else feedUrl = validation.Uri!.AbsoluteUri;
        }

        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        if (await db.AutodeskFeedSources.AnyAsync(s => s.FeedUrl == feedUrl, ct))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Feed already exists",
                detail: "A feed with this URL has already been added.");
        }

        var source = new AutodeskFeedSource
        {
            Id = Guid.CreateVersion7(),
            Name = name,
            FeedUrl = feedUrl!,
            Kind = kind!,
            DefaultProductsCsv = products!,
            DefaultTagsCsv = tags!,
            IsEnabled = request.IsEnabled ?? true,
            DiscoveredVia = DiscoveryChannel.Manual,
            OriginChannel = AutodeskSourceRegistry.ChannelFor(kind!, feedUrl!),
            SiteRootUrl = AutodeskSourceRegistry.SiteRootFor(feedUrl!),
        };
        db.AutodeskFeedSources.Add(source);
        // Re-adding a URL by hand lifts an earlier deletion tombstone.
        await db.AppSettings.Where(s => s.Key == AutodeskSettings.Removed(feedUrl!)).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);

        return TypedResults.Created($"/api/autodesk/sources/{source.Id}", AutodeskSourceDto.From(source));
    }

    private static async Task<Results<Ok<AutodeskSourceDto>, NotFound, ValidationProblem>> UpdateSource(
        Guid id, UpdateSourceRequest request, PulseDbContext db, AutodeskIngestionService ingestion,
        IOptions<AutodeskPulseOptions> options, TimeProvider timeProvider, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        string? name = null;
        if (request.Name is not null)
        {
            name = request.Name.Trim();
            if (name.Length is 0 or > 200) errors["name"] = ["Name must be 1–200 characters."];
        }
        var products = request.DefaultProductsCsv is null ? null : NormalizeProducts(request.DefaultProductsCsv, options.Value, errors, "defaultProductsCsv");
        var tags = request.DefaultTagsCsv is null ? null : NormalizeTags(request.DefaultTagsCsv, errors, "defaultTagsCsv");
        SourceLifecycleState? stateOverride = null;
        if (request.State is not null)
        {
            if (Enum.TryParse<SourceLifecycleState>(request.State.Trim(), ignoreCase: true, out var parsed)
                && parsed is SourceLifecycleState.Active or SourceLifecycleState.Retired)
            {
                stateOverride = parsed;
            }
            else
            {
                errors["state"] = ["State can only be set to Active or Retired."];
            }
        }
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var source = await db.AutodeskFeedSources.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (source is null) return TypedResults.NotFound();

        if (name is not null) source.Name = name;
        if (request.IsEnabled is { } enabled) source.IsEnabled = enabled;
        if (request.UserPinned is { } pinned) source.UserPinned = pinned;
        if (stateOverride is { } newState && newState != source.State)
        {
            source.State = newState;
            source.StateChangedUtc = timeProvider.GetUtcNow();
            if (newState == SourceLifecycleState.Active)
            {
                // Manual reinstatement: forget the failure history so the next pass syncs it right away.
                source.ConsecutiveFailures = 0;
                source.NextRetryUtc = null;
                source.LastError = null;
            }
            else
            {
                source.NextRetryUtc = null;
            }
        }

        var defaultsChanged = (products is not null && products != source.DefaultProductsCsv)
            || (tags is not null && tags != source.DefaultTagsCsv);
        if (products is not null) source.DefaultProductsCsv = products;
        if (tags is not null) source.DefaultTagsCsv = tags;

        await db.SaveChangesAsync(ct);
        if (defaultsChanged)
        {
            await ingestion.ReclassifySourceAsync(source, ct);
        }
        await transaction.CommitAsync(ct);

        return TypedResults.Ok(AutodeskSourceDto.From(source));
    }

    /// <summary>Deletes the source and its items, and remembers the URL so discovery never adds it back.</summary>
    private static async Task<Results<NoContent, NotFound>> DeleteSource(Guid id, PulseDbContext db, TimeProvider timeProvider, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var feedUrl = await db.AutodeskFeedSources.Where(s => s.Id == id).Select(s => s.FeedUrl).FirstOrDefaultAsync(ct);
        if (feedUrl is null) return TypedResults.NotFound();

        var now = timeProvider.GetUtcNow();
        await AutodeskSettings.SetAsync(db, AutodeskSettings.Removed(feedUrl), now.ToString("O", System.Globalization.CultureInfo.InvariantCulture), now, ct);

        await AutodeskFts.DeleteForSourceAsync(db, id, ct);
        await db.AutodeskSnippets.Where(s => s.PulseItem != null && s.PulseItem.FeedSourceId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.PulseItemId, (Guid?)null), ct);
        await db.AutodeskItems.Where(i => i.FeedSourceId == id).ExecuteDeleteAsync(ct);
        await db.AutodeskFeedSources.Where(s => s.Id == id).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);

        return TypedResults.NoContent();
    }

    private static async Task<Results<Ok<FeedSyncResultDto>, NotFound>> SyncSource(
        Guid id, AutodeskFeedSyncService sync, CancellationToken ct) =>
        await sync.SyncSourceAsync(id, ct) is { } result ? TypedResults.Ok(result) : TypedResults.NotFound();

    // ---------------------------------------------------------------- Items

    private static async Task<Results<Ok<AutodeskItemPageDto>, ValidationProblem>> GetItems(
        [AsParameters] ItemQueryParameters p, PulseDbContext db, IOptions<AutodeskPulseOptions> options, CancellationToken ct)
    {
        var sort = string.IsNullOrWhiteSpace(p.Sort) ? AutodeskSort.Newest : p.Sort.Trim().ToLowerInvariant();
        if (!AutodeskSort.All.Contains(sort))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["sort"] = [$"Sort must be one of: {string.Join(", ", AutodeskSort.All)}."],
            });
        }

        var page = Math.Max(1, p.Page ?? 1);
        var pageSize = Math.Clamp(p.PageSize ?? DefaultPageSize, 1, MaxPageSize);
        var filter = AutodeskItemFilter.Create(options.Value, p.Q, p.Product, p.Version, p.Tag, p.SourceId,
            p.UnreadOnly, p.BookmarkedOnly, p.SinceUtc) with { Channel = AutodeskChannels.Parse(p.Channel) };
        if (!string.IsNullOrWhiteSpace(p.Channel) && filter.Channel is null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["channel"] = [$"Channel must be one of: {string.Join(", ", AutodeskChannels.All)}."],
            });
        }

        var query = filter.Apply(db, db.AutodeskItems.AsNoTracking());
        var total = await query.CountAsync(ct);
        var rows = await AutodeskItemFilter.Sort(query, sort)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(i => new { Item = i, SourceName = i.FeedSource!.Name, i.FeedSource.OriginChannel })
            .ToListAsync(ct);

        return TypedResults.Ok(new AutodeskItemPageDto(
            page, pageSize, total, (int)Math.Ceiling(total / (double)pageSize),
            rows.Select(r => ToDto(r.Item, r.SourceName, r.OriginChannel)).ToList()));
    }

    private static async Task<Results<Ok<AutodeskItemDto>, NotFound>> UpdateItem(
        Guid id, UpdateItemRequest request, PulseDbContext db, CancellationToken ct)
    {
        var item = await db.AutodeskItems.Include(i => i.FeedSource).FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return TypedResults.NotFound();

        if (request.IsRead is { } isRead) item.IsRead = isRead;
        if (request.IsBookmarked is { } isBookmarked) item.IsBookmarked = isBookmarked;
        await db.SaveChangesAsync(ct);

        return TypedResults.Ok(ToDto(item, item.FeedSource?.Name ?? string.Empty, item.FeedSource?.OriginChannel ?? AutodeskOriginChannel.RssAtom));
    }

    private static async Task<MarkAllReadResultDto> MarkAllRead(
        [AsParameters] MarkAllReadParameters p, PulseDbContext db, IOptions<AutodeskPulseOptions> options, CancellationToken ct)
    {
        var filter = AutodeskItemFilter.Create(options.Value, p.Q, p.Product, p.Version, p.Tag, p.SourceId,
            unreadOnly: true, bookmarkedOnly: false, sinceUtc: null) with { Channel = AutodeskChannels.Parse(p.Channel) };
        var updated = await filter.Apply(db, db.AutodeskItems)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.IsRead, true), ct);
        return new MarkAllReadResultDto(updated);
    }

    private static AutodeskItemDto ToDto(AutodeskPulseItem i, string sourceName, AutodeskOriginChannel channel) => new(
        i.Id, i.FeedSourceId, sourceName, i.Title, i.Url, i.Author, i.PublishedUtc, i.FetchedUtc, i.SummaryText,
        Csv.Split(i.DetectedProductsCsv), Csv.Split(i.DetectedVersionsCsv), Csv.Split(i.TagsCsv), i.IsRead, i.IsBookmarked,
        AutodeskChannels.For(channel), i.ScoreOrVotes, i.AnswerCount, i.IsAnswered);

    // ---------------------------------------------------------------- Snippets

    private static async Task<List<AutodeskSnippetDto>> GetSnippets(
        string? product, string? language, PulseDbContext db, IOptions<AutodeskPulseOptions> options, CancellationToken ct)
    {
        IQueryable<AutodeskSnippet> query = db.AutodeskSnippets.AsNoTracking();

        var products = Csv.Split(product).Select(p => options.Value.CanonicalProduct(p) ?? p).ToList();
        if (products.Count > 0)
        {
            query = query.Where(AutodeskItemFilter.CsvContainsAny<AutodeskSnippet>(s => s.ProductsCsv, products));
        }
        if (SnippetLanguages.Normalize(language) is { } lang)
        {
            query = query.Where(s => s.Language == lang);
        }

        return (await query.OrderByDescending(s => s.UpdatedUtc).ToListAsync(ct)).Select(AutodeskSnippetDto.From).ToList();
    }

    private static async Task<Results<Created<AutodeskSnippetDto>, ValidationProblem>> CreateSnippet(
        SnippetRequest request, PulseDbContext db, IOptions<AutodeskPulseOptions> options, TimeProvider time, CancellationToken ct)
    {
        var snippet = new AutodeskSnippet { Id = Guid.CreateVersion7(), Title = "", Language = "", Code = "" };
        var errors = await ApplySnippetAsync(snippet, request, db, options.Value, ct);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        snippet.CreatedUtc = snippet.UpdatedUtc = time.GetUtcNow();
        db.AutodeskSnippets.Add(snippet);
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/api/autodesk/snippets/{snippet.Id}", AutodeskSnippetDto.From(snippet));
    }

    private static async Task<Results<Ok<AutodeskSnippetDto>, NotFound, ValidationProblem>> UpdateSnippet(
        Guid id, SnippetRequest request, PulseDbContext db, IOptions<AutodeskPulseOptions> options, TimeProvider time, CancellationToken ct)
    {
        var snippet = await db.AutodeskSnippets.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (snippet is null) return TypedResults.NotFound();

        var errors = await ApplySnippetAsync(snippet, request, db, options.Value, ct);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        snippet.UpdatedUtc = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(AutodeskSnippetDto.From(snippet));
    }

    private static async Task<Results<NoContent, NotFound>> DeleteSnippet(Guid id, PulseDbContext db, CancellationToken ct) =>
        await db.AutodeskSnippets.Where(s => s.Id == id).ExecuteDeleteAsync(ct) > 0 ? TypedResults.NoContent() : TypedResults.NotFound();

    private static async Task<Dictionary<string, string[]>> ApplySnippetAsync(
        AutodeskSnippet snippet, SnippetRequest request, PulseDbContext db, AutodeskPulseOptions options, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();

        var title = request.Title?.Trim() ?? string.Empty;
        if (title.Length is 0 or > 200) errors["title"] = ["Title is required (up to 200 characters)."];

        var language = SnippetLanguages.Normalize(request.Language);
        if (language is null) errors["language"] = [$"Language must be one of: {string.Join(", ", SnippetLanguages.All)}."];

        var code = request.Code ?? string.Empty;
        if (string.IsNullOrWhiteSpace(code)) errors["code"] = ["Code is required."];
        else if (code.Length > AutodeskModel.MaxCodeLength) errors["code"] = ["Code must be 100,000 characters or fewer."];

        var notes = request.Notes?.Trim() ?? string.Empty;
        if (notes.Length > 4000) errors["notes"] = ["Notes must be 4,000 characters or fewer."];

        var products = NormalizeProducts(Csv.Join(request.Products ?? []), options, errors, "products");

        var versions = new List<string>();
        foreach (var v in request.Versions ?? [])
        {
            if (options.CanonicalVersion(v) is { } canonical) versions.Add(canonical);
            else errors["versions"] = [$"Unknown version '{v}'. Allowed: {string.Join(", ", options.Versions)}."];
        }

        if (request.PulseItemId is { } itemId && !await db.AutodeskItems.AnyAsync(i => i.Id == itemId, ct))
        {
            errors["pulseItemId"] = ["The linked feed item does not exist."];
        }

        if (errors.Count == 0)
        {
            snippet.Title = title;
            snippet.Language = language!;
            snippet.Code = code;
            snippet.Notes = notes;
            snippet.ProductsCsv = products!;
            snippet.VersionsCsv = Csv.Join(versions);
            snippet.PulseItemId = request.PulseItemId;
        }
        return errors;
    }

    // ---------------------------------------------------------------- Validation helpers

    private static string? NormalizeProducts(string? csv, AutodeskPulseOptions options, Dictionary<string, string[]> errors, string field)
    {
        var canonical = new List<string>();
        foreach (var product in Csv.Split(csv))
        {
            if (options.CanonicalProduct(product) is { } known)
            {
                canonical.Add(known);
            }
            else
            {
                errors[field] = [$"Unknown product '{product}'. Allowed: {string.Join(", ", options.Products)}."];
                return null;
            }
        }
        return Csv.Join(canonical);
    }

    private static string? NormalizeTags(string? csv, Dictionary<string, string[]> errors, string field)
    {
        var tags = Csv.Split(csv);
        if (tags.Count > MaxTags || tags.Any(t => t.Length > MaxTagLength))
        {
            errors[field] = [$"Use at most {MaxTags} tags of up to {MaxTagLength} characters."];
            return null;
        }
        return Csv.Join(tags);
    }
}
