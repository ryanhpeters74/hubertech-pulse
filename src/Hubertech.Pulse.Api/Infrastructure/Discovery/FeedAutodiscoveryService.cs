using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Hubertech.Pulse.Api.Infrastructure.Security;

namespace Hubertech.Pulse.Api.Infrastructure.Discovery;

public sealed record FeedDiscoveryResult(
    Uri? PageUrl,
    IReadOnlyList<Uri> Feeds,
    IReadOnlyList<string> Rejected,
    string? Error)
{
    public static FeedDiscoveryResult Failed(Uri? pageUrl, string error) => new(pageUrl, [], [], error);
}

/// <summary>
/// Finds RSS/Atom feeds advertised by an HTML page through
/// <c>&lt;link rel="alternate" type="application/rss+xml|application/atom+xml" href="…"&gt;</c>.
/// Relative <c>href</c>s resolve against the page's final URL (after redirects) or its <c>&lt;base href&gt;</c>;
/// every candidate is checked with <see cref="SafeUrlValidator.ValidateAsync"/> (including DNS) and unsafe ones
/// are reported in <see cref="FeedDiscoveryResult.Rejected"/>, never returned.
/// </summary>
public sealed class FeedAutodiscoveryService(ResilientHttpFetcher fetcher, SafeUrlValidator validator)
{
    public const long MaxPageBytes = 2 * 1024 * 1024;

    private static readonly string[] FeedTypes = ["application/rss+xml", "application/atom+xml"];

    /// <summary>Feed links in document order, resolved to absolute http(s) URLs and de-duplicated. No network.</summary>
    public static IReadOnlyList<Uri> ExtractFeedLinks(string html, Uri pageUrl) =>
        ExtractFeedLinks(new HtmlParser().ParseDocument(html), pageUrl);

    private static IReadOnlyList<Uri> ExtractFeedLinks(IHtmlDocument document, Uri pageUrl)
    {
        var baseUri = pageUrl;
        if (document.QuerySelector("base[href]")?.GetAttribute("href") is { } baseHref
            && Uri.TryCreate(pageUrl, baseHref.Trim(), out var resolvedBase)
            && (resolvedBase.Scheme == Uri.UriSchemeHttp || resolvedBase.Scheme == Uri.UriSchemeHttps))
        {
            baseUri = resolvedBase;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var feeds = new List<Uri>();
        foreach (var link in document.QuerySelectorAll("link[href]"))
        {
            var rel = (link.GetAttribute("rel") ?? string.Empty)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var type = (link.GetAttribute("type") ?? string.Empty).Split(';')[0].Trim();
            if (!rel.Contains("alternate", StringComparer.OrdinalIgnoreCase)
                || !FeedTypes.Contains(type, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var href = link.GetAttribute("href")!.Trim();
            if (href.Length == 0 || !Uri.TryCreate(baseUri, href, out var absolute)
                || (absolute.Scheme != Uri.UriSchemeHttp && absolute.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            var withoutFragment = new UriBuilder(absolute) { Fragment = string.Empty }.Uri;
            if (seen.Add(withoutFragment.AbsoluteUri))
            {
                feeds.Add(withoutFragment);
            }
        }
        return feeds;
    }

    /// <summary>Fetches <paramref name="pageUrl"/> and returns the safe feed URLs it advertises.</summary>
    public async Task<FeedDiscoveryResult> DiscoverAsync(string pageUrl, CancellationToken ct)
    {
        var page = await fetcher.FetchAsync(new FetchRequest(pageUrl)
        {
            Accept = "text/html, application/xhtml+xml;q=0.9, */*;q=0.5",
            MaxResponseBytes = MaxPageBytes,
        }, ct);

        if (!page.IsSuccess || page.Body is null)
        {
            return FeedDiscoveryResult.Failed(page.FinalUrl ?? page.RequestedUrl, page.Error ?? "The page could not be fetched.");
        }

        var finalUrl = page.FinalUrl ?? page.RequestedUrl;
        IReadOnlyList<Uri> candidates;
        using (var stream = new MemoryStream(page.Body))
        {
            // AngleSharp sniffs the encoding (BOM, <meta charset>, then UTF-8).
            candidates = ExtractFeedLinks(new HtmlParser().ParseDocument(stream), finalUrl);
        }

        var feeds = new List<Uri>();
        var rejected = new List<string>();
        foreach (var candidate in candidates)
        {
            var check = await validator.ValidateAsync(candidate.AbsoluteUri, ct);
            if (check.IsAllowed && check.Uri is not null)
            {
                feeds.Add(check.Uri);
            }
            else
            {
                rejected.Add($"{candidate.AbsoluteUri}: {check.Reason}");
            }
        }
        return new FeedDiscoveryResult(finalUrl, feeds, rejected, null);
    }

    /// <summary>
    /// Self-healing for a feed that returns 404/410 or keeps failing: scans the origin's home page for the
    /// feed it advertises now. The broken URL itself is excluded from the result.
    /// </summary>
    public Task<FeedDiscoveryResult> RecoverRelocatedFeedAsync(string brokenFeedUrl, CancellationToken ct) =>
        RecoverRelocatedFeedAsync(brokenFeedUrl, null, ct);

    /// <summary>As above, scanning <paramref name="siteRootUrl"/> (when given) instead of the feed's origin.</summary>
    public async Task<FeedDiscoveryResult> RecoverRelocatedFeedAsync(string brokenFeedUrl, string? siteRootUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(brokenFeedUrl, UriKind.Absolute, out var broken)
            || (broken.Scheme != Uri.UriSchemeHttp && broken.Scheme != Uri.UriSchemeHttps))
        {
            return FeedDiscoveryResult.Failed(null, "The feed URL is not an absolute http(s) URL.");
        }

        var origin = siteRootUrl is not null && Uri.TryCreate(siteRootUrl, UriKind.Absolute, out var root)
            ? root
            : new Uri(broken.GetLeftPart(UriPartial.Authority) + "/");
        var result = await DiscoverAsync(origin.AbsoluteUri, ct);
        return result with
        {
            Feeds = result.Feeds.Where(f => !string.Equals(f.AbsoluteUri, broken.AbsoluteUri, StringComparison.Ordinal)).ToList(),
        };
    }
}
