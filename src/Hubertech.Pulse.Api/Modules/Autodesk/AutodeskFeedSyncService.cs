using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

/// <param name="HealedUrl">Set when the stored feed URL was rewritten (permanent redirect or relocated feed).</param>
/// <param name="State">The source's lifecycle state after this sync.</param>
public sealed record FeedSyncResultDto(
    Guid SourceId, string SourceName, int Inserted, int Updated, int Skipped, bool NotModified, string? Error,
    string? HealedUrl = null, string? State = null);

public sealed record DiscoveryRunResultDto(
    int StackOverflowQuestionsAdded, int GitHubCandidates, int BlogCandidates, int CandidatesPromoted,
    int CandidatesRejected, bool StackExchangePaused, bool GitHubRateLimited, DateTimeOffset FinishedUtc);

/// <summary>
/// Hands-off ingestion and source upkeep for an app that is only open some of the time.
/// <list type="bullet">
/// <item><b>Catch-up:</b> <c>AutoDiscovery:StartupDelaySeconds</c> after launch, every enabled Active, Candidate or
/// Stale feed that is due (past its backoff retry time and not synced within <c>SyncIntervalMinutes</c>) is synced;
/// a <see cref="PeriodicTimer"/> repeats this while the app stays open.</item>
/// <item><b>Discovery:</b> then, when the last discovery is older than <c>DiscoveryIntervalHours</c>, Stack Overflow
/// questions, GitHub repositories and blogroll links are checked for new sources, and new candidates are evaluated
/// straight away. <c>AutoDiscoverOnStartup = false</c> leaves discovery to <c>POST /api/autodesk/discover</c>.</item>
/// <item><b>Self-healing:</b> 301/308 rewrites the stored URL (a duplicate of an existing source is retired);
/// 404/410 or a third failure looks for a moved feed on the site; failures back off; candidates are promoted or
/// retired; blogroll sources that drift off-topic are quarantined unless pinned.</item>
/// <item><c>AutoDiscovery:Enabled = false</c> or <c>EnableBackgroundSync = false</c> turns all of this off; manual
/// sync and discovery still work. Each source commits in its own short transaction.</item>
/// </list>
/// </summary>
public sealed class AutodeskFeedSyncService(
    IServiceScopeFactory scopeFactory,
    ResilientHttpFetcher fetcher,
    FeedAutodiscoveryService autodiscovery,
    LiveActivityTracker activity,
    StackExchangeSyncService stackExchange,
    GitHubDiscoveryService gitHub,
    AutodeskBlogrollDiscoveryService blogroll,
    AutodeskClassifier classifier,
    IOptions<AutodeskPulseOptions> options,
    IOptions<AutoDiscoveryOptions> discoveryOptions,
    TimeProvider timeProvider,
    ILogger<AutodeskFeedSyncService> logger) : BackgroundService
{
    public const string ModuleKey = "autodesk";
    public const string HttpClientName = "autodesk-feeds";
    public const long MaxResponseBytes = 5 * 1024 * 1024;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private const int MaxErrorLength = 1000;

    private static readonly SourceLifecycleState[] BackgroundStates =
        [SourceLifecycleState.Active, SourceLifecycleState.Candidate, SourceLifecycleState.Stale];

    // One source syncs at a time: the background pass and manual triggers never race on the same rows.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _discoveryGate = new(1, 1);
    private readonly AutodeskPulseOptions _options = options.Value;
    private readonly AutoDiscoveryOptions _discovery = discoveryOptions.Value;

    public bool IsDiscovering => _discoveryGate.CurrentCount == 0;

    /// <summary>True when the background pass should sync the source now.</summary>
    public static bool IsStale(AutodeskFeedSource source, DateTimeOffset now, TimeSpan interval) =>
        source.IsEnabled
        && source.Kind != FeedSourceKinds.StackExchange
        && BackgroundStates.Contains(source.State)
        && BackoffPolicy.IsDue(source, now)
        && (source.LastSyncedUtc is null || source.LastSyncedUtc <= now - interval);

    public static IReadOnlyList<AutodeskFeedSource> SelectStaleSources(
        IEnumerable<AutodeskFeedSource> sources, DateTimeOffset now, TimeSpan interval) =>
        sources.Where(s => IsStale(s, now, interval)).ToList();

    // ------------------------------------------------------------------ Background loop

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_discovery.Enabled)
        {
            logger.LogInformation("AutoDiscovery is disabled; Autodesk Pulse background sync and discovery will not run (manual actions remain available)");
            return;
        }
        if (!_options.EnableBackgroundSync)
        {
            logger.LogInformation("Autodesk Pulse background sync is disabled; manual sync remains available");
            return;
        }

        try
        {
            activity.Begin(ModuleKey, "Starting", "Catch-up sync starts shortly");
            var delay = _options.StartupDelaySeconds is { } seconds ? TimeSpan.FromSeconds(Math.Max(0, seconds)) : _discovery.StartupDelay;
            await Task.Delay(delay, timeProvider, stoppingToken);
            await RunCycleAsync(stoppingToken);

            using var timer = new PeriodicTimer(_options.SyncInterval, timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunCycleAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown (console closed / Ctrl+C).
        }
    }

    private async Task RunCycleAsync(CancellationToken ct)
    {
        await RunPassAsync(ct);
        if (_options.AutoDiscoverOnStartup && await IsDiscoveryDueAsync(ct))
        {
            await RunDiscoveryAsync(ct);
        }
    }

    private async Task RunPassAsync(CancellationToken ct)
    {
        activity.Begin(ModuleKey, "Syncing feeds");
        try
        {
            var results = await SyncStaleAsync(ct);
            var failed = results.Count(r => r.Error is not null);
            if (results.Count > 0)
            {
                logger.LogInformation("Autodesk Pulse catch-up synced {Count} due source(s): {Inserted} new, {Failed} failed",
                    results.Count, results.Sum(r => r.Inserted), failed);
            }
            activity.Complete(ModuleKey, results.Count == 0
                ? "All feeds are up to date"
                : $"Synced {results.Count} {(results.Count == 1 ? "feed" : "feeds")}: {results.Sum(r => r.Inserted)} new items, {failed} failed");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Autodesk Pulse sync pass failed");
            activity.Complete(ModuleKey, "Sync pass failed; see the log", "Failed");
        }
    }

    public async Task<bool> IsDiscoveryDueAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var last = await AutodeskSettings.GetTimeAsync(db, AutodeskSettings.LastDiscoveryUtc, ct);
        return last is null || last <= timeProvider.GetUtcNow() - _options.DiscoveryInterval;
    }

    // ------------------------------------------------------------------ Discovery

    /// <summary>Starts a discovery pass in the background (manual trigger). False when one is already running.</summary>
    public bool TryStartDiscovery(CancellationToken stopping)
    {
        if (!_discoveryGate.Wait(0))
        {
            return false;
        }
        // Reported before returning, so a client polling the activity endpoint right away already sees the run.
        activity.Begin(ModuleKey, "Discovering sources", "Looking for new Autodesk sources");
        _ = Task.Run(async () =>
        {
            try
            {
                await DiscoverCoreAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
            }
            finally
            {
                _discoveryGate.Release();
            }
        }, CancellationToken.None);
        return true;
    }

    /// <summary>Runs a discovery pass now and waits for it. Null when one is already running.</summary>
    public async Task<DiscoveryRunResultDto?> RunDiscoveryAsync(CancellationToken ct)
    {
        if (!await _discoveryGate.WaitAsync(0, ct))
        {
            return null;
        }
        try
        {
            return await DiscoverCoreAsync(ct);
        }
        finally
        {
            _discoveryGate.Release();
        }
    }

    private async Task<DiscoveryRunResultDto?> DiscoverCoreAsync(CancellationToken ct)
    {
        activity.Begin(ModuleKey, "Discovering sources", "Looking for new Autodesk sources");
        try
        {
            activity.Report(ModuleKey, phase: "Stack Overflow questions");
            var se = await stackExchange.RunAsync(n => activity.Report(ModuleKey, added: n), null, ct);

            activity.Report(ModuleKey, phase: "GitHub repositories");
            var gh = await gitHub.RunAsync(n => activity.Report(ModuleKey, discovered: n), ct);

            activity.Report(ModuleKey, phase: "Blog links");
            var blog = await blogroll.RunAsync(n => activity.Report(ModuleKey, discovered: n), ct);

            activity.Report(ModuleKey, phase: "Checking new sources");
            List<Guid> candidates;
            await using (var scope = scopeFactory.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
                var now = timeProvider.GetUtcNow();
                candidates = (await db.AutodeskFeedSources.AsNoTracking()
                        .Where(s => s.IsEnabled && s.State == SourceLifecycleState.Candidate)
                        .ToListAsync(ct))
                    .Where(s => BackoffPolicy.IsDue(s, now))
                    .Select(s => s.Id)
                    .ToList();
            }
            var evaluated = await SyncEachAsync(candidates, ct);
            var promoted = evaluated.Count(r => r.State is nameof(SourceLifecycleState.Active) or nameof(SourceLifecycleState.Stale));
            var rejected = evaluated.Count(r => r.State is nameof(SourceLifecycleState.Quarantined) or nameof(SourceLifecycleState.Retired));

            var finished = timeProvider.GetUtcNow();
            await using (var scope = scopeFactory.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
                await AutodeskSettings.SetTimeAsync(db, AutodeskSettings.LastDiscoveryUtc, finished, finished, ct);
            }

            var result = new DiscoveryRunResultDto(se.Inserted, gh.CandidatesAdded, blog.CandidatesAdded, promoted, rejected,
                se.StoppedForBackoff || se.StoppedForQuota, gh.RateLimited, finished);
            activity.Complete(ModuleKey,
                $"Discovery: {se.Inserted} new questions, {gh.CandidatesAdded + blog.CandidatesAdded} new sources found, {promoted} added");
            logger.LogInformation("Autodesk Pulse discovery: {Questions} questions, {GitHub} GitHub and {Blogs} blog candidates, {Promoted} promoted, {Rejected} rejected",
                se.Inserted, gh.CandidatesAdded, blog.CandidatesAdded, promoted, rejected);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Autodesk Pulse discovery failed");
            activity.Complete(ModuleKey, "Discovery failed; see the log", "Failed");
            return null;
        }
    }

    // ------------------------------------------------------------------ Sync

    /// <summary>Retires long-quarantined sources, then syncs every source that is due right now.</summary>
    public async Task<IReadOnlyList<FeedSyncResultDto>> SyncStaleAsync(CancellationToken ct)
    {
        await RetireExpiredAsync(ct);
        var sources = await LoadEnabledSourcesAsync(ct);
        var due = SelectStaleSources(sources, timeProvider.GetUtcNow(), _options.SyncInterval);
        return await SyncEachAsync(due.Select(s => s.Id), ct);
    }

    /// <summary>"Sync all": every enabled feed that is not quarantined or retired, ignoring interval and backoff.</summary>
    public async Task<IReadOnlyList<FeedSyncResultDto>> SyncAllEnabledAsync(CancellationToken ct)
    {
        var sources = await LoadEnabledSourcesAsync(ct);
        return await SyncEachAsync(sources
            .Where(s => s.State is not (SourceLifecycleState.Quarantined or SourceLifecycleState.Retired))
            .Select(s => s.Id), ct);
    }

    /// <summary>Syncs one source (enabled or not, any state). Returns null when it does not exist.</summary>
    public async Task<FeedSyncResultDto?> SyncSourceAsync(Guid sourceId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await SyncOneAsync(sourceId, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IReadOnlyList<FeedSyncResultDto>> SyncEachAsync(IEnumerable<Guid> sourceIds, CancellationToken ct)
    {
        var results = new List<FeedSyncResultDto>();
        foreach (var id in sourceIds)
        {
            ct.ThrowIfCancellationRequested();
            if (await SyncSourceAsync(id, ct) is { } result)
            {
                results.Add(result);
            }
        }
        return results;
    }

    /// <summary>Feed sources only: Stack Overflow tags are refreshed by <see cref="StackExchangeSyncService"/>.</summary>
    private async Task<List<AutodeskFeedSource>> LoadEnabledSourcesAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        return await db.AutodeskFeedSources.AsNoTracking()
            .Where(s => s.IsEnabled && s.Kind != FeedSourceKinds.StackExchange)
            .OrderBy(s => s.Name)
            .ToListAsync(ct);
    }

    private async Task RetireExpiredAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var quarantined = await db.AutodeskFeedSources
            .Where(s => s.State == SourceLifecycleState.Quarantined && !s.UserPinned).ToListAsync(ct);
        var now = timeProvider.GetUtcNow();
        var retired = quarantined.Where(s => BackoffPolicy.ApplyRetirement(s, now)).ToList();
        if (retired.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            foreach (var source in retired)
            {
                logger.LogWarning("Autodesk Pulse retired feed {Source} after {Days} days in quarantine",
                    source.Name, BackoffPolicy.RetireAfter.TotalDays);
            }
            activity.Report(ModuleKey, quarantined: retired.Count);
        }
    }

    /// <summary>One fetch + parse attempt. Exactly one of Entries / Error is meaningful unless NotModified.</summary>
    private sealed record Attempt(FetchResult Fetch, IReadOnlyList<ParsedFeedEntry> Entries, string? Error, bool ContentDrift)
    {
        public bool Succeeded => Error is null;
    }

    private async Task<Attempt> AttemptAsync(string url, string kind, string? etag, DateTimeOffset? lastModified, CancellationToken ct)
    {
        var fetch = await fetcher.FetchAsync(new FetchRequest(url)
        {
            ClientName = HttpClientName,
            Accept = kind == FeedSourceKinds.GitHubReleases
                ? "application/vnd.github+json, application/json;q=0.9"
                : "application/rss+xml, application/atom+xml, application/xml;q=0.9, text/xml;q=0.8, */*;q=0.5",
            ETag = etag,
            IfModifiedSince = lastModified,
            MaxResponseBytes = MaxResponseBytes,
            Timeout = RequestTimeout,
        }, ct);

        if (fetch.NotModified)
        {
            return new Attempt(fetch, [], null, false);
        }
        if (!fetch.IsSuccess)
        {
            var error = fetch.Outcome == FetchOutcome.Blocked ? $"Feed URL rejected: {fetch.Error}" : fetch.Error!;
            return new Attempt(fetch, [], error, false);
        }

        try
        {
            using var body = new MemoryStream(fetch.Body!);
            var entries = FeedParser.Parse(kind, body, fetch.FinalUrl ?? new Uri(url));
            return new Attempt(fetch, entries, null, false);
        }
        catch (FeedParseException ex)
        {
            // The URL answered, but not with a feed any more: content drift.
            return new Attempt(fetch, [], ex.Message, true);
        }
    }

    private static bool ShouldLookForRelocation(AutodeskFeedSource source, Attempt attempt) =>
        !attempt.Succeeded
        && source.State is SourceLifecycleState.Active or SourceLifecycleState.Stale
        && source.Kind == FeedSourceKinds.RssAtom
        && source.OriginChannel == AutodeskOriginChannel.RssAtom
        && (attempt.Fetch.StatusCode is 404 or 410
            || source.ConsecutiveFailures + 1 >= BackoffPolicy.StaleAfterFailures);

    private async Task<FeedSyncResultDto?> SyncOneAsync(Guid sourceId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();

        var snapshot = await db.AutodeskFeedSources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sourceId, ct);
        if (snapshot is null)
        {
            return null;
        }
        if (snapshot.Kind == FeedSourceKinds.StackExchange)
        {
            return await SyncStackExchangeSourceAsync(snapshot, ct);
        }

        try
        {
            var attempt = await AttemptAsync(snapshot.FeedUrl, snapshot.Kind, snapshot.ETag, snapshot.LastModifiedUtc, ct);
            string? healedUrl = attempt.Fetch.PermanentRedirectUrl?.AbsoluteUri;

            if (ShouldLookForRelocation(snapshot, attempt) && await TryRelocateAsync(snapshot, ct) is { } relocated)
            {
                (attempt, healedUrl) = relocated;
            }

            // Short write transaction: item upserts + FTS rows + source bookkeeping commit together.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var source = await db.AutodeskFeedSources.FirstOrDefaultAsync(s => s.Id == sourceId, ct);
            if (source is null)
            {
                return null; // Deleted while we were fetching.
            }

            var now = timeProvider.GetUtcNow();
            var previousState = source.State;
            string? appliedHeal = null;

            if (healedUrl is not null && healedUrl != source.FeedUrl)
            {
                var owner = await db.AutodeskFeedSources.AsNoTracking()
                    .FirstOrDefaultAsync(s => s.FeedUrl == healedUrl && s.Id != sourceId, ct);
                if (owner is null)
                {
                    logger.LogInformation("Autodesk Pulse feed {Source} moved: {Old} -> {New}", source.Name, source.FeedUrl, healedUrl);
                    source.HealedFromUrl = source.FeedUrl;
                    source.HealedUtc = now;
                    source.FeedUrl = healedUrl;
                    appliedHeal = healedUrl;
                    activity.Report(ModuleKey, healed: 1);
                }
                else if (!source.UserPinned)
                {
                    // Two sources now point at one feed: keep the existing one, retire this duplicate (items stay).
                    source.State = SourceLifecycleState.Retired;
                    source.StateChangedUtc = now;
                    source.NextRetryUtc = null;
                    source.LastHttpStatus = attempt.Fetch.StatusCode;
                    source.LastError = Truncate($"Moved to {healedUrl}, which is already tracked as \"{owner.Name}\". Retired as a duplicate.");
                    await db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    activity.Report(ModuleKey, quarantined: 1);
                    return new FeedSyncResultDto(source.Id, source.Name, 0, 0, 0, false, null, null, source.State.ToString());
                }
            }

            var counts = new UpsertCounts(0, 0, 0);
            if (attempt.Succeeded)
            {
                var ingest = Evaluate(source, attempt, now);
                if (ingest && !attempt.Fetch.NotModified)
                {
                    var ingestion = scope.ServiceProvider.GetRequiredService<AutodeskIngestionService>();
                    counts = await ingestion.UpsertAsync(source, attempt.Entries, ct);
                    source.ETag = attempt.Fetch.ETag;
                    source.LastModifiedUtc = attempt.Fetch.LastModified;
                    activity.Report(ModuleKey, added: counts.Inserted);
                }
                source.LastSyncedUtc = now;
            }
            else
            {
                logger.LogWarning("Autodesk Pulse source {Source} failed: {Error}", snapshot.Name, attempt.Error);
                if (source.State == SourceLifecycleState.Candidate && attempt.Fetch.StatusCode is 404 or 410 && !source.UserPinned)
                {
                    source.ConsecutiveFailures++;
                    source.LastHttpStatus = attempt.Fetch.StatusCode;
                    source.LastError = Truncate($"{attempt.Error}. Candidate retired.");
                    source.State = SourceLifecycleState.Retired;
                    source.StateChangedUtc = now;
                }
                else
                {
                    BackoffPolicy.RecordFailure(source, now, attempt.Fetch.StatusCode, Truncate(attempt.Error!), attempt.ContentDrift);
                }
            }

            if (source.State != previousState && source.State is SourceLifecycleState.Quarantined or SourceLifecycleState.Retired)
            {
                activity.Report(ModuleKey, quarantined: 1);
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            return new FeedSyncResultDto(source.Id, source.Name, counts.Inserted, counts.Updated, counts.Skipped,
                attempt.Succeeded && attempt.Fetch.NotModified, attempt.Succeeded ? null : source.LastError,
                appliedHeal, source.State.ToString());
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Unexpected failure (e.g. database error): record it and let the remaining sources continue.
            logger.LogError(ex, "Autodesk Pulse source {Source} failed unexpectedly", snapshot.Name);
            var message = Truncate($"Unexpected error: {ex.Message}");
            await db.AutodeskFeedSources.Where(s => s.Id == sourceId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastError, message), CancellationToken.None);
            return new FeedSyncResultDto(sourceId, snapshot.Name, 0, 0, 0, false, message);
        }
    }

    /// <summary>
    /// Applies a successful fetch to the source's lifecycle and says whether its items may be stored.
    /// Candidates: no entries → Retired; blogroll candidates must pass the keyword-density gate
    /// (<c>BlogrollDiscovery:MinKeywordMatches</c>) or are Quarantined; others are promoted to Active.
    /// Only blogroll sources have their quality enforced afterwards (curated sources are never auto-quarantined
    /// for topic drift). Items are stored only while the source is Active or Stale.
    /// </summary>
    private bool Evaluate(AutodeskFeedSource source, Attempt attempt, DateTimeOffset now)
    {
        var entries = attempt.Entries;
        var status = attempt.Fetch.StatusCode;
        var quality = AutodeskQuality.Score(entries, classifier, now, _discovery.Dormancy);

        if (source.State == SourceLifecycleState.Candidate && !attempt.Fetch.NotModified)
        {
            if (entries.Count == 0 && !source.UserPinned)
            {
                source.LastSuccessUtc = now;
                source.LastHttpStatus = status;
                source.LastError = "The feed has no entries. Candidate retired.";
                source.State = SourceLifecycleState.Retired;
                source.StateChangedUtc = now;
                return false;
            }

            if (source.DiscoveredVia == DiscoveryChannel.Blogroll && !source.UserPinned)
            {
                var matches = AutodeskQuality.KeywordItemCount(entries, classifier);
                var needed = Math.Max(1, _options.BlogrollDiscovery.MinKeywordMatches);
                if (matches < needed)
                {
                    BackoffPolicy.RecordSuccess(source, now, entries.Max(e => e.PublishedUtc), quality, status, enforceQuality: false);
                    source.State = SourceLifecycleState.Quarantined;
                    source.StateChangedUtc = now;
                    source.LastError = $"Off-topic: {matches} of {entries.Count} items mention Autodesk products or topics (needs {needed}).";
                    return false;
                }
            }
        }

        var enforce = source.DiscoveredVia == DiscoveryChannel.Blogroll;
        BackoffPolicy.RecordSuccess(source, now, entries.Max(e => e.PublishedUtc), quality, status, enforce);
        BackoffPolicy.ApplyDormancy(source, now, _discovery.Dormancy);
        return source.State is SourceLifecycleState.Active or SourceLifecycleState.Stale;
    }

    private async Task<FeedSyncResultDto> SyncStackExchangeSourceAsync(AutodeskFeedSource source, CancellationToken ct)
    {
        var tag = Uri.TryCreate(source.FeedUrl, UriKind.Absolute, out var uri)
            ? System.Web.HttpUtility.ParseQueryString(uri.Query)["tagged"]
            : null;
        if (string.IsNullOrWhiteSpace(tag))
        {
            return new FeedSyncResultDto(source.Id, source.Name, 0, 0, 0, false, "This Stack Overflow source has no tag.");
        }

        var run = await stackExchange.RunAsync(null, tag, ct);
        var error = run.Errors.FirstOrDefault()
            ?? (run.StoppedForBackoff && run.TagsQueried == 0 ? "Stack Exchange asked us to pause; try again later." : null);
        return new FeedSyncResultDto(source.Id, source.Name, run.Inserted, run.Updated, 0, false, error);
    }

    /// <summary>Looks for the feed on its site's home page and tries each advertised feed once.</summary>
    private async Task<(Attempt Attempt, string Url)?> TryRelocateAsync(AutodeskFeedSource source, CancellationToken ct)
    {
        activity.Report(ModuleKey, phase: "Recovering moved feeds", message: $"Looking for the new address of {source.Name}");
        var discovery = await autodiscovery.RecoverRelocatedFeedAsync(source.FeedUrl, source.SiteRootUrl, ct);
        activity.Report(ModuleKey, discovered: discovery.Feeds.Count);
        if (discovery.Error is not null)
        {
            logger.LogInformation("Autodesk Pulse could not scan the site of {Source} for a moved feed: {Error}", source.Name, discovery.Error);
        }

        foreach (var candidate in discovery.Feeds.Take(3))
        {
            var attempt = await AttemptAsync(candidate.AbsoluteUri, source.Kind, null, null, ct);
            if (attempt.Succeeded && !attempt.Fetch.NotModified)
            {
                return (attempt, (attempt.Fetch.PermanentRedirectUrl ?? candidate).AbsoluteUri);
            }
        }
        return null;
    }

    private static string Truncate(string message) =>
        message.Length <= MaxErrorLength ? message : message[..(MaxErrorLength - 1)] + "…";
}
