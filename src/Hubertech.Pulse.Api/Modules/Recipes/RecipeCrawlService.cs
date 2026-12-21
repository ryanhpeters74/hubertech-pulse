using System.Collections.Concurrent;
using System.Xml;
using System.Xml.Linq;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Recipes;

public sealed record RecipeCrawlResultDto(
    Guid SeedId, string SeedName, int PagesProcessed, int Inserted, int Updated, int Skipped, int Failed,
    bool Cancelled, string? LastError);

public sealed record CrawlStatusDto(
    Guid SeedId, string SeedName, int PagesProcessed, int PagesLimit, int Inserted, int Updated, int Skipped, int Failed,
    DateTimeOffset StartedUtc, bool CancelRequested);

public enum CrawlStartOutcome { Started, AlreadyRunning, NotFound }

/// <summary>
/// Crawls one recipe source at a time, on request (the Crawl now button) or for <see cref="RecipeDiscoveryOrchestrator"/>,
/// which owns all background scheduling.
/// <list type="bullet">
/// <item>Each recipe is committed in its own short <c>SaveChanges</c> with a preliminary score, so stopping a crawl or
/// closing the console keeps everything already fetched.</item>
/// <item>A crawl's token links the user's Stop button with host shutdown and flows into every request, throttle
/// delay and database write.</item>
/// <item>When a crawl finishes or the user stops it, scores across all recipes are recomputed in one transaction
/// (skipped on host shutdown; <c>POST /api/recipes/recalculate-scores</c> repairs that later), and the source's
/// health (<see cref="RecipeSourceHealth"/>) is updated.</item>
/// </list>
/// </summary>
public sealed class RecipeCrawlService(
    IServiceScopeFactory scopeFactory,
    RecipeFetcher fetcher,
    RobotsTxtChecker robots,
    IOptions<DeepRecipesOptions> options,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider,
    ILogger<RecipeCrawlService> logger) : IHostedService
{
    public const string ModuleKey = "recipes";
    public const long MaxPageBytes = 2 * 1024 * 1024;
    public static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(15);
    private const int MaxSitemapChildren = 3;
    private const int MaxDiscoveredUrls = 5000;
    private const int MaxErrorLength = RecipeModel.MaxErrorLength;

    private readonly ConcurrentDictionary<Guid, ActiveCrawl> _active = new();
    private readonly DeepRecipesOptions _options = options.Value;

    public static bool IsStale(RecipeSeed seed, DateTimeOffset now, TimeSpan interval) =>
        seed.IsEnabled && (seed.LastCrawledUtc is null || seed.LastCrawledUtc <= now - interval);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Host shutdown: stops every crawl and waits (within the host's timeout) for them to wind down.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var crawl in _active.Values)
        {
            crawl.Cts.Cancel();
        }
        var running = _active.Values.Select(c => c.Completion).Where(t => t is not null).Cast<Task>().ToArray();
        try
        {
            await Task.WhenAll(running).WaitAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            // Host shutdown timeout reached; every finished recipe is already committed.
        }
    }

    // ------------------------------------------------------------------ Manual coordinator

    public IReadOnlyList<CrawlStatusDto> GetActiveCrawls() =>
        _active.Values
            .OrderBy(c => c.StartedUtc)
            .Select(c => new CrawlStatusDto(c.SeedId, c.SeedName, c.PagesProcessed, c.PagesLimit, c.Inserted, c.Updated,
                c.Skipped, c.Failed, c.StartedUtc, c.CancelRequested))
            .ToList();

    public bool IsCrawling(Guid seedId) => _active.ContainsKey(seedId);

    /// <summary>Signals the crawl for <paramref name="seedId"/> to stop. False when no crawl is running for it.</summary>
    public bool Cancel(Guid seedId)
    {
        if (!_active.TryGetValue(seedId, out var crawl))
        {
            return false;
        }
        crawl.CancelRequested = true;
        crawl.Cts.Cancel();
        return true;
    }

    /// <summary>
    /// Starts a crawl in the background (it is not tied to the caller's request) and returns its completion task.
    /// </summary>
    public async Task<(CrawlStartOutcome Outcome, Task<RecipeCrawlResultDto>? Completion)> StartCrawlAsync(Guid seedId, CancellationToken ct)
    {
        RecipeSeed? seed;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            seed = await scope.ServiceProvider.GetRequiredService<PulseDbContext>().RecipeSeeds.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == seedId, ct);
        }
        if (seed is null)
        {
            return (CrawlStartOutcome.NotFound, null);
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        var crawl = new ActiveCrawl(seed.Id, seed.Name, Math.Clamp(seed.MaxPagesPerCrawl, 1, RecipeSeed.MaxPagesHardCap), timeProvider.GetUtcNow(), cts);
        if (!_active.TryAdd(seed.Id, crawl))
        {
            cts.Dispose();
            return (CrawlStartOutcome.AlreadyRunning, null);
        }

        crawl.Completion = Task.Run(() => RunCrawlAsync(seed, crawl), CancellationToken.None);
        return (CrawlStartOutcome.Started, crawl.Completion);
    }

    private async Task<RecipeCrawlResultDto> RunCrawlAsync(RecipeSeed seed, ActiveCrawl crawl)
    {
        var ct = crawl.Cts.Token;
        var hostStopping = lifetime.ApplicationStopping;
        string? error = null;
        int? sourceStatus = null;
        var sourceFailed = false;
        var cancelled = false;
        try
        {
            var candidates = await DiscoverAsync(seed, crawl, ct);
            crawl.PagesLimit = candidates.Count;
            foreach (var url in candidates)
            {
                ct.ThrowIfCancellationRequested();
                await ProcessPageAsync(seed, url, crawl, ct);
                Interlocked.Increment(ref crawl.PagesProcessed);
            }

            if (crawl.Failed > 0)
            {
                error = $"{crawl.Failed} of {crawl.PagesProcessed} pages failed. Last error: {crawl.LastPageError}";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (Exception ex) when (ex is CrawlFetchException or FeedParseException or XmlException or RecipeDiscoveryException)
        {
            error = ex.Message;
            sourceFailed = true;
            sourceStatus = (ex as RecipeDiscoveryException)?.StatusCode;
            logger.LogWarning("DeepRecipes seed {Seed} failed: {Error}", seed.Name, ex.Message);
        }
        catch (Exception ex)
        {
            error = $"Unexpected error: {ex.Message}";
            sourceFailed = true;
            logger.LogError(ex, "DeepRecipes seed {Seed} failed unexpectedly", seed.Name);
        }

        try
        {
            // On host shutdown, leave preliminary scores in place: finishing quickly matters more than the final pass.
            if (!hostStopping.IsCancellationRequested)
            {
                await RecalculateAllScoresAsync(hostStopping);
                await RecordSeedOutcomeAsync(seed.Id, new CrawlOutcome(error, sourceFailed, sourceStatus, cancelled, crawl.PagesProcessed), hostStopping);
            }
        }
        catch (OperationCanceledException) when (hostStopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "DeepRecipes could not finalize the crawl of {Seed}", seed.Name);
        }
        finally
        {
            _active.TryRemove(seed.Id, out _);
            crawl.Cts.Dispose();
        }

        if (cancelled)
        {
            logger.LogInformation("DeepRecipes crawl of {Seed} stopped after {Pages} pages ({Inserted} new)", seed.Name, crawl.PagesProcessed, crawl.Inserted);
        }
        return new RecipeCrawlResultDto(seed.Id, seed.Name, crawl.PagesProcessed, crawl.Inserted, crawl.Updated, crawl.Skipped,
            crawl.Failed, cancelled, Truncate(error));
    }

    private sealed record CrawlOutcome(string? Error, bool SourceFailed, int? SourceStatus, bool Cancelled, int PagesProcessed);

    private async Task RecordSeedOutcomeAsync(Guid seedId, CrawlOutcome outcome, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var seed = await db.RecipeSeeds.FirstOrDefaultAsync(s => s.Id == seedId, ct);
        if (seed is null)
        {
            return;
        }

        var now = timeProvider.GetUtcNow();
        var stats = (await RecipeSourceHealth.LoadStatsAsync(db, seedId, ct)).GetValueOrDefault(seedId);
        RecipeSourceHealth.ApplyStats(seed, stats);
        seed.DomainHost ??= RecipeSourceHealth.DomainOf(seed.Url);
        var message = Truncate(outcome.Error);

        if (outcome.SourceFailed)
        {
            BackoffPolicy.RecordFailure(seed, now, outcome.SourceStatus, message ?? "The source could not be read.");
        }
        else if (!outcome.Cancelled)
        {
            // A candidate that yielded no recipe clean enough to admit is retired (unless pinned).
            var rejection = RecipeSourceHealth.RecordReadableCrawl(seed, stats, _options.Discovery.MinAntiSeoScoreToAdmit, now);
            seed.LastError = rejection ?? message;
        }
        else
        {
            seed.LastError = message;
        }

        seed.LastCrawledUtc = now;
        await db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ Discovery

    private async Task<IReadOnlyList<string>> DiscoverAsync(RecipeSeed seed, ActiveCrawl crawl, CancellationToken ct)
    {
        var seedUri = new Uri(seed.Url);
        List<string> discovered;
        if (seed.Kind == RecipeSeedKinds.SinglePage)
        {
            return [RecipeExtractor.WithoutFragment(seedUri)];
        }

        var resource = await FetchDiscoveryAsync(seedUri, seed.Kind, ct);
        if (seed.Kind == RecipeSeedKinds.RssAtom)
        {
            using var stream = new MemoryStream(resource.Body);
            discovered = FeedParser.ParseXml(stream, resource.FinalUri).Select(e => e.Url).ToList();
        }
        else
        {
            var sitemap = SitemapParser.Parse(resource.Body);
            discovered = [.. sitemap.PageUrls];
            foreach (var child in sitemap.ChildSitemaps.Take(MaxSitemapChildren))
            {
                if (discovered.Count >= MaxDiscoveredUrls) break;
                if (!Uri.TryCreate(child, UriKind.Absolute, out var childUri)) continue;
                try
                {
                    var childResource = await FetchDiscoveryAsync(childUri, seed.Kind, ct);
                    discovered.AddRange(SitemapParser.Parse(childResource.Body).PageUrls);
                }
                catch (Exception ex) when (ex is CrawlFetchException or XmlException or RecipeDiscoveryException)
                {
                    crawl.LastPageError = ex.Message;
                }
            }
        }

        var candidates = discovered
            .Select(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                ? RecipeExtractor.WithoutFragment(uri) : null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Take(MaxDiscoveredUrls)
            .ToList();

        // Feeds and sitemaps: skip pages already stored, so repeated crawls walk further instead of refetching.
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var known = (await db.RecipeDocuments.AsNoTracking().Where(d => candidates.Contains(d.CanonicalUrl))
            .Select(d => d.CanonicalUrl).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        return candidates.Where(c => !known.Contains(c)).Take(crawl.PagesLimit).ToList();
    }

    private async Task<FetchedResource> FetchDiscoveryAsync(Uri uri, string kind, CancellationToken ct)
    {
        if (!await robots.IsAllowedAsync(uri, ct))
        {
            throw new RecipeDiscoveryException($"robots.txt disallows {uri.AbsolutePath}.");
        }
        var resource = await fetcher.FetchAsync(RecipeFetcher.PageClientName, uri, MaxPageBytes, PageTimeout,
            kind == RecipeSeedKinds.Sitemap
                ? "application/xml, text/xml;q=0.9, */*;q=0.5"
                : "application/rss+xml, application/atom+xml, application/xml;q=0.9, text/xml;q=0.8, */*;q=0.5", ct);
        if (!resource.IsSuccess)
        {
            throw new RecipeDiscoveryException($"HTTP {(int)resource.StatusCode} for {uri.AbsoluteUri}", (int)resource.StatusCode);
        }
        return resource;
    }

    // ------------------------------------------------------------------ Pages

    private async Task ProcessPageAsync(RecipeSeed seed, string url, ActiveCrawl crawl, CancellationToken ct)
    {
        var uri = new Uri(url);
        if (!await robots.IsAllowedAsync(uri, ct))
        {
            Interlocked.Increment(ref crawl.Skipped);
            return;
        }

        FetchedResource page;
        try
        {
            page = await fetcher.FetchAsync(RecipeFetcher.PageClientName, uri, MaxPageBytes, PageTimeout,
                "text/html, application/xhtml+xml;q=0.9, */*;q=0.5", ct);
        }
        catch (CrawlFetchException ex)
        {
            Interlocked.Increment(ref crawl.Failed);
            crawl.LastPageError = ex.Message;
            return;
        }

        if (!page.IsSuccess)
        {
            Interlocked.Increment(ref crawl.Failed);
            crawl.LastPageError = $"HTTP {(int)page.StatusCode} for {url}";
            return;
        }
        if (page.MediaType is not (null or "text/html" or "application/xhtml+xml"))
        {
            Interlocked.Increment(ref crawl.Skipped);
            return;
        }

        var extraction = RecipeExtractor.Extract(page.DecodeText(), page.FinalUri);
        if (extraction.Recipe is null)
        {
            Interlocked.Increment(ref crawl.Skipped);
            return;
        }

        try
        {
            var inserted = await UpsertDocumentAsync(seed.Id, extraction, ct);
            Interlocked.Increment(ref inserted ? ref crawl.Inserted : ref crawl.Updated);
        }
        catch (DbUpdateException ex)
        {
            Interlocked.Increment(ref crawl.Failed);
            crawl.LastPageError = $"Could not save {url}: {ex.InnerException?.Message ?? ex.Message}";
        }
    }

    /// <summary>
    /// Durable per-document commit: its own scope and <c>SaveChanges</c>, scored against the domain counts stored
    /// right now. Returns true when the recipe is new.
    /// </summary>
    public async Task<bool> UpsertDocumentAsync(Guid seedId, RecipeExtraction extraction, CancellationToken ct)
    {
        var recipe = extraction.Recipe!;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();

        var document = await db.RecipeDocuments.FirstOrDefaultAsync(d => d.CanonicalUrl == extraction.CanonicalUrl, ct);
        var isNew = document is null;
        document ??= new RecipeDocument
        {
            Id = Guid.CreateVersion7(),
            SeedId = seedId,
            CanonicalUrl = extraction.CanonicalUrl,
            SourceDomain = RecipeExtractor.SourceDomainOf(new Uri(extraction.CanonicalUrl)),
            Title = recipe.Title,
        };

        document.Title = recipe.Title;
        document.Author = recipe.Author;
        document.PublishedUtc = recipe.PublishedUtc;
        document.CrawledUtc = timeProvider.GetUtcNow();
        document.PrepMinutes = recipe.PrepMinutes;
        document.CookMinutes = recipe.CookMinutes;
        document.TotalMinutes = recipe.TotalMinutes;
        document.YieldText = recipe.YieldText;
        document.IngredientsJson = RecipeJson.Serialize(recipe.Ingredients);
        document.InstructionsJson = RecipeJson.Serialize(recipe.Instructions);
        document.NotesText = recipe.NotesText;
        document.HasStructuredJsonLd = recipe.HasStructuredJsonLd;
        document.PreambleWordCount = extraction.Metrics.PreambleWordCount;
        document.TextToHtmlRatio = extraction.Metrics.TextToHtmlRatio;
        document.ScriptTagCount = extraction.Metrics.ScriptTagCount;
        document.ExternalLinkCount = extraction.Metrics.ExternalLinkCount;
        document.TrackerHeuristicHits = extraction.Metrics.TrackerHeuristicHits;

        var domain = document.SourceDomain;
        var documentId = document.Id;
        var others = await db.RecipeDocuments.CountAsync(d => d.SourceDomain == domain && d.Id != documentId, ct);
        RecipeRanker.Apply(document, others, _options.RankingWeights);

        if (isNew)
        {
            db.RecipeDocuments.Add(document);
        }
        await db.SaveChangesAsync(ct);
        return isNew;
    }

    // ------------------------------------------------------------------ Scores

    /// <summary>Recomputes every recipe's score and breakdown against current domain counts, and each source's yield and average, in one transaction.</summary>
    public async Task<int> RecalculateAllScoresAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var documents = await db.RecipeDocuments.ToListAsync(ct);
        var perDomain = documents.GroupBy(d => d.SourceDomain).ToDictionary(g => g.Key, g => g.Count());
        foreach (var document in documents)
        {
            RecipeRanker.Apply(document, perDomain[document.SourceDomain] - 1, _options.RankingWeights);
        }

        // Each source's yield and average follow its recipes' new scores.
        var perSeed = documents.GroupBy(d => d.SeedId).ToDictionary(g => g.Key, g => new RecipeSourceStats(
            g.Count(), g.Average(d => d.AntiSeoScore), g.Max(d => d.AntiSeoScore), g.Average(d => (double)d.TrackerHeuristicHits)));
        foreach (var seed in await db.RecipeSeeds.ToListAsync(ct))
        {
            RecipeSourceHealth.ApplyStats(seed, perSeed.GetValueOrDefault(seed.Id));
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return documents.Count;
    }

    private static string? Truncate(string? message) =>
        message is null || message.Length <= MaxErrorLength ? message : message[..(MaxErrorLength - 1)] + "…";

    private sealed class ActiveCrawl(Guid seedId, string seedName, int pagesLimit, DateTimeOffset startedUtc, CancellationTokenSource cts)
    {
        public Guid SeedId { get; } = seedId;
        public string SeedName { get; } = seedName;
        public DateTimeOffset StartedUtc { get; } = startedUtc;
        public CancellationTokenSource Cts { get; } = cts;
        public Task<RecipeCrawlResultDto>? Completion { get; set; }
        public volatile bool CancelRequested;
        public volatile string? LastPageError;
        public int PagesLimit = pagesLimit;
        public int PagesProcessed;
        public int Inserted;
        public int Updated;
        public int Skipped;
        public int Failed;
    }
}

public sealed class RecipeDiscoveryException(string message, int? statusCode = null) : Exception(message)
{
    /// <summary>The HTTP status that made the source unreadable, when there was one.</summary>
    public int? StatusCode { get; } = statusCode;
}

public sealed record SitemapContent(IReadOnlyList<string> PageUrls, IReadOnlyList<string> ChildSitemaps);

/// <summary>XML sitemaps (<c>urlset</c> and <c>sitemapindex</c>), DTDs prohibited. Newest <c>lastmod</c> first.</summary>
public static class SitemapParser
{
    private static readonly XNamespace Ns = "http://www.sitemaps.org/schemas/sitemap/0.9";

    public static SitemapContent Parse(byte[] xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            IgnoreComments = true,
        };

        XDocument document;
        try
        {
            using var stream = new MemoryStream(xml);
            using var reader = XmlReader.Create(stream, settings);
            document = XDocument.Load(reader);
        }
        catch (XmlException ex) when (ex.Message.Contains("DTD", StringComparison.OrdinalIgnoreCase))
        {
            throw new RecipeDiscoveryException("Sitemap rejected: DTDs are not allowed.");
        }
        catch (XmlException ex)
        {
            throw new RecipeDiscoveryException($"Sitemap is not valid XML: {ex.Message}");
        }

        var root = document.Root!;
        var ns = root.Name.Namespace == XNamespace.None ? XNamespace.None : Ns;
        if (root.Name.LocalName == "sitemapindex")
        {
            return new SitemapContent([], Ordered(root.Elements(ns + "sitemap"), ns));
        }
        if (root.Name.LocalName == "urlset")
        {
            return new SitemapContent(Ordered(root.Elements(ns + "url"), ns), []);
        }
        throw new RecipeDiscoveryException("Unsupported sitemap: expected <urlset> or <sitemapindex>.");
    }

    private static List<string> Ordered(IEnumerable<XElement> entries, XNamespace ns) =>
        entries
            .Select((e, index) => (
                Loc: e.Element(ns + "loc")?.Value.Trim(),
                LastMod: FeedParser.ParseDate(e.Element(ns + "lastmod")?.Value),
                Index: index))
            .Where(e => !string.IsNullOrEmpty(e.Loc))
            .OrderByDescending(e => e.LastMod.HasValue)
            .ThenByDescending(e => e.LastMod)
            .ThenBy(e => e.Index)
            .Select(e => e.Loc!)
            .ToList();
}
