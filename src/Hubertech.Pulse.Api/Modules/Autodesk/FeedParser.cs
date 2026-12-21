using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

public sealed record ParsedFeedEntry(
    string ExternalId,
    string Title,
    string Url,
    string? Author,
    DateTimeOffset? PublishedUtc,
    string SummaryText,
    QaStats? Qa = null);

/// <summary>Stack Overflow question counters.</summary>
public sealed record QaStats(int Score, int AnswerCount, bool IsAnswered);

public sealed class FeedParseException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Parses RSS 2.0, Atom 1.0 and GitHub Releases JSON into plain-text entries. XML is read with DTDs
/// prohibited and no resolver (no XXE, no entity expansion); HTML is reduced to plain text; links that
/// are not absolute http(s) URLs (after resolving against the feed URL) are dropped with their entry.
/// </summary>
public static partial class FeedParser
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Content = "http://purl.org/rss/1.0/modules/content/";

    public static IReadOnlyList<ParsedFeedEntry> Parse(string kind, Stream content, Uri feedUrl) =>
        kind == FeedSourceKinds.GitHubReleases ? ParseGitHubReleases(content, feedUrl) : ParseXml(content, feedUrl);

    public static IReadOnlyList<ParsedFeedEntry> ParseXml(Stream content, Uri feedUrl)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            Async = false,
        };

        XDocument document;
        try
        {
            using var reader = XmlReader.Create(content, settings);
            document = XDocument.Load(reader, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            throw new FeedParseException(
                ex.Message.Contains("DTD", StringComparison.OrdinalIgnoreCase)
                    ? "Feed rejected: DTDs are not allowed."
                    : $"Feed is not well-formed XML: {ex.Message}", ex);
        }

        var root = document.Root ?? throw new FeedParseException("Feed is empty.");
        if (root.Name == Atom + "feed")
        {
            return ParseAtom(root, feedUrl);
        }
        if (root.Name.LocalName == "rss")
        {
            return ParseRss(root.Element("channel") ?? throw new FeedParseException("RSS feed has no channel."), feedUrl);
        }

        throw new FeedParseException($"Unsupported feed format '{root.Name.LocalName}'. Expected RSS 2.0 or Atom 1.0.");
    }

    private static List<ParsedFeedEntry> ParseRss(XElement channel, Uri feedUrl)
    {
        var entries = new List<ParsedFeedEntry>();
        foreach (var item in channel.Elements("item"))
        {
            var url = ResolveUrl(item.Element("link")?.Value, feedUrl);
            var title = HtmlText.ToPlainText(item.Element("title")?.Value, AutodeskModel.MaxTitleLength);
            var html = item.Element(Content + "encoded")?.Value ?? item.Element("description")?.Value;
            var summary = HtmlText.ToPlainText(html, AutodeskModel.MaxSummaryLength);
            var published = ParseDate(item.Element("pubDate")?.Value ?? item.Element(Dc + "date")?.Value);
            var author = HtmlText.ToPlainText(item.Element(Dc + "creator")?.Value ?? item.Element("author")?.Value, 200);

            var guid = item.Element("guid")?.Value;
            Add(entries, guid, title, url, author, published, summary);
        }
        return entries;
    }

    private static List<ParsedFeedEntry> ParseAtom(XElement feed, Uri feedUrl)
    {
        var entries = new List<ParsedFeedEntry>();
        foreach (var entry in feed.Elements(Atom + "entry"))
        {
            var links = entry.Elements(Atom + "link").ToList();
            var link = links.FirstOrDefault(l => (string?)l.Attribute("rel") is null or "alternate") ?? links.FirstOrDefault();
            var url = ResolveUrl((string?)link?.Attribute("href"), feedUrl);
            var title = HtmlText.ToPlainText(entry.Element(Atom + "title")?.Value, AutodeskModel.MaxTitleLength);
            var html = entry.Element(Atom + "summary")?.Value ?? entry.Element(Atom + "content")?.Value;
            var summary = HtmlText.ToPlainText(html, AutodeskModel.MaxSummaryLength);
            var published = ParseDate(entry.Element(Atom + "published")?.Value ?? entry.Element(Atom + "updated")?.Value);
            var author = HtmlText.ToPlainText(entry.Element(Atom + "author")?.Element(Atom + "name")?.Value, 200);

            Add(entries, entry.Element(Atom + "id")?.Value, title, url, author, published, summary);
        }
        return entries;
    }

    public static IReadOnlyList<ParsedFeedEntry> ParseGitHubReleases(Stream content, Uri feedUrl)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException ex)
        {
            throw new FeedParseException($"GitHub releases response is not valid JSON: {ex.Message}", ex);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new FeedParseException("GitHub releases response must be a JSON array.");
            }

            var entries = new List<ParsedFeedEntry>();
            foreach (var release in document.RootElement.EnumerateArray())
            {
                if (release.ValueKind != JsonValueKind.Object || GetBool(release, "draft"))
                {
                    continue;
                }

                var tag = GetString(release, "tag_name");
                var title = HtmlText.ToPlainText(GetString(release, "name") is { Length: > 0 } name ? name : tag, AutodeskModel.MaxTitleLength);
                var url = ResolveUrl(GetString(release, "html_url"), feedUrl);
                var published = ParseDate(GetString(release, "published_at"));
                var summary = HtmlText.ToPlainText(GetString(release, "body"), AutodeskModel.MaxSummaryLength);
                var author = release.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object
                    ? GetString(a, "login")
                    : null;

                Add(entries, tag, title, url, author, published, summary);
            }
            return entries;
        }
    }

    private static void Add(
        List<ParsedFeedEntry> entries, string? id, string title, string? url, string? author, DateTimeOffset? published, string summary)
    {
        if (url is null || string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        var externalId = string.IsNullOrWhiteSpace(id) ? url : id.Trim();
        if (externalId.Length > AutodeskModel.MaxExternalIdLength)
        {
            externalId = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(externalId)));
        }

        entries.Add(new ParsedFeedEntry(externalId, title, url, string.IsNullOrWhiteSpace(author) ? null : author, published, summary));
    }

    private static string? ResolveUrl(string? raw, Uri feedUrl)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(feedUrl, raw.Trim(), out var uri))
        {
            return null;
        }
        if ((uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.AbsoluteUri.Length > AutodeskModel.MaxUrlLength)
        {
            return null;
        }
        return uri.AbsoluteUri;
    }

    private static readonly Dictionary<string, string> ZoneOffsets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UT"] = "+0000", ["UTC"] = "+0000", ["GMT"] = "+0000", ["Z"] = "+0000",
        ["EST"] = "-0500", ["EDT"] = "-0400", ["CST"] = "-0600", ["CDT"] = "-0500",
        ["MST"] = "-0700", ["MDT"] = "-0600", ["PST"] = "-0800", ["PDT"] = "-0700",
    };

    /// <summary>Parses RFC 822/1123 (RSS) and RFC 3339 (Atom, GitHub) dates to UTC.</summary>
    public static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        var zone = TrailingZone().Match(text);
        if (zone.Success && ZoneOffsets.TryGetValue(zone.Groups[1].Value, out var offset))
        {
            text = text[..zone.Groups[1].Index] + offset;
        }

        string[] formats =
        [
            "ddd, d MMM yyyy HH:mm:ss zzz", "ddd, d MMM yyyy HH:mm zzz", "d MMM yyyy HH:mm:ss zzz",
            "ddd, d MMM yyyy HH:mm:ss zz", "ddd, dd MMM yyyy HH:mm:ss zzz",
        ];
        var normalized = NumericOffset().Replace(text, "$1$2:$3");
        if (DateTimeOffset.TryParseExact(normalized, formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var exact))
        {
            return exact.ToUniversalTime();
        }
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var parsed))
        {
            return parsed.ToUniversalTime();
        }
        return null;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    [GeneratedRegex(@"\s([A-Za-z]{1,3})$")]
    private static partial Regex TrailingZone();

    [GeneratedRegex(@"([+-])(\d{2})(\d{2})$")]
    private static partial Regex NumericOffset();
}

/// <summary>Reduces untrusted HTML to plain text. The output is only ever rendered as text, never as markup.</summary>
public static partial class HtmlText
{
    public static string ToPlainText(string? html, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var text = ScriptOrStyle().Replace(html, " ");
        text = Comment().Replace(text, " ");
        text = BlockBreak().Replace(text, " ");
        text = Tag().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);
        // A second pass removes tags that were entity-encoded in the source (e.g. &lt;b&gt;).
        text = Tag().Replace(text, string.Empty);
        text = Whitespace().Replace(text, " ").Trim();

        if (text.Length > maxLength)
        {
            var cut = text.LastIndexOf(' ', Math.Max(0, maxLength - 1), Math.Min(maxLength, 80));
            text = text[..(cut > 0 ? cut : maxLength - 1)].TrimEnd() + "…";
        }
        return text;
    }

    [GeneratedRegex(@"<(script|style|noscript|template)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptOrStyle();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"<\s*(br|/p|/div|/li|/h[1-6]|/tr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockBreak();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.Singleline)]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
