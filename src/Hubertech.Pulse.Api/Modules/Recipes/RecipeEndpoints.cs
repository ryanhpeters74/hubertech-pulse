using System.Text.Json;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Infrastructure.Hosting;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Hubertech.Pulse.Api.Modules.Recipes;

public sealed record RecipeSeedDto(
    Guid Id, string Name, string Url, string Kind, bool IsEnabled, int MaxPagesPerCrawl,
    DateTimeOffset? LastCrawledUtc, string? LastError, int RecipeCount, bool IsCrawling,
    string State, string DiscoveredVia, string? DomainHost, int ConsecutiveFailures, DateTimeOffset? NextRetryUtc,
    DateTimeOffset? LastSuccessUtc, int? LastHttpStatus, double AvgAntiSeoScore, int RecipesYielded, bool UserPinned,
    DateTimeOffset? StateChangedUtc);

public sealed record CreateRecipeSeedRequest(string? Name, string? Url, string? Kind, int? MaxPagesPerCrawl, bool? IsEnabled);

/// <summary><c>State</c> is a user override: Active (reinstate), Quarantined or Retired.</summary>
public sealed record UpdateRecipeSeedRequest(string? Name, bool? IsEnabled, int? MaxPagesPerCrawl, bool? UserPinned, string? State);

public sealed record RecipeDiscoveryStatusDto(
    bool IsRunning,
    string? Phase,
    DateTimeOffset? LastRunUtc,
    DateTimeOffset? NextRunUtc,
    RecipeDiscoveryRunResult? LastResult,
    bool RateLimited,
    string? RateLimitMessage,
    bool UsesPublicKey,
    string? NextQuery,
    int NextQueryPage,
    int QueryCount,
    IReadOnlyDictionary<string, int> SourcesByState,
    bool AutoDiscoveryEnabled,
    bool AutoDiscoverOnStartup,
    double DiscoveryIntervalHours,
    double CrawlIntervalHours,
    bool LinkGraphEnabled,
    string? LastError = null,
    bool WibyFallbackEnabled = false);

public sealed record OpmlRejectionDto(string? Name, string Url, string Reason);

public sealed record OpmlImportResultDto(int Added, int Skipped, int Rejected, IReadOnlyList<OpmlRejectionDto> Rejections);

public sealed record RecipeSummaryDto(
    Guid Id, Guid SeedId, string Title, string SourceDomain, string CanonicalUrl, string? Author,
    DateTimeOffset? PublishedUtc, DateTimeOffset CrawledUtc, int? TotalMinutes, bool HasStructuredJsonLd,
    double AntiSeoScore, int ScriptTagCount, int TrackerHeuristicHits, int ExternalLinkCount,
    int IngredientCount, int InstructionCount, bool IsSaved);

public sealed record RecipeDetailDto(
    Guid Id, Guid SeedId, string Title, string SourceDomain, string CanonicalUrl, string? Author,
    DateTimeOffset? PublishedUtc, DateTimeOffset CrawledUtc, int? PrepMinutes, int? CookMinutes, int? TotalMinutes,
    string? YieldText, IReadOnlyList<string> Ingredients, IReadOnlyList<string> Instructions, string? NotesText,
    bool HasStructuredJsonLd, int PreambleWordCount, double TextToHtmlRatio, int ScriptTagCount, int ExternalLinkCount,
    int TrackerHeuristicHits, double AntiSeoScore, ScoreBreakdown? ScoreBreakdown, bool IsSaved)
{
    public static RecipeDetailDto From(RecipeDocument d) => new(
        d.Id, d.SeedId, d.Title, d.SourceDomain, d.CanonicalUrl, d.Author, d.PublishedUtc, d.CrawledUtc,
        d.PrepMinutes, d.CookMinutes, d.TotalMinutes, d.YieldText,
        RecipeJson.Deserialize(d.IngredientsJson), RecipeJson.Deserialize(d.InstructionsJson), d.NotesText,
        d.HasStructuredJsonLd, d.PreambleWordCount, d.TextToHtmlRatio, d.ScriptTagCount, d.ExternalLinkCount,
        d.TrackerHeuristicHits, d.AntiSeoScore, ParseBreakdown(d.ScoreBreakdownJson), d.IsSaved);

    private static ScoreBreakdown? ParseBreakdown(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<ScoreBreakdown>(json, RecipeRanker.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public sealed record RecipePageDto(int Page, int PageSize, int Total, int TotalPages, IReadOnlyList<RecipeSummaryDto> Items);

public sealed record UpdateRecipeRequest(bool? IsSaved);

public sealed record RecalculateScoresResultDto(int Updated);

public sealed record CancelCrawlResultDto(Guid SeedId, bool CancelRequested);

public sealed record RecipeQueryParameters(
    string? Q, string? IncludeIngredients, string? ExcludeIngredients, int? MaxTotalMinutes, bool? JsonLdOnly,
    double? MinScore, bool? SavedOnly, string? Sort, int? Page, int? PageSize);

public static class RecipeEndpoints
{
    public const int DefaultPageSize = 30;
    public const int MaxPageSize = 100;
    public const int MaxOpmlBytes = 1024 * 1024;

    public static IEndpointRouteBuilder MapDeepRecipesEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/recipes").WithTags("DeepRecipes");
        var write = RateLimitPolicies.WriteEndpoints;

        api.MapGet("/stats", (RecipeStatsService stats, CancellationToken ct) => stats.GetStatsAsync(ct));

        api.MapGet("/seeds", GetSeeds);
        api.MapPost("/seeds", CreateSeed).RequireRateLimiting(write);
        api.MapPatch("/seeds/{id:guid}", UpdateSeed).RequireRateLimiting(write);
        api.MapDelete("/seeds/{id:guid}", DeleteSeed).RequireRateLimiting(write);
        api.MapPost("/seeds/import-opml", ImportOpml).RequireRateLimiting(write);
        api.MapPost("/seeds/{id:guid}/crawl", Crawl).RequireRateLimiting(write);
        api.MapPost("/seeds/{id:guid}/cancel", CancelCrawl).RequireRateLimiting(write);

        api.MapGet("/crawl-status", (RecipeCrawlService crawler) => crawler.GetActiveCrawls());
        api.MapPost("/discover", Discover).RequireRateLimiting(write);
        api.MapPost("/discover/cancel", CancelDiscovery).RequireRateLimiting(write);
        api.MapGet("/discovery-status", GetDiscoveryStatus);
        api.MapPost("/recalculate-scores", async (RecipeCrawlService crawler, CancellationToken ct) =>
            new RecalculateScoresResultDto(await crawler.RecalculateAllScoresAsync(ct))).RequireRateLimiting(write);

        api.MapGet("/", GetRecipes);
        api.MapGet("/{id:guid}", GetRecipe);
        api.MapPatch("/{id:guid}", UpdateRecipe).RequireRateLimiting(write);
        api.MapDelete("/{id:guid}", DeleteRecipe).RequireRateLimiting(write);
        return app;
    }

    // ---------------------------------------------------------------- Seeds

    private static async Task<Results<Ok<List<RecipeSeedDto>>, ValidationProblem>> GetSeeds(
        string? state, PulseDbContext db, RecipeCrawlService crawler, CancellationToken ct)
    {
        IQueryable<RecipeSeed> query = db.RecipeSeeds.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(state))
        {
            if (!Enum.TryParse<SourceLifecycleState>(state, ignoreCase: true, out var parsed) || int.TryParse(state, out _))
            {
                return TypedResults.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["state"] = [$"State must be one of: {string.Join(", ", Enum.GetNames<SourceLifecycleState>())}."],
                });
            }
            query = query.Where(s => s.State == parsed);
        }
        var seeds = await query.OrderBy(s => s.Name)
            .Select(s => new { Seed = s, Count = s.Documents.Count })
            .ToListAsync(ct);
        return TypedResults.Ok(seeds.Select(x => ToDto(x.Seed, x.Count, crawler)).ToList());
    }

    private static RecipeSeedDto ToDto(RecipeSeed s, int count, RecipeCrawlService crawler) => new(
        s.Id, s.Name, s.Url, s.Kind, s.IsEnabled, s.MaxPagesPerCrawl, s.LastCrawledUtc, s.LastError, count, crawler.IsCrawling(s.Id),
        s.State.ToString(), s.DiscoveredVia.ToString(), s.DomainHost ?? RecipeSourceHealth.DomainOf(s.Url), s.ConsecutiveFailures, s.NextRetryUtc, s.LastSuccessUtc,
        s.LastHttpStatus, s.AvgAntiSeoScore, s.RecipesYielded, s.UserPinned, s.StateChangedUtc);

    /// <summary>States a user may set by hand; Candidate and Stale are the system's own.</summary>
    private static readonly SourceLifecycleState[] UserSettableStates =
        [SourceLifecycleState.Active, SourceLifecycleState.Quarantined, SourceLifecycleState.Retired];

    private static async Task<Results<Created<RecipeSeedDto>, ValidationProblem, ProblemHttpResult>> CreateSeed(
        CreateRecipeSeedRequest request, PulseDbContext db, SafeUrlValidator urlValidator, RecipeCrawlService crawler, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length is 0 or > 200) errors["name"] = ["Name is required (up to 200 characters)."];

        var kind = RecipeSeedKinds.Normalize(request.Kind ?? RecipeSeedKinds.RssAtom);
        if (kind is null) errors["kind"] = [$"Kind must be one of: {string.Join(", ", RecipeSeedKinds.All)}."];

        var maxPages = request.MaxPagesPerCrawl ?? RecipeSeed.DefaultMaxPages;
        if (maxPages is < 1 or > RecipeSeed.MaxPagesHardCap)
        {
            errors["maxPagesPerCrawl"] = [$"Max pages per crawl must be between 1 and {RecipeSeed.MaxPagesHardCap}."];
        }

        string? url = null;
        if (string.IsNullOrWhiteSpace(request.Url) || request.Url.Length > RecipeModel.MaxUrlLength)
        {
            errors["url"] = ["URL is required."];
        }
        else
        {
            var validation = await urlValidator.ValidateAsync(request.Url, ct);
            if (!validation.IsAllowed) errors["url"] = [validation.Reason ?? "URL is not allowed."];
            else url = validation.Uri!.AbsoluteUri;
        }

        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        if (await db.RecipeSeeds.AnyAsync(s => s.Url == url, ct))
        {
            return TypedResults.Problem("A seed with this URL already exists.", statusCode: StatusCodes.Status409Conflict);
        }

        var seed = new RecipeSeed
        {
            Id = Guid.CreateVersion7(),
            Name = name,
            Url = url!,
            Kind = kind!,
            IsEnabled = request.IsEnabled ?? true,
            MaxPagesPerCrawl = maxPages,
            DomainHost = RecipeSourceHealth.DomainOf(url!),
            DiscoveredVia = DiscoveryChannel.Manual,
        };
        db.RecipeSeeds.Add(seed);
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/api/recipes/seeds/{seed.Id}", ToDto(seed, 0, crawler));
    }

    private static async Task<Results<Ok<RecipeSeedDto>, NotFound, ValidationProblem>> UpdateSeed(
        Guid id, UpdateRecipeSeedRequest request, PulseDbContext db, RecipeCrawlService crawler, TimeProvider timeProvider, CancellationToken ct)
    {
        var seed = await db.RecipeSeeds.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (seed is null) return TypedResults.NotFound();

        var errors = new Dictionary<string, string[]>();
        if (request.Name is not null)
        {
            var name = request.Name.Trim();
            if (name.Length is 0 or > 200) errors["name"] = ["Name is required (up to 200 characters)."];
            else seed.Name = name;
        }
        if (request.MaxPagesPerCrawl is { } maxPages)
        {
            if (maxPages is < 1 or > RecipeSeed.MaxPagesHardCap)
                errors["maxPagesPerCrawl"] = [$"Max pages per crawl must be between 1 and {RecipeSeed.MaxPagesHardCap}."];
            else seed.MaxPagesPerCrawl = maxPages;
        }
        SourceLifecycleState? newState = null;
        if (request.State is not null)
        {
            if (Enum.TryParse<SourceLifecycleState>(request.State, ignoreCase: true, out var parsed)
                && !int.TryParse(request.State, out _) && UserSettableStates.Contains(parsed))
            {
                newState = parsed;
            }
            else
            {
                errors["state"] = [$"State must be one of: {string.Join(", ", UserSettableStates)}."];
            }
        }
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
        if (request.IsEnabled is { } enabled) seed.IsEnabled = enabled;
        if (request.UserPinned is { } pinned) seed.UserPinned = pinned;
        if (newState is { } state) RecipeSourceHealth.SetState(seed, state, timeProvider.GetUtcNow());

        await db.SaveChangesAsync(ct);
        var count = await db.RecipeDocuments.CountAsync(d => d.SeedId == id, ct);
        return TypedResults.Ok(ToDto(seed, count, crawler));
    }

    private static async Task<Results<NoContent, NotFound>> DeleteSeed(
        Guid id, PulseDbContext db, RecipeCrawlService crawler, CancellationToken ct)
    {
        crawler.Cancel(id);
        // Recipes go with their seed (ON DELETE CASCADE); domain counts change, so scores are refreshed.
        var deleted = await db.RecipeSeeds.Where(s => s.Id == id).ExecuteDeleteAsync(ct);
        if (deleted == 0) return TypedResults.NotFound();
        await crawler.RecalculateAllScoresAsync(ct);
        return TypedResults.NoContent();
    }

    private static async Task<Results<Ok<OpmlImportResultDto>, ProblemHttpResult>> ImportOpml(
        HttpRequest request, PulseDbContext db, SafeUrlValidator urlValidator, CancellationToken ct)
    {
        if (request.ContentLength > MaxOpmlBytes + 64 * 1024)
        {
            return TooLarge();
        }

        byte[]? xml;
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit = MaxOpmlBytes }, ct);
            var file = form.Files.FirstOrDefault();
            if (file is null)
            {
                return TypedResults.Problem("Attach an OPML file.", statusCode: StatusCodes.Status400BadRequest);
            }
            if (file.Length > MaxOpmlBytes) return TooLarge();
            await using var stream = file.OpenReadStream();
            xml = await ReadCappedAsync(stream, ct);
        }
        else
        {
            xml = await ReadCappedAsync(request.Body, ct);
        }
        if (xml is null) return TooLarge();
        if (xml.Length == 0)
        {
            return TypedResults.Problem("The request body is empty.", statusCode: StatusCodes.Status400BadRequest);
        }

        IReadOnlyList<OpmlOutline> outlines;
        try
        {
            outlines = OpmlParser.Parse(xml);
        }
        catch (OpmlParseException ex)
        {
            return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }

        var existing = (await db.RecipeSeeds.Select(s => s.Url).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var added = 0;
        var skipped = 0;
        var rejections = new List<OpmlRejectionDto>();
        foreach (var outline in outlines)
        {
            // A feed (xmlUrl) is crawled as RSS/Atom; an outline with only a page (htmlUrl) becomes a single-page seed.
            var (rawUrl, kind) = outline.XmlUrl is not null
                ? (outline.XmlUrl, RecipeSeedKinds.RssAtom)
                : (outline.HtmlUrl!, RecipeSeedKinds.SinglePage);

            var validation = rawUrl.Length > RecipeModel.MaxUrlLength
                ? SafeUrlValidationResult.Blocked("URL is too long.")
                : await urlValidator.ValidateAsync(rawUrl, ct);
            if (!validation.IsAllowed)
            {
                rejections.Add(new OpmlRejectionDto(outline.Title, rawUrl, validation.Reason ?? "URL is not allowed."));
                continue;
            }

            var url = validation.Uri!.AbsoluteUri;
            if (!existing.Add(url))
            {
                skipped++;
                continue;
            }

            var name = outline.Title ?? validation.Uri.Host;
            db.RecipeSeeds.Add(new RecipeSeed
            {
                Id = Guid.CreateVersion7(),
                Name = name.Length > 200 ? name[..200] : name,
                Url = url,
                Kind = kind,
                DomainHost = RecipeSourceHealth.DomainOf(url),
                DiscoveredVia = DiscoveryChannel.OpmlImport,
            });
            added++;
        }

        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(new OpmlImportResultDto(added, skipped, rejections.Count, rejections.Take(50).ToList()));

        static ProblemHttpResult TooLarge() => TypedResults.Problem(
            "OPML files are limited to 1 MB.", statusCode: StatusCodes.Status413PayloadTooLarge);
    }

    private static async Task<byte[]?> ReadCappedAsync(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxOpmlBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static async Task<Results<Ok<RecipeCrawlResultDto>, NotFound, ProblemHttpResult>> Crawl(
        Guid id, RecipeCrawlService crawler, CancellationToken ct)
    {
        var (outcome, completion) = await crawler.StartCrawlAsync(id, ct);
        return outcome switch
        {
            CrawlStartOutcome.NotFound => TypedResults.NotFound(),
            CrawlStartOutcome.AlreadyRunning => TypedResults.Problem(
                "This seed is already being crawled.", statusCode: StatusCodes.Status409Conflict),
            // The crawl runs independently of this request: closing the page does not stop it; Stop Crawl does.
            _ => TypedResults.Ok(await completion!.WaitAsync(ct)),
        };
    }

    private static Results<Ok<CancelCrawlResultDto>, NotFound> CancelCrawl(Guid id, RecipeCrawlService crawler) =>
        crawler.Cancel(id) ? TypedResults.Ok(new CancelCrawlResultDto(id, true)) : TypedResults.NotFound();

    // ---------------------------------------------------------------- Discovery

    private static async Task<Results<Accepted<RecipeDiscoveryStatusDto>, ValidationProblem, ProblemHttpResult>> Discover(
        HttpRequest http, RecipeDiscoveryOrchestrator orchestrator, MarginaliaDiscoveryService marginalia,
        PulseDbContext db, CancellationToken ct)
    {
        // The body is optional: no body (or {}) runs the next query in the rotation.
        RecipeDiscoverRequest? request = null;
        if (http.ContentLength is > 0 || http.Headers.TransferEncoding.Count > 0)
        {
            try
            {
                request = await http.ReadFromJsonAsync<RecipeDiscoverRequest>(ct);
            }
            catch (JsonException)
            {
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["body"] = ["The request body is not valid JSON."] });
            }
            catch (InvalidOperationException)
            {
                return TypedResults.Problem("Send JSON (Content-Type: application/json).", statusCode: StatusCodes.Status415UnsupportedMediaType);
            }
        }

        var errors = new Dictionary<string, string[]>();
        var query = request?.Query?.Trim();
        if (query is { Length: > DiscoveryQueryState.MaxQueryLength })
        {
            errors["query"] = [$"Keywords are limited to {DiscoveryQueryState.MaxQueryLength} characters."];
        }
        if (request?.Page is < 1 or > MarginaliaDiscoveryService.MaxPage)
        {
            errors["page"] = [$"Page must be between 1 and {MarginaliaDiscoveryService.MaxPage}."];
        }
        if (request?.Count is < 1 or > 100)
        {
            errors["count"] = ["Count must be between 1 and 100."];
        }
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        var normalized = new RecipeDiscoverRequest(string.IsNullOrEmpty(query) ? null : query, request?.Page, request?.Count);
        if (!orchestrator.TryStart(normalized, RecipeRunMode.Manual, out _))
        {
            return TypedResults.Problem("Recipe discovery is already running.", statusCode: StatusCodes.Status409Conflict);
        }
        return TypedResults.Accepted("/api/recipes/discovery-status", await BuildStatusAsync(orchestrator, marginalia, db, ct));
    }

    /// <summary>204 when a run was told to stop (recipes saved so far are kept); 404 when nothing is running.</summary>
    private static Results<NoContent, NotFound> CancelDiscovery(RecipeDiscoveryOrchestrator orchestrator) =>
        orchestrator.Cancel() ? TypedResults.NoContent() : TypedResults.NotFound();

    private static async Task<RecipeDiscoveryStatusDto> GetDiscoveryStatus(
        RecipeDiscoveryOrchestrator orchestrator, MarginaliaDiscoveryService marginalia, PulseDbContext db, CancellationToken ct) =>
        await BuildStatusAsync(orchestrator, marginalia, db, ct);

    private static async Task<RecipeDiscoveryStatusDto> BuildStatusAsync(
        RecipeDiscoveryOrchestrator orchestrator, MarginaliaDiscoveryService marginalia, PulseDbContext db, CancellationToken ct)
    {
        var options = orchestrator.Options;
        var lastRun = await orchestrator.GetLastRunAsync(ct);
        var next = await MarginaliaDiscoveryService.NextQueryAsync(db, ct);
        var queryCount = await db.RecipeDiscoveryQueries.CountAsync(ct);
        var nextQuery = next?.QueryText ?? options.Discovery.StarterQueries.FirstOrDefault();

        var counts = (await db.RecipeSeeds.AsNoTracking().GroupBy(s => s.State)
                .Select(g => new { State = g.Key, Count = g.Count() }).ToListAsync(ct))
            .ToDictionary(x => x.State, x => x.Count);
        var byState = Enum.GetValues<SourceLifecycleState>().ToDictionary(s => s.ToString(), s => counts.GetValueOrDefault(s));

        var autoEnabled = orchestrator.AutoDiscoveryEnabled;
        DateTimeOffset? nextRun = autoEnabled && options.AutoDiscoverOnStartup
            ? lastRun is { } last ? last + options.DiscoveryInterval : null
            : null;
        var rateLimited = marginalia.RateLimitedSinceUtc is not null;
        // The newest problem: this session's last run, else the error stored on a query (survives a restart).
        var lastResult = orchestrator.LastResult;
        var lastError = lastResult is not null
            ? lastResult.Error ?? lastResult.SearchError
            : (await db.RecipeDiscoveryQueries.AsNoTracking().Where(q => q.LastError != null).Select(q => q.LastError).ToListAsync(ct)).FirstOrDefault();
        return new RecipeDiscoveryStatusDto(
            orchestrator.IsRunning, orchestrator.CurrentPhase, lastRun, nextRun, orchestrator.LastResult,
            rateLimited, rateLimited ? marginalia.RateLimitMessage : null, marginalia.UsesPublicKey,
            nextQuery, (next?.LastPageFetched ?? 0) + 1, Math.Max(queryCount, options.Discovery.StarterQueries.Count), byState,
            autoEnabled, options.AutoDiscoverOnStartup, options.DiscoveryIntervalHours, options.CrawlIntervalHours,
            options.LinkGraph.Enabled, lastError, options.Discovery.WibyFallbackEnabled);
    }

    // ---------------------------------------------------------------- Recipes

    private static async Task<Results<Ok<RecipePageDto>, ValidationProblem>> GetRecipes(
        [AsParameters] RecipeQueryParameters p, PulseDbContext db, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var sort = RecipeSort.Normalize(p.Sort);
        if (sort is null) errors["sort"] = [$"Sort must be one of: {string.Join(", ", RecipeSort.All)}."];
        if (p.MaxTotalMinutes is < 1 or > 10_080) errors["maxTotalMinutes"] = ["Max total minutes must be between 1 and 10080."];
        if (p.MinScore is < 0 or > 100) errors["minScore"] = ["Minimum score must be between 0 and 100."];
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        var filter = new RecipeFilter(
            RecipeQuery.Terms(p.Q),
            RecipeQuery.Tokens(p.IncludeIngredients, RecipeQuery.MaxIngredientTokens),
            RecipeQuery.Tokens(p.ExcludeIngredients, RecipeQuery.MaxIngredientTokens),
            p.MaxTotalMinutes, p.JsonLdOnly ?? false, p.MinScore is > 0 ? p.MinScore : null, p.SavedOnly ?? false);

        var page = Math.Max(1, p.Page ?? 1);
        var pageSize = Math.Clamp(p.PageSize ?? DefaultPageSize, 1, MaxPageSize);
        var query = RecipeQuery.Apply(RecipeQuery.Visible(db.RecipeDocuments.AsNoTracking()), filter);
        var total = await query.CountAsync(ct);

        var rows = await RecipeQuery.Sort(query, sort!, db)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(d => new
            {
                d.Id, d.SeedId, d.Title, d.SourceDomain, d.CanonicalUrl, d.Author, d.PublishedUtc, d.CrawledUtc,
                d.TotalMinutes, d.HasStructuredJsonLd, d.AntiSeoScore, d.ScriptTagCount, d.TrackerHeuristicHits,
                d.ExternalLinkCount, d.IngredientsJson, d.InstructionsJson, d.IsSaved,
            })
            .ToListAsync(ct);

        var items = rows.Select(r => new RecipeSummaryDto(
            r.Id, r.SeedId, r.Title, r.SourceDomain, r.CanonicalUrl, r.Author, r.PublishedUtc, r.CrawledUtc, r.TotalMinutes,
            r.HasStructuredJsonLd, r.AntiSeoScore, r.ScriptTagCount, r.TrackerHeuristicHits, r.ExternalLinkCount,
            RecipeJson.Count(r.IngredientsJson), RecipeJson.Count(r.InstructionsJson), r.IsSaved)).ToList();

        return TypedResults.Ok(new RecipePageDto(page, pageSize, total, (int)Math.Ceiling(total / (double)pageSize), items));
    }

    private static async Task<Results<Ok<RecipeDetailDto>, NotFound>> GetRecipe(Guid id, PulseDbContext db, CancellationToken ct) =>
        await db.RecipeDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct) is { } document
            ? TypedResults.Ok(RecipeDetailDto.From(document))
            : TypedResults.NotFound();

    private static async Task<Results<Ok<RecipeDetailDto>, NotFound>> UpdateRecipe(
        Guid id, UpdateRecipeRequest request, PulseDbContext db, CancellationToken ct)
    {
        var document = await db.RecipeDocuments.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (document is null) return TypedResults.NotFound();
        if (request.IsSaved is { } saved) document.IsSaved = saved;
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(RecipeDetailDto.From(document));
    }

    private static async Task<Results<NoContent, NotFound>> DeleteRecipe(
        Guid id, PulseDbContext db, RecipeCrawlService crawler, CancellationToken ct)
    {
        var deleted = await db.RecipeDocuments.Where(d => d.Id == id).ExecuteDeleteAsync(ct);
        if (deleted == 0) return TypedResults.NotFound();
        await crawler.RecalculateAllScoresAsync(ct);
        return TypedResults.NoContent();
    }
}
