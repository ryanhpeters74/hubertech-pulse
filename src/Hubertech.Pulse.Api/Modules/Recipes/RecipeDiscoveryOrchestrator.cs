using AngleSharp.Html.Parser;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Recipes;

/// <summary>Optional body of <c>POST /api/recipes/discover</c>. No query = the next query in the rotation.</summary>
public sealed record RecipeDiscoverRequest(string? Query, int? Page, int? Count);

public sealed record RecipeDiscoveryRunResult(
    string? Query,
    int Page,
    int SearchResults,
    int PagesInspected,
    int RecipesAdmitted,
    int SourcesAdded,
    int SourcesPromoted,
    int LinkCandidates,
    int CandidatesProbed,
    int SourcesRefreshed,
    int Healed,
    int Quarantined,
    bool RateLimited,
    bool Cancelled,
    string? Error,
    DateTimeOffset StartedUtc,
    DateTimeOffset FinishedUtc,
    int CandidatesFound = 0,
    int RejectedByRobots = 0,
    int RejectedNoRecipe = 0,
    int RejectedLowScore = 0,
    string? SearchError = null,
    string? Fallback = null,
    int FallbackResults = 0);

/// <summary>What a run does: everything (scheduled), discovery only (user request), or only the source refresh.</summary>
public enum RecipeRunMode
{
    Scheduled,
    Manual,
    RefreshOnly,
}

/// <summary>
/// Keeps DeepRecipes filled without the user doing anything. One run (on launch when due, then every
/// <c>DiscoveryIntervalHours</c>, or on request):
/// <list type="number">
/// <item>Probes Candidate sources queued by the link graph last time (feed autodiscovery, else the page itself).</item>
/// <item>Asks Marginalia for the next rotating query (<see cref="MarginaliaDiscoveryService"/>). HTTP 429 or 503 is reported
/// and the run carries on.</item>
/// <item>Admits result pages that pass <see cref="SafeUrlValidator"/>, robots.txt and extraction, and score at least
/// <c>MinAntiSeoScoreToAdmit</c>; each recipe is saved on its own, and its site becomes a source.</item>
/// <item>Link graph: outbound links on very clean pages (≥ <c>LinkGraph:MinSourceScore</c>) queue new Candidate sites.</item>
/// <item>Refreshes stale RSS/sitemap sources: a 301/308 heals the stored URL, a 404/410 looks for the relocated feed.</item>
/// <item>Recomputes scores (obscurity) and source health, quarantining bloated or tracker-heavy sites unless pinned,
/// also when the run is cancelled.</item>
/// </list>
/// </summary>
public sealed class RecipeDiscoveryOrchestrator(
    IServiceScopeFactory scopeFactory,
    MarginaliaDiscoveryService marginalia,
    WibyDiscoveryService wiby,
    RecipeCrawlService crawler,
    RecipeFetcher fetcher,
    RobotsTxtChecker robots,
    SafeUrlValidator validator,
    ResilientHttpFetcher resilientFetcher,
    FeedAutodiscoveryService feedDiscovery,
    LiveActivityTracker activity,
    IOptions<DeepRecipesOptions> options,
    IOptions<AutoDiscoveryOptions> discoveryOptions,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider,
    ILogger<RecipeDiscoveryOrchestrator> logger) : BackgroundService
{
    public const string ModuleKey = RecipeCrawlService.ModuleKey;
    public const string LastRunKey = "recipes.discovery.last-run-utc";

    /// <summary>Pages read from a new candidate source on its first crawl.</summary>
    public const int CandidateMaxPages = 10;

    public const int MaxCandidateProbesPerRun = 10;
    private static readonly TimeSpan MaxTick = TimeSpan.FromMinutes(15);

    /// <summary>Social, shopping, video, ad and big-platform hosts that are never recipe sources.</summary>
    private static readonly string[] SkippedLinkHosts =
    [
        "twitter.com", "x.com", "t.co", "facebook.com", "fb.me", "instagram.com", "threads.net", "linkedin.com",
        "pinterest.com", "pin.it", "reddit.com", "tiktok.com", "youtube.com", "youtu.be", "vimeo.com", "twitch.tv",
        "bsky.app", "mastodon.social", "tumblr.com", "whatsapp.com", "telegram.org", "discord.gg", "discord.com",
        "amazon.com", "amzn.to", "amazon.co.uk", "ebay.com", "etsy.com", "walmart.com", "target.com", "instacart.com",
        "shareasale.com", "skimlinks.com", "rstyle.me", "linksynergy.com", "awin1.com", "bit.ly", "tinyurl.com",
        "google.com", "goo.gl", "apple.com", "microsoft.com", "wikipedia.org", "wikimedia.org", "archive.org",
        "patreon.com", "ko-fi.com", "buymeacoffee.com", "paypal.com", "substack.com", "medium.com", "wordpress.com",
        "wordpress.org", "blogger.com", "gravatar.com", "feedburner.com", "creativecommons.org", "w3.org",
        "github.com", "gitlab.com", "cloudflare.com", "jsdelivr.net", "unpkg.com", "googleapis.com", "gstatic.com",
    ];

    private readonly DeepRecipesOptions _options = options.Value;
    private readonly object _gate = new();
    private Task<RecipeDiscoveryRunResult>? _current;
    private CancellationTokenSource? _cts;
    private volatile string? _phase;

    public RecipeDiscoveryRunResult? LastResult { get; private set; }

    public DeepRecipesOptions Options => _options;

    /// <summary>The global <c>AutoDiscovery:Enabled</c> kill switch (manual runs work either way).</summary>
    public bool AutoDiscoveryEnabled => discoveryOptions.Value.Enabled;

    public bool IsRunning => _current is { IsCompleted: false };

    public string? CurrentPhase => IsRunning ? _phase : null;

    // ------------------------------------------------------------------ Schedule

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!discoveryOptions.Value.Enabled)
        {
            logger.LogInformation("AutoDiscovery is disabled; DeepRecipes discovery and re-crawling will not run in the background");
            return;
        }
        if (!_options.AutoDiscoverOnStartup && !_options.ScheduledCrawlingEnabled)
        {
            logger.LogInformation("DeepRecipes background work is off (AutoDiscoverOnStartup = false, CrawlIntervalHours = 0)");
            return;
        }

        try
        {
            activity.Begin(ModuleKey, "Starting", "Recipe discovery starts shortly");
            var delay = _options.StartupDelaySeconds is { } seconds
                ? TimeSpan.FromSeconds(Math.Max(0, seconds))
                : discoveryOptions.Value.StartupDelay;
            await Task.Delay(delay, timeProvider, stoppingToken);
            if (!await RunCycleAsync(stoppingToken))
            {
                activity.Complete(ModuleKey, "Recipe sources are up to date");
            }

            var period = new[] { MaxTick, _options.DiscoveryInterval, _options.CrawlInterval }.Min();
            using var timer = new PeriodicTimer(period, timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunCycleAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Console closed / Ctrl+C.
        }
    }

    /// <summary>Runs whatever is due. False when nothing was.</summary>
    public async Task<bool> RunCycleAsync(CancellationToken ct)
    {
        RecipeRunMode? mode = null;
        if (_options.AutoDiscoverOnStartup && await IsDiscoveryDueAsync(ct))
        {
            mode = RecipeRunMode.Scheduled;
        }
        else if (_options.ScheduledCrawlingEnabled && await AnySourceDueAsync(ct))
        {
            mode = RecipeRunMode.RefreshOnly;
        }
        if (mode is null)
        {
            return false;
        }

        TryStart(null, mode.Value, out var completion);
        await completion.WaitAsync(ct);
        return true;
    }

    public async Task<bool> IsDiscoveryDueAsync(CancellationToken ct)
    {
        var last = await GetLastRunAsync(ct);
        return last is null || last <= timeProvider.GetUtcNow() - _options.DiscoveryInterval;
    }

    public async Task<DateTimeOffset?> GetLastRunAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await AutodeskSettings.GetTimeAsync(scope.ServiceProvider.GetRequiredService<PulseDbContext>(), LastRunKey, ct);
    }

    private async Task<bool> AnySourceDueAsync(CancellationToken ct) => (await LoadDueRefreshSourcesAsync(ct)).Count > 0;

    // ------------------------------------------------------------------ Start / cancel

    /// <summary>
    /// Starts a run in the background unless one is already going (then <paramref name="completion"/> is that run).
    /// The activity tracker shows it as running before this returns.
    /// </summary>
    public bool TryStart(RecipeDiscoverRequest? request, RecipeRunMode mode, out Task<RecipeDiscoveryRunResult> completion)
    {
        lock (_gate)
        {
            if (_current is { IsCompleted: false } running)
            {
                completion = running;
                return false;
            }
            _cts?.Dispose();
            _cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            var token = _cts.Token;
            _phase = mode == RecipeRunMode.RefreshOnly ? "Refreshing sources" : "Discovering";
            activity.Begin(ModuleKey, _phase, mode == RecipeRunMode.RefreshOnly
                ? "Re-checking recipe feeds and sitemaps"
                : "Looking for new recipe sites");
            _current = Task.Run(() => RunAsync(request, mode, token), CancellationToken.None);
            completion = _current;
            return true;
        }
    }

    /// <summary>Stops the current run; recipes already saved stay. False when nothing is running.</summary>
    public bool Cancel()
    {
        lock (_gate)
        {
            if (_current is not { IsCompleted: false })
            {
                return false;
            }
            _cts?.Cancel();
            return true;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Cancel();
        await base.StopAsync(cancellationToken);
    }

    // ------------------------------------------------------------------ Run

    private sealed class RunCounters
    {
        public int SearchResults;
        public int PagesInspected;
        public int RecipesAdmitted;
        public int SourcesAdded;
        public int SourcesPromoted;
        public int LinkCandidates;
        public int CandidatesProbed;
        public int SourcesRefreshed;
        public int Healed;
        public int Quarantined;
        public int CandidatesFound;
        public int RejectedByRobots;
        public int RejectedNoRecipe;
        public int RejectedLowScore;
        public string? SearchError;
        public string? Fallback;
        public int FallbackResults;
    }

    private sealed record LinkSource(Uri PageUri, string Html);

    private async Task<RecipeDiscoveryRunResult> RunAsync(RecipeDiscoverRequest? request, RecipeRunMode mode, CancellationToken ct)
    {
        var started = timeProvider.GetUtcNow();
        var hostStopping = lifetime.ApplicationStopping;
        var counters = new RunCounters();
        string? query = null;
        var page = 0;
        var rateLimited = false;
        var cancelled = false;
        string? error = null;

        try
        {
            await BackfillDomainHostsAsync(ct);
            if (mode != RecipeRunMode.RefreshOnly)
            {
                if (request?.Query is null)
                {
                    await ProbeCandidatesAsync(counters, ct);
                }

                SetPhase("Searching");
                var (queryId, search) = await SearchAsync(request, ct);
                if (search is not null)
                {
                    (query, page, rateLimited) = (search.Query, search.Page, search.RateLimited);
                    counters.SearchResults = search.Results.Count;
                    activity.Report(ModuleKey, message: search.RateLimited ? marginalia.RateLimitMessage
                        : search.Succeeded ? $"Marginalia found {search.Results.Count} pages for “{search.Query}”"
                        : search.Error, discovered: search.Results.Count);
                    if (!search.Succeeded && !search.RateLimited)
                    {
                        error = search.Error;
                    }
                    counters.SearchError = search.Error;

                    var hits = search.Results;
                    if (wiby.Enabled && (!search.Succeeded || hits.Count == 0))
                    {
                        hits = await WibyFallbackAsync(search, counters, ct);
                    }
                    counters.CandidatesFound = hits.Count;

                    var linkSources = new List<LinkSource>();
                    if (hits.Count > 0)
                    {
                        SetPhase("Reading pages");
                        try
                        {
                            await AdmitAsync(hits, counters, linkSources, ct);
                        }
                        finally
                        {
                            await AddRecipesFoundAsync(queryId, counters.RecipesAdmitted, hostStopping);
                        }
                    }

                    if (_options.LinkGraph.Enabled && linkSources.Count > 0)
                    {
                        SetPhase("Following links");
                        await QueueLinkCandidatesAsync(linkSources, counters, ct);
                    }
                }
            }

            if (mode != RecipeRunMode.Manual && _options.ScheduledCrawlingEnabled)
            {
                SetPhase("Refreshing sources");
                await RefreshSourcesAsync(counters, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            error = $"Unexpected error: {ex.Message}";
            logger.LogError(ex, "DeepRecipes discovery failed");
        }

        // Also after a cancel: obscurity and source health must reflect every recipe saved so far.
        if (!hostStopping.IsCancellationRequested)
        {
            try
            {
                SetPhase("Scoring");
                await crawler.RecalculateAllScoresAsync(hostStopping);
                counters.Quarantined += await ApplyHealthAsync(hostStopping);
                if (mode != RecipeRunMode.RefreshOnly)
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var now = timeProvider.GetUtcNow();
                    await AutodeskSettings.SetTimeAsync(scope.ServiceProvider.GetRequiredService<PulseDbContext>(), LastRunKey, now, now, hostStopping);
                }
            }
            catch (OperationCanceledException) when (hostStopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "DeepRecipes could not finalize the discovery run");
            }
        }

        var result = new RecipeDiscoveryRunResult(query, page, counters.SearchResults, counters.PagesInspected,
            counters.RecipesAdmitted, counters.SourcesAdded, counters.SourcesPromoted, counters.LinkCandidates,
            counters.CandidatesProbed, counters.SourcesRefreshed, counters.Healed, counters.Quarantined, rateLimited,
            cancelled, error, started, timeProvider.GetUtcNow(), counters.CandidatesFound, counters.RejectedByRobots,
            counters.RejectedNoRecipe, counters.RejectedLowScore, counters.SearchError, counters.Fallback, counters.FallbackResults);
        LastResult = result;
        activity.Complete(ModuleKey, Describe(result));
        return result;
    }

    private void SetPhase(string phase)
    {
        _phase = phase;
        activity.Report(ModuleKey, phase: phase);
    }

    public static string Describe(RecipeDiscoveryRunResult r)
    {
        var parts = new List<string>();
        if (r.Query is not null)
        {
            parts.Add(r.RateLimited && r.Fallback is null ? "Marginalia was rate limited" : $"{r.RecipesAdmitted} new {(r.RecipesAdmitted == 1 ? "recipe" : "recipes")} from “{r.Query}”");
            if (r.Fallback is not null) parts.Add($"{r.FallbackResults} {(r.FallbackResults == 1 ? "hit" : "hits")} from {r.Fallback}");
        }
        if (r.SourcesAdded > 0) parts.Add($"{r.SourcesAdded} new {(r.SourcesAdded == 1 ? "site" : "sites")}");
        if (r.LinkCandidates > 0) parts.Add($"{r.LinkCandidates} queued from links");
        if (r.SourcesRefreshed > 0) parts.Add($"{r.SourcesRefreshed} refreshed");
        if (r.Healed > 0) parts.Add($"{r.Healed} healed");
        if (r.Quarantined > 0) parts.Add($"{r.Quarantined} quarantined");
        var summary = parts.Count == 0 ? "Recipe sources are up to date" : string.Join(", ", parts);
        return r.Cancelled ? $"Stopped: {summary}" : summary;
    }

    /// <summary>Sources stored before DomainHost existed: fill it from the URL so domain matching sees them.</summary>
    private async Task BackfillDomainHostsAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var missing = await db.RecipeSeeds.Where(s => s.DomainHost == null).ToListAsync(ct);
        foreach (var seed in missing)
        {
            seed.DomainHost = RecipeSourceHealth.DomainOf(seed.Url);
        }
        if (missing.Count > 0)
        {
            await db.SaveChangesAsync(ct);
        }
    }

    // ------------------------------------------------------------------ 1. Candidates

    private async Task ProbeCandidatesAsync(RunCounters counters, CancellationToken ct)
    {
        List<RecipeSeed> candidates;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
            var now = timeProvider.GetUtcNow();
            candidates = (await db.RecipeSeeds.AsNoTracking()
                    .Where(s => s.State == SourceLifecycleState.Candidate && s.IsEnabled)
                    .ToListAsync(ct))
                .Where(s => BackoffPolicy.IsDue(s, now))
                .OrderBy(s => s.Id)
                .Take(MaxCandidateProbesPerRun)
                .ToList();
        }
        if (candidates.Count == 0)
        {
            return;
        }

        SetPhase("Checking candidate sites");
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            counters.CandidatesProbed++;
            if (candidate.Kind == RecipeSeedKinds.SinglePage)
            {
                await TryUpgradeToFeedAsync(candidate.Id, candidate.Url, ct);
            }
            await CrawlAndWaitAsync(candidate.Id, ct);
            if (await StateOfAsync(candidate.Id, ct) == SourceLifecycleState.Active)
            {
                counters.SourcesPromoted++;
                activity.Report(ModuleKey, message: $"{candidate.Name} became an active source", added: 1);
            }
        }
    }

    /// <summary>One feed-autodiscovery probe: a page that advertises an RSS/Atom feed turns its source into a feed source.</summary>
    private async Task<bool> TryUpgradeToFeedAsync(Guid seedId, string pageUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri) || !await robots.IsAllowedAsync(pageUri, ct))
        {
            return false;
        }
        var discovery = await feedDiscovery.DiscoverAsync(pageUrl, ct);
        foreach (var feed in discovery.Feeds)
        {
            if (!await robots.IsAllowedAsync(feed, ct))
            {
                continue;
            }
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
            if (await db.RecipeSeeds.AnyAsync(s => s.Url == feed.AbsoluteUri, ct))
            {
                continue;
            }
            var seed = await db.RecipeSeeds.FirstOrDefaultAsync(s => s.Id == seedId, ct);
            if (seed is null)
            {
                return false;
            }
            seed.Url = feed.AbsoluteUri;
            seed.Kind = RecipeSeedKinds.RssAtom;
            await db.SaveChangesAsync(ct);
            return true;
        }
        return false;
    }

    private async Task CrawlAndWaitAsync(Guid seedId, CancellationToken ct)
    {
        var (outcome, completion) = await crawler.StartCrawlAsync(seedId, ct);
        if (outcome != CrawlStartOutcome.Started || completion is null)
        {
            return;
        }
        // Stopping the run stops this crawl too; waiting for it keeps its committed recipes and outcome consistent.
        await using (ct.Register(() => crawler.Cancel(seedId)))
        {
            await completion;
        }
        ct.ThrowIfCancellationRequested();
    }

    private async Task<SourceLifecycleState?> StateOfAsync(Guid seedId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PulseDbContext>().RecipeSeeds.AsNoTracking()
            .Where(s => s.Id == seedId).Select(s => (SourceLifecycleState?)s.State).FirstOrDefaultAsync(ct);
    }

    // ------------------------------------------------------------------ 2. Marginalia

    private async Task<(Guid? QueryId, MarginaliaSearchOutcome? Outcome)> SearchAsync(RecipeDiscoverRequest? request, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        await marginalia.SeedStarterQueriesAsync(db, ct);

        DiscoveryQueryState? state;
        if (request?.Query is { } custom)
        {
            state = await MarginaliaDiscoveryService.GetOrAddQueryAsync(db, custom, ct);
        }
        else
        {
            var next = await MarginaliaDiscoveryService.NextQueryAsync(db, ct);
            state = next is null ? null : await db.RecipeDiscoveryQueries.FirstAsync(q => q.Id == next.Id, ct);
        }
        if (state is null)
        {
            return (null, null);
        }

        var page = request?.Page ?? state.LastPageFetched + 1;
        activity.Report(ModuleKey, message: $"Searching Marginalia for “{state.QueryText}” (page {page})");
        var outcome = await marginalia.SearchAsync(state.QueryText, page, request?.Count, ct);
        MarginaliaDiscoveryService.RecordRun(state, outcome, timeProvider.GetUtcNow());
        await db.SaveChangesAsync(ct);
        return (state.Id, outcome);
    }

    /// <summary>Asks Wiby for the same query and page; never advances the Marginalia rotation.</summary>
    private async Task<IReadOnlyList<MarginaliaResult>> WibyFallbackAsync(MarginaliaSearchOutcome search, RunCounters counters, CancellationToken ct)
    {
        activity.Report(ModuleKey, message: $"Searching Wiby for “{search.Query}” (page {search.Page})");
        var outcome = await wiby.SearchAsync(search.Query, search.Page, ct);
        counters.Fallback = "Wiby";
        counters.FallbackResults = outcome.Results.Count;
        if (!outcome.Succeeded)
        {
            counters.SearchError = counters.SearchError is null ? outcome.Error : $"{counters.SearchError} {outcome.Error}";
        }
        activity.Report(ModuleKey, message: outcome.Succeeded ? $"Wiby found {outcome.Results.Count} pages for “{search.Query}”" : outcome.Error,
            discovered: outcome.Results.Count);
        var known = search.Results.Select(r => r.Url).ToHashSet(StringComparer.Ordinal);
        return [.. search.Results, .. outcome.Results.Where(r => known.Add(r.Url))];
    }

    private async Task AddRecipesFoundAsync(Guid? queryId, int admitted, CancellationToken ct)
    {
        if (queryId is not { } id || admitted == 0)
        {
            return;
        }
        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PulseDbContext>().RecipeDiscoveryQueries
            .Where(q => q.Id == id)
            .ExecuteUpdateAsync(q => q.SetProperty(x => x.RecipesFound, x => x.RecipesFound + admitted), ct);
    }

    // ------------------------------------------------------------------ 3. Admission

    private async Task AdmitAsync(IReadOnlyList<MarginaliaResult> results, RunCounters counters, List<LinkSource> linkSources, CancellationToken ct)
    {
        var minAdmit = _options.Discovery.MinAntiSeoScoreToAdmit;
        HashSet<string> blockedDomains;
        HashSet<string> knownUrls;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
            blockedDomains = (await db.RecipeSeeds.AsNoTracking()
                    .Where(s => !s.UserPinned && (s.State == SourceLifecycleState.Quarantined || s.State == SourceLifecycleState.Retired))
                    .Select(s => s.DomainHost)
                    .ToListAsync(ct))
                .OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var urls = results.Select(r => r.Url).ToList();
            knownUrls = (await db.RecipeDocuments.AsNoTracking().Where(d => urls.Contains(d.CanonicalUrl))
                .Select(d => d.CanonicalUrl).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        }

        foreach (var result in results)
        {
            if (counters.PagesInspected >= _options.Discovery.MaxPagesInspectedPerRun)
            {
                break;
            }
            ct.ThrowIfCancellationRequested();
            var uri = new Uri(result.Url);
            if (knownUrls.Contains(result.Url) || blockedDomains.Contains(RecipeExtractor.SourceDomainOf(uri)))
            {
                continue;
            }
            var check = await validator.ValidateAsync(result.Url, ct);
            if (!check.IsAllowed || check.Uri is null)
            {
                continue;
            }
            if (!await robots.IsAllowedAsync(check.Uri, ct))
            {
                counters.RejectedByRobots++;
                continue;
            }

            counters.PagesInspected++;
            activity.Report(ModuleKey, message: $"Reading {uri.Host}");
            FetchedResource page;
            try
            {
                page = await fetcher.FetchAsync(RecipeFetcher.PageClientName, check.Uri, RecipeCrawlService.MaxPageBytes,
                    RecipeCrawlService.PageTimeout, "text/html, application/xhtml+xml;q=0.9, */*;q=0.5", ct);
            }
            catch (CrawlFetchException)
            {
                continue;
            }
            if (!page.IsSuccess)
            {
                continue;
            }
            if (page.MediaType is not (null or "text/html" or "application/xhtml+xml"))
            {
                counters.RejectedNoRecipe++;
                continue;
            }

            var html = page.DecodeText();
            var extraction = RecipeExtractor.Extract(html, page.FinalUri);
            if (extraction.Recipe is not { Ingredients.Count: > 0, Instructions.Count: > 0 })
            {
                counters.RejectedNoRecipe++;
                continue;
            }
            var canonical = new Uri(extraction.CanonicalUrl);
            var domain = RecipeExtractor.SourceDomainOf(canonical);
            if (blockedDomains.Contains(domain))
            {
                continue;
            }

            var score = await ProvisionalScoreAsync(extraction, domain, ct);
            if (score >= _options.LinkGraph.MinSourceScore)
            {
                linkSources.Add(new LinkSource(page.FinalUri, html));
            }
            if (score < minAdmit)
            {
                counters.RejectedLowScore++;
                continue;
            }

            var (seedId, created) = await EnsureSourceAsync(domain, canonical, ct);
            if (created)
            {
                counters.SourcesAdded++;
            }
            if (await crawler.UpsertDocumentAsync(seedId, extraction, ct))
            {
                counters.RecipesAdmitted++;
                activity.Report(ModuleKey, message: $"Added “{extraction.Recipe.Title}” from {domain}", added: 1);
            }
            if (await PromoteAsync(seedId, ct))
            {
                counters.SourcesPromoted++;
            }
        }
    }

    private async Task<double> ProvisionalScoreAsync(RecipeExtraction extraction, string domain, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var others = await db.RecipeDocuments.CountAsync(d => d.SourceDomain == domain && d.CanonicalUrl != extraction.CanonicalUrl, ct);
        var recipe = extraction.Recipe!;
        var m = extraction.Metrics;
        return RecipeRanker.Score(new RankingInput(recipe.Ingredients.Count, recipe.Instructions.Count, recipe.HasStructuredJsonLd,
            m.TextToHtmlRatio, m.ScriptTagCount, m.TrackerHeuristicHits, m.ExternalLinkCount, m.PreambleWordCount, others),
            _options.RankingWeights).Score;
    }

    /// <summary>
    /// The source for <paramref name="domain"/>: the existing one, or a new Candidate for the site (its feed when the
    /// home page advertises one, found with a single autodiscovery probe; otherwise the site root as a single page).
    /// </summary>
    private async Task<(Guid SeedId, bool Created)> EnsureSourceAsync(string domain, Uri page, CancellationToken ct)
    {
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var existing = await scope.ServiceProvider.GetRequiredService<PulseDbContext>().RecipeSeeds.AsNoTracking()
                .Where(s => s.DomainHost == domain).OrderBy(s => s.Id).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
            if (existing is { } id)
            {
                return (id, false);
            }
        }

        var root = new Uri(page.GetLeftPart(UriPartial.Authority) + "/");
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
            // A seed with this exact URL but no domain yet (e.g. created before DomainHost existed) is reused.
            var byUrl = await db.RecipeSeeds.FirstOrDefaultAsync(s => s.Url == root.AbsoluteUri, ct);
            if (byUrl is not null)
            {
                byUrl.DomainHost ??= domain;
                await db.SaveChangesAsync(ct);
                return (byUrl.Id, false);
            }
            var seed = new RecipeSeed
            {
                Id = Guid.CreateVersion7(),
                Name = domain,
                Url = root.AbsoluteUri,
                Kind = RecipeSeedKinds.SinglePage,
                MaxPagesPerCrawl = CandidateMaxPages,
                State = SourceLifecycleState.Candidate,
                StateChangedUtc = timeProvider.GetUtcNow(),
                DiscoveredVia = DiscoveryChannel.Marginalia,
                DomainHost = domain,
            };
            db.RecipeSeeds.Add(seed);
            await db.SaveChangesAsync(ct);
            await TryUpgradeToFeedAsync(seed.Id, root.AbsoluteUri, ct);
            return (seed.Id, true);
        }
    }

    /// <summary>Refreshes the source's stats; a Candidate that now holds an admitted recipe becomes Active.</summary>
    private async Task<bool> PromoteAsync(Guid seedId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var seed = await db.RecipeSeeds.FirstOrDefaultAsync(s => s.Id == seedId, ct);
        if (seed is null)
        {
            return false;
        }
        var stats = (await RecipeSourceHealth.LoadStatsAsync(db, seedId, ct)).GetValueOrDefault(seedId);
        RecipeSourceHealth.ApplyStats(seed, stats);
        var promoted = false;
        if (seed.State == SourceLifecycleState.Candidate && stats is not null && stats.BestScore >= _options.Discovery.MinAntiSeoScoreToAdmit)
        {
            BackoffPolicy.RecordSuccess(seed, timeProvider.GetUtcNow(), httpStatus: 200, enforceQuality: false);
            promoted = true;
        }
        await db.SaveChangesAsync(ct);
        return promoted;
    }

    // ------------------------------------------------------------------ 4. Link graph

    public static bool IsSkippedLinkHost(string host) =>
        SkippedLinkHosts.Any(h => host.Equals(h, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase))
        || RecipeExtractor.TrackerPatterns.Any(p => !p.Contains('/') && host.Contains(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Absolute http(s) links in <c>&lt;a href&gt;</c> that leave the page's own site (registrable domain), one per host
    /// (so separate blogs on a shared platform such as <c>*.blogspot.com</c> stay separate).
    /// </summary>
    public static IReadOnlyList<Uri> ExtractOutboundLinks(string html, Uri pageUri)
    {
        var document = new HtmlParser().ParseDocument(html);
        var own = RecipeExtractor.RegistrableDomain(pageUri.IdnHost);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var links = new List<Uri>();
        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            if (!Uri.TryCreate(pageUri, anchor.GetAttribute("href"), out var target)
                || (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps)
                || target.IsLoopback
                || string.IsNullOrEmpty(target.IdnHost))
            {
                continue;
            }
            if (string.Equals(RecipeExtractor.RegistrableDomain(target.IdnHost), own, StringComparison.OrdinalIgnoreCase)
                || IsSkippedLinkHost(target.IdnHost)
                || !seen.Add(RecipeExtractor.SourceDomainOf(target)))
            {
                continue;
            }
            links.Add(new UriBuilder(target) { Fragment = string.Empty }.Uri);
        }
        return links;
    }

    private async Task QueueLinkCandidatesAsync(IReadOnlyList<LinkSource> sources, RunCounters counters, CancellationToken ct)
    {
        var limit = _options.LinkGraph.MaxNewDomainsPerRun;
        if (limit <= 0)
        {
            return;
        }

        HashSet<string> tracked;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
            var hosts = await db.RecipeSeeds.AsNoTracking().Select(s => s.DomainHost).ToListAsync(ct);
            var domains = await db.RecipeDocuments.AsNoTracking().Select(d => d.SourceDomain).Distinct().ToListAsync(ct);
            tracked = hosts.OfType<string>().Concat(domains).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        foreach (var link in sources.SelectMany(s => ExtractOutboundLinks(s.Html, s.PageUri)))
        {
            if (counters.LinkCandidates >= limit)
            {
                break;
            }
            ct.ThrowIfCancellationRequested();
            if (!tracked.Add(RecipeExtractor.SourceDomainOf(link)))
            {
                continue;
            }
            var check = await validator.ValidateAsync(link.AbsoluteUri, ct);
            if (!check.IsAllowed || check.Uri is null || !await robots.IsAllowedAsync(check.Uri, ct))
            {
                continue;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
            var url = check.Uri.AbsoluteUri;
            if (await db.RecipeSeeds.AnyAsync(s => s.Url == url, ct))
            {
                continue;
            }
            var domain = RecipeExtractor.SourceDomainOf(check.Uri);
            db.RecipeSeeds.Add(new RecipeSeed
            {
                Id = Guid.CreateVersion7(),
                Name = domain,
                Url = url,
                Kind = RecipeSeedKinds.SinglePage,
                MaxPagesPerCrawl = CandidateMaxPages,
                State = SourceLifecycleState.Candidate,
                StateChangedUtc = timeProvider.GetUtcNow(),
                DiscoveredVia = DiscoveryChannel.LinkCrawl,
                DomainHost = domain,
            });
            await db.SaveChangesAsync(ct);
            counters.LinkCandidates++;
            activity.Report(ModuleKey, message: $"Queued {domain} from an outbound link", discovered: 1);
        }
    }

    // ------------------------------------------------------------------ 5. Freshness

    private async Task<List<RecipeSeed>> LoadDueRefreshSourcesAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var now = timeProvider.GetUtcNow();
        return (await db.RecipeSeeds.AsNoTracking()
                .Where(s => s.IsEnabled
                    && (s.State == SourceLifecycleState.Active || s.State == SourceLifecycleState.Stale)
                    && (s.Kind == RecipeSeedKinds.RssAtom || s.Kind == RecipeSeedKinds.Sitemap))
                .ToListAsync(ct))
            .Where(s => RecipeCrawlService.IsStale(s, now, _options.CrawlInterval) && BackoffPolicy.IsDue(s, now))
            .OrderBy(s => s.LastCrawledUtc ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task RefreshSourcesAsync(RunCounters counters, CancellationToken ct)
    {
        foreach (var source in await LoadDueRefreshSourcesAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (crawler.IsCrawling(source.Id))
            {
                continue;
            }
            activity.Report(ModuleKey, message: $"Checking {source.Name}");
            var (readable, healed) = await CheckAndHealAsync(source, ct);
            if (healed)
            {
                counters.Healed++;
                activity.Report(ModuleKey, healed: 1);
            }
            if (readable)
            {
                await CrawlAndWaitAsync(source.Id, ct);
                counters.SourcesRefreshed++;
            }
        }
    }

    /// <summary>
    /// Checks the stored feed/sitemap URL before crawling it. 301/308 → the new URL is stored; 404/410 → the site's
    /// home page is scanned for the feed it advertises now. Failures go through <see cref="BackoffPolicy"/>.
    /// </summary>
    private async Task<(bool Readable, bool Healed)> CheckAndHealAsync(RecipeSeed source, CancellationToken ct)
    {
        var uri = new Uri(source.Url);
        if (!await robots.IsAllowedAsync(uri, ct))
        {
            await RecordSourceFailureAsync(source.Id, null, $"robots.txt disallows {uri.AbsolutePath}.", ct);
            return (false, false);
        }

        var result = await resilientFetcher.FetchAsync(new FetchRequest(source.Url)
        {
            Accept = source.Kind == RecipeSeedKinds.Sitemap
                ? "application/xml, text/xml;q=0.9, */*;q=0.5"
                : "application/rss+xml, application/atom+xml, application/xml;q=0.9, text/xml;q=0.8, */*;q=0.5",
            MaxResponseBytes = RecipeCrawlService.MaxPageBytes,
            Timeout = RecipeCrawlService.PageTimeout,
        }, ct);

        if (result.PermanentRedirectUrl is { } moved && (result.IsSuccess || result.NotModified))
        {
            return (true, await MoveSourceAsync(source.Id, moved.AbsoluteUri, ct));
        }
        if (result.IsSuccess || result.NotModified)
        {
            return (true, false);
        }
        if (result.StatusCode is 404 or 410 && source.Kind == RecipeSeedKinds.RssAtom)
        {
            // Scans the feed's own origin for the feed it advertises now.
            var recovery = await feedDiscovery.RecoverRelocatedFeedAsync(source.Url, ct);
            foreach (var feed in recovery.Feeds)
            {
                if (await robots.IsAllowedAsync(feed, ct) && await MoveSourceAsync(source.Id, feed.AbsoluteUri, ct))
                {
                    return (true, true);
                }
            }
        }

        var error = result.StatusCode is { } status ? $"HTTP {status} for {source.Url}" : result.Error ?? "The source could not be fetched.";
        await RecordSourceFailureAsync(source.Id, result.StatusCode, error, ct);
        return (false, false);
    }

    private async Task<bool> MoveSourceAsync(Guid seedId, string newUrl, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var seed = await db.RecipeSeeds.FirstOrDefaultAsync(s => s.Id == seedId, ct);
        if (seed is null || seed.Url == newUrl || await db.RecipeSeeds.AnyAsync(s => s.Url == newUrl && s.Id != seedId, ct))
        {
            return false;
        }
        logger.LogInformation("DeepRecipes source {Source} moved from {Old} to {New}", seed.Name, seed.Url, newUrl);
        seed.Url = newUrl;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task RecordSourceFailureAsync(Guid seedId, int? status, string error, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var seed = await db.RecipeSeeds.FirstOrDefaultAsync(s => s.Id == seedId, ct);
        if (seed is null)
        {
            return;
        }
        var now = timeProvider.GetUtcNow();
        BackoffPolicy.RecordFailure(seed, now, status, error);
        seed.LastCrawledUtc = now;
        await db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ 6. Health

    /// <summary>Recomputes every source's yield and average, quarantines and retires. Returns how many were quarantined.</summary>
    public async Task<int> ApplyHealthAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var stats = await RecipeSourceHealth.LoadStatsAsync(db, null, ct);
        var now = timeProvider.GetUtcNow();
        var quarantined = 0;
        foreach (var seed in await db.RecipeSeeds.ToListAsync(ct))
        {
            var seedStats = stats.GetValueOrDefault(seed.Id);
            RecipeSourceHealth.ApplyStats(seed, seedStats);
            seed.DomainHost ??= RecipeSourceHealth.DomainOf(seed.Url);
            if (RecipeSourceHealth.QuarantineReason(seedStats, _options.Discovery.MinAntiSeoScoreToAdmit) is { } reason
                && RecipeSourceHealth.Quarantine(seed, reason, now))
            {
                quarantined++;
                activity.Report(ModuleKey, message: $"{seed.Name}: {reason}", quarantined: 1);
            }
            BackoffPolicy.ApplyRetirement(seed, now);
        }
        await db.SaveChangesAsync(ct);
        return quarantined;
    }
}
