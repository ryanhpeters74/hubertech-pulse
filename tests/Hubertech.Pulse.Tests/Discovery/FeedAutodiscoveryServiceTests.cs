using System.Net;
using Hubertech.Pulse.Api.Infrastructure.Discovery;

namespace Hubertech.Pulse.Tests.Discovery;

public class FeedAutodiscoveryServiceTests
{
    private static readonly Uri Page = new("https://blog.example.com/posts/latest/index.html");

    private static FeedAutodiscoveryService Service(StubHandler handler)
    {
        var validator = DiscoveryKit.Validator();
        return new FeedAutodiscoveryService(DiscoveryKit.Fetcher(handler, validator), validator);
    }

    private static string Html(string head) => $"<!doctype html><html><head><title>Blog</title>{head}</head><body><p>Hi</p></body></html>";

    [Fact]
    public void Absolute_and_relative_feed_links_resolve_against_the_page()
    {
        var html = Html("""
            <link rel="alternate" type="application/rss+xml" title="RSS" href="https://feeds.example.net/blog.rss">
            <link rel="alternate" type="application/atom+xml" href="/atom.xml">
            <link rel="alternate" type="application/rss+xml" href="comments/feed">
            <link rel="alternate" type="application/rss+xml" href="//cdn.example.org/podcast.xml">
            <link rel="alternate" type="application/rss+xml" href="../feed.xml?format=rss#top">
            """);

        var feeds = FeedAutodiscoveryService.ExtractFeedLinks(html, Page).Select(u => u.AbsoluteUri);

        Assert.Equal(
            [
                "https://feeds.example.net/blog.rss",
                "https://blog.example.com/atom.xml",
                "https://blog.example.com/posts/latest/comments/feed",
                "https://cdn.example.org/podcast.xml",
                "https://blog.example.com/posts/feed.xml?format=rss",
            ],
            feeds);
    }

    [Fact]
    public void Only_rss_and_atom_alternates_count_and_duplicates_collapse()
    {
        var html = Html("""
            <link rel="stylesheet" type="text/css" href="/site.css">
            <link rel="alternate" type="text/html" hreflang="fr" href="/fr/">
            <link rel="alternate" type="application/json" href="/feed.json">
            <link rel="icon" type="application/rss+xml" href="/not-a-feed.xml">
            <link rel="Alternate Home" type="Application/RSS+XML; charset=utf-8" href="/rss.xml">
            <link rel="alternate" type="application/rss+xml" href="https://blog.example.com/rss.xml">
            <link rel="alternate" type="application/rss+xml" href="/rss.xml#again">
            <link rel="alternate" type="application/rss+xml" href="javascript:alert(1)">
            <link rel="alternate" type="application/rss+xml" href="   ">
            <a rel="alternate" type="application/rss+xml" href="/anchor.xml">anchors are not links</a>
            """);

        var feeds = FeedAutodiscoveryService.ExtractFeedLinks(html, Page).Select(u => u.AbsoluteUri);

        Assert.Equal(["https://blog.example.com/rss.xml"], feeds);
    }

    [Fact]
    public void A_base_element_changes_how_relative_links_resolve()
    {
        var html = Html("""<base href="https://static.example.com/site/"><link rel="alternate" type="application/atom+xml" href="feed.atom">""");

        var feed = Assert.Single(FeedAutodiscoveryService.ExtractFeedLinks(html, Page));

        Assert.Equal("https://static.example.com/site/feed.atom", feed.AbsoluteUri);
    }

    [Fact]
    public async Task Discovery_resolves_against_the_final_url_and_filters_unsafe_candidates()
    {
        var handler = new StubHandler()
            .Redirect("http://blog.example.com/", HttpStatusCode.MovedPermanently, "https://www.example.com/blog/")
            .Text("https://www.example.com/blog/", Html("""
                <link rel="alternate" type="application/rss+xml" href="feed.xml">
                <link rel="alternate" type="application/rss+xml" href="http://127.0.0.1:5180/api/system/backup">
                <link rel="alternate" type="application/rss+xml" href="http://localhost/feed">
                <link rel="alternate" type="application/atom+xml" href="http://10.0.0.1/atom">
                <link rel="alternate" type="application/atom+xml" href="https://intranet.internal.test/atom">
                <link rel="alternate" type="application/atom+xml" href="http://nas.home.test/rss">
                <link rel="alternate" type="application/atom+xml" href="http://user:pw@example.com/rss">
                """), "text/html");

        var result = await Service(handler).DiscoverAsync("http://blog.example.com/", CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal("https://www.example.com/blog/", result.PageUrl!.AbsoluteUri);
        Assert.Equal(["https://www.example.com/blog/feed.xml"], result.Feeds.Select(f => f.AbsoluteUri));
        Assert.Equal(6, result.Rejected.Count);
        // Discovery never fetched any candidate, safe or not.
        Assert.Equal(["http://blog.example.com/", "https://www.example.com/blog/"], handler.RequestedUrls);
    }

    [Fact]
    public async Task A_page_that_cannot_be_fetched_reports_an_error()
    {
        var result = await Service(new StubHandler()).DiscoverAsync("https://missing.example.com/", CancellationToken.None);

        Assert.Empty(result.Feeds);
        Assert.Contains("404", result.Error);
    }

    [Fact]
    public async Task Unsafe_page_urls_are_never_fetched()
    {
        var handler = new StubHandler();

        var result = await Service(handler).DiscoverAsync("http://192.168.1.1/", CancellationToken.None);

        Assert.NotNull(result.Error);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Relocated_feeds_are_recovered_from_the_origin_home_page()
    {
        var handler = new StubHandler().Text("https://blog.example.com/", Html("""
            <link rel="alternate" type="application/rss+xml" href="https://blog.example.com/old/feed.xml">
            <link rel="alternate" type="application/rss+xml" href="/new/feed.xml">
            """), "text/html");

        var result = await Service(handler).RecoverRelocatedFeedAsync("https://blog.example.com/old/feed.xml", CancellationToken.None);

        Assert.Equal(["https://blog.example.com/new/feed.xml"], result.Feeds.Select(f => f.AbsoluteUri));
        Assert.Equal(["https://blog.example.com/"], handler.RequestedUrls);
    }
}
