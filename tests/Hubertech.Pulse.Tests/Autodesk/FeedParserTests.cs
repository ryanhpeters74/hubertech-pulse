using System.Text;
using Hubertech.Pulse.Api.Modules.Autodesk;

namespace Hubertech.Pulse.Tests.Autodesk;

public class FeedParserTests
{
    private static readonly Uri FeedUrl = new("https://blog.example.com/feed.xml");

    private static MemoryStream Utf8(string text) => new(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void Parses_rss2_items_with_plain_text_summary_and_utc_dates()
    {
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <rss version="2.0" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:content="http://purl.org/rss/1.0/modules/content/">
              <channel>
                <title>Through the Interface</title>
                <item>
                  <title>Revit 2025 &amp; FilteredElementCollector</title>
                  <link>https://blog.example.com/posts/fec</link>
                  <guid isPermaLink="false">post-1</guid>
                  <dc:creator>Jane Doe</dc:creator>
                  <pubDate>Mon, 06 Jan 2025 16:45:00 GMT</pubDate>
                  <description>&lt;p&gt;Use a &lt;b&gt;Transaction&lt;/b&gt; in C#.&lt;/p&gt;&lt;script&gt;alert('x')&lt;/script&gt;&lt;img src=x onerror=alert(1)&gt;</description>
                </item>
                <item>
                  <title>Relative link, no guid</title>
                  <link>/posts/relative</link>
                  <pubDate>Tue, 07 Jan 2025 08:00:00 -0500</pubDate>
                  <description>Plain</description>
                </item>
                <item>
                  <title>Dangerous link is dropped</title>
                  <link>javascript:alert(1)</link>
                  <guid>post-js</guid>
                </item>
              </channel>
            </rss>
            """;

        var entries = FeedParser.Parse(FeedSourceKinds.RssAtom, Utf8(xml), FeedUrl);

        Assert.Equal(2, entries.Count);
        var first = entries[0];
        Assert.Equal("post-1", first.ExternalId);
        Assert.Equal("Revit 2025 & FilteredElementCollector", first.Title);
        Assert.Equal("https://blog.example.com/posts/fec", first.Url);
        Assert.Equal("Jane Doe", first.Author);
        Assert.Equal(new DateTimeOffset(2025, 1, 6, 16, 45, 0, TimeSpan.Zero), first.PublishedUtc);
        Assert.Equal("Use a Transaction in C#.", first.SummaryText);
        Assert.DoesNotContain("<", first.SummaryText);
        Assert.DoesNotContain("alert", first.SummaryText);

        var second = entries[1];
        Assert.Equal("https://blog.example.com/posts/relative", second.Url);
        Assert.Equal(second.Url, second.ExternalId);
        Assert.Equal(new DateTimeOffset(2025, 1, 7, 13, 0, 0, TimeSpan.Zero), second.PublishedUtc);
    }

    [Fact]
    public void Parses_atom1_entries()
    {
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <title>APS Blog</title>
              <entry>
                <id>tag:aps.example.com,2025:post-9</id>
                <title type="html">Model Derivative &lt;em&gt;update&lt;/em&gt;</title>
                <link rel="self" href="https://aps.example.com/self/9"/>
                <link rel="alternate" type="text/html" href="https://aps.example.com/blog/9"/>
                <author><name>APS Team</name></author>
                <published>2025-03-04T10:15:00+02:00</published>
                <updated>2025-03-05T00:00:00Z</updated>
                <summary type="html">&lt;p&gt;Design Automation for Revit&lt;/p&gt;</summary>
              </entry>
              <entry>
                <id>post-10</id>
                <title>Only updated date</title>
                <link href="https://aps.example.com/blog/10"/>
                <updated>2025-03-06T12:00:00Z</updated>
                <content type="html">&lt;div&gt;Body&lt;/div&gt;</content>
              </entry>
            </feed>
            """;

        var entries = FeedParser.Parse(FeedSourceKinds.RssAtom, Utf8(xml), FeedUrl);

        Assert.Equal(2, entries.Count);
        Assert.Equal("tag:aps.example.com,2025:post-9", entries[0].ExternalId);
        Assert.Equal("Model Derivative update", entries[0].Title);
        Assert.Equal("https://aps.example.com/blog/9", entries[0].Url);
        Assert.Equal("APS Team", entries[0].Author);
        Assert.Equal(new DateTimeOffset(2025, 3, 4, 8, 15, 0, TimeSpan.Zero), entries[0].PublishedUtc);
        Assert.Equal("Design Automation for Revit", entries[0].SummaryText);
        Assert.Equal(new DateTimeOffset(2025, 3, 6, 12, 0, 0, TimeSpan.Zero), entries[1].PublishedUtc);
        Assert.Equal("Body", entries[1].SummaryText);
    }

    [Fact]
    public void Parses_github_releases_json_and_skips_drafts()
    {
        const string json = """
            [
              { "tag_name": "v2.1.0", "name": "Revit Add-in 2.1", "html_url": "https://github.com/acme/addin/releases/tag/v2.1.0",
                "published_at": "2025-02-01T09:30:00Z", "body": "## Changes\n- Supports <b>Revit 2026</b>", "draft": false,
                "author": { "login": "octocat" } },
              { "tag_name": "v2.2.0-draft", "name": "Draft", "html_url": "https://github.com/acme/addin/releases/tag/draft", "draft": true },
              { "tag_name": "v2.0.0", "name": "", "html_url": "https://github.com/acme/addin/releases/tag/v2.0.0", "published_at": null, "body": null }
            ]
            """;

        var entries = FeedParser.Parse(FeedSourceKinds.GitHubReleases, Utf8(json), new Uri("https://api.github.com/repos/acme/addin/releases"));

        Assert.Equal(2, entries.Count);
        Assert.Equal("v2.1.0", entries[0].ExternalId);
        Assert.Equal("Revit Add-in 2.1", entries[0].Title);
        Assert.Equal("https://github.com/acme/addin/releases/tag/v2.1.0", entries[0].Url);
        Assert.Equal("octocat", entries[0].Author);
        Assert.Equal(new DateTimeOffset(2025, 2, 1, 9, 30, 0, TimeSpan.Zero), entries[0].PublishedUtc);
        Assert.Equal("## Changes - Supports Revit 2026", entries[0].SummaryText);
        Assert.Equal("v2.0.0", entries[1].Title);
        Assert.Null(entries[1].PublishedUtc);
    }

    [Theory]
    [InlineData("""<?xml version="1.0"?><!DOCTYPE rss [<!ENTITY xxe SYSTEM "file:///c:/windows/win.ini">]><rss version="2.0"><channel><item><title>&xxe;</title><link>https://x.example.com/</link></item></channel></rss>""")]
    [InlineData("""<?xml version="1.0"?><!DOCTYPE lolz [<!ENTITY lol "lol"><!ENTITY lol2 "&lol;&lol;&lol;&lol;&lol;">]><rss version="2.0"><channel><item><title>&lol2;</title></item></channel></rss>""")]
    [InlineData("""<?xml version="1.0"?><!DOCTYPE feed SYSTEM "http://169.254.169.254/latest/meta-data/"><feed xmlns="http://www.w3.org/2005/Atom"></feed>""")]
    public void Rejects_any_dtd_so_xxe_and_entity_expansion_are_impossible(string xml)
    {
        var ex = Assert.Throws<FeedParseException>(() => FeedParser.Parse(FeedSourceKinds.RssAtom, Utf8(xml), FeedUrl));
        Assert.Contains("DTD", ex.Message);
    }

    [Theory]
    [InlineData(FeedSourceKinds.RssAtom, "<html><body>Not a feed</body></html>")]
    [InlineData(FeedSourceKinds.RssAtom, "<rss><channel><item>")]
    [InlineData(FeedSourceKinds.GitHubReleases, "{\"message\":\"API rate limit exceeded\"}")]
    [InlineData(FeedSourceKinds.GitHubReleases, "not json")]
    public void Rejects_unsupported_or_malformed_payloads(string kind, string payload) =>
        Assert.Throws<FeedParseException>(() => FeedParser.Parse(kind, Utf8(payload), FeedUrl));

    [Theory]
    [InlineData("<p>Hello&nbsp;<b>world</b></p><style>p{}</style>", "Hello world")]
    [InlineData("&lt;script&gt;alert(1)&lt;/script&gt;Safe", "alert(1)Safe")]
    [InlineData("Line<br>break<!-- hidden -->", "Line break")]
    [InlineData(null, "")]
    public void Html_is_reduced_to_plain_text(string? html, string expected) =>
        Assert.Equal(expected, HtmlText.ToPlainText(html, 4000));

    [Fact]
    public void Plain_text_is_capped()
    {
        var text = HtmlText.ToPlainText(string.Join(' ', Enumerable.Repeat("word", 2000)), 100);
        Assert.True(text.Length <= 100);
        Assert.EndsWith("…", text);
    }
}
