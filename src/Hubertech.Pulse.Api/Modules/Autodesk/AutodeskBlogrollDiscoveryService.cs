using AngleSharp.Html.Parser;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Modules.Recipes;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

public sealed record BlogrollDiscoveryResult(int ArticlesScanned, int OriginsChecked, int CandidatesAdded)
{
    public static readonly BlogrollDiscoveryResult Skipped = new(0, 0, 0);
}

/// <summary>
/// Finds new blogs the way a reader would: by following links. Pages of recently synced articles from Active blog
/// feeds (not GitHub or Stack Overflow) are fetched (robots.txt permitting) and their outbound <c>&lt;a href&gt;</c>
/// links reduced to unique external origins not tracked yet. Each origin's home page is run through
/// <see cref="FeedAutodiscoveryService"/>; the first new feed becomes a <see cref="SourceLifecycleState.Candidate"/>
/// (<see cref="DiscoveryChannel.Blogroll"/>). Candidates are only promoted after their items pass the keyword-density
/// gate in <see cref="AutodeskFeedSyncService"/>; off-topic sites are quarantined and never reach the feed.
/// </summary>
public sealed class AutodeskBlogrollDiscoveryService(
    IServiceScopeFactory scopeFactory,
    ResilientHttpFetcher fetcher,
    FeedAutodiscoveryService autodiscovery,
    RobotsTxtChecker robots,
    IOptions<AutodeskPulseOptions> options,
    TimeProvider timeProvider,
    ILogger<AutodeskBlogrollDiscoveryService> logger)
{
    public const long MaxPageBytes = 2 * 1024 * 1024;

    /// <summary>Link targets that never host a relevant blog feed (social, sharing, Q&amp;A and code hosts).</summary>
    private static readonly string[] SkippedHosts =
    [
        "twitter.com", "x.com", "t.co", "facebook.com", "fb.me", "linkedin.com", "lnkd.in", "instagram.com",
        "youtube.com", "youtu.be", "vimeo.com", "reddit.com", "pinterest.com", "tiktok.com", "bit.ly",
        "github.com", "githubusercontent.com", "stackoverflow.com", "stackexchange.com",
        "google.com", "goo.gl", "apple.com", "wa.me", "whatsapp.com", "mailchi.mp", "feedburner.com",
    ];

    public static bool IsSkippedHost(string host) =>
        SkippedHosts.Any(h => host.Equals(h, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));

    public async Task<BlogrollDiscoveryResult> RunAsync(Action<int>? onCandidates, CancellationToken ct)
    {
        var o = options.Value.BlogrollDiscovery;
        if (!o.Enabled || o.MaxCandidatesPerRun <= 0)
        {
            return BlogrollDiscoveryResult.Skipped;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();

        var sources = await db.AutodeskFeedSources.AsNoTracking()
            .Select(s => new { s.Id, s.FeedUrl, s.SiteRootUrl, s.IsEnabled, s.State, s.Kind, s.OriginChannel })
            .ToListAsync(ct);
        var trackedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sources)
        {
            if (Uri.TryCreate(s.FeedUrl, UriKind.Absolute, out var f)) trackedHosts.Add(f.Host);
            if (Uri.TryCreate(s.SiteRootUrl, UriKind.Absolute, out var r)) trackedHosts.Add(r.Host);
        }

        var blogIds = sources
            .Where(s => s.IsEnabled && s.State == SourceLifecycleState.Active && s.Kind == FeedSourceKinds.RssAtom
                && s.OriginChannel == AutodeskOriginChannel.RssAtom)
            .Select(s => s.Id)
            .ToList();
        if (blogIds.Count == 0)
        {
            return BlogrollDiscoveryResult.Skipped;
        }

        var watermark = await AutodeskSettings.GetTimeAsync(db, AutodeskSettings.BlogrollScannedUntil, ct) ?? DateTimeOffset.MinValue;
        var articles = await db.AutodeskItems.AsNoTracking()
            .Where(i => blogIds.Contains(i.FeedSourceId) && i.FetchedUtc > watermark)
            .OrderByDescending(i => i.FetchedUtc)
            .Take(Math.Max(1, o.MaxArticlesPerRun))
            .Select(i => new { i.Url, i.FetchedUtc })
            .ToListAsync(ct);

        var origins = new List<Uri>();
        var scanned = 0;
        foreach (var article in articles)
        {
            if (origins.Count >= o.MaxCandidatesPerRun) break;
            ct.ThrowIfCancellationRequested();
            if (!Uri.TryCreate(article.Url, UriKind.Absolute, out var articleUri) || !await robots.IsAllowedAsync(articleUri, ct))
            {
                continue;
            }

            var page = await fetcher.FetchAsync(new FetchRequest(article.Url)
            {
                Accept = "text/html, application/xhtml+xml;q=0.9",
                MaxResponseBytes = MaxPageBytes,
            }, ct);
            if (!page.IsSuccess || page.Body is null) continue;
            scanned++;

            foreach (var origin in ExtractExternalOrigins(page.Body, page.FinalUrl ?? articleUri))
            {
                if (origins.Count >= o.MaxCandidatesPerRun) break;
                if (!trackedHosts.Contains(origin.Host) && origins.All(x => x.Host != origin.Host))
                {
                    origins.Add(origin);
                }
            }
        }

        if (articles.Count > 0)
        {
            await AutodeskSettings.SetTimeAsync(db, AutodeskSettings.BlogrollScannedUntil,
                articles.Max(a => a.FetchedUtc), timeProvider.GetUtcNow(), ct);
        }

        var added = 0;
        var checkedOrigins = 0;
        foreach (var origin in origins)
        {
            ct.ThrowIfCancellationRequested();
            if (!await robots.IsAllowedAsync(origin, ct)) continue;
            checkedOrigins++;

            var discovery = await autodiscovery.DiscoverAsync(origin.AbsoluteUri, ct);
            foreach (var feed in discovery.Feeds)
            {
                var candidate = await AutodeskSourceRegistry.AddCandidateAsync(
                    db, origin.Host, feed.AbsoluteUri, DiscoveryChannel.Blogroll,
                    AutodeskSourceRegistry.ChannelFor(FeedSourceKinds.RssAtom, feed.AbsoluteUri),
                    origin.AbsoluteUri, string.Empty, timeProvider.GetUtcNow(), ct);
                if (candidate is not null)
                {
                    added++;
                    onCandidates?.Invoke(1);
                    break; // One feed per site.
                }
            }
        }

        if (added > 0)
        {
            logger.LogInformation("Blogroll discovery found {Count} candidate feed(s) from {Articles} article(s)", added, scanned);
        }
        return new BlogrollDiscoveryResult(scanned, checkedOrigins, added);
    }

    /// <summary>Unique http(s) origins linked from the page, excluding its own host and skipped hosts.</summary>
    public static IReadOnlyList<Uri> ExtractExternalOrigins(byte[] html, Uri pageUrl)
    {
        using var stream = new MemoryStream(html);
        var document = new HtmlParser().ParseDocument(stream);
        var origins = new List<Uri>();
        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            var href = anchor.GetAttribute("href")!.Trim();
            if (!Uri.TryCreate(pageUrl, href, out var target)
                || (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps)
                || target.Host.Equals(pageUrl.Host, StringComparison.OrdinalIgnoreCase)
                || IsSkippedHost(target.Host))
            {
                continue;
            }

            var origin = new Uri(target.GetLeftPart(UriPartial.Authority) + "/");
            if (origins.All(o => !o.Host.Equals(origin.Host, StringComparison.OrdinalIgnoreCase)))
            {
                origins.Add(origin);
            }
        }
        return origins;
    }
}
