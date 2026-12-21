using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Hubertech.Pulse.Api.Modules.Autodesk;

namespace Hubertech.Pulse.Api.Modules.Recipes;

public sealed record ExtractedRecipe(
    string Title,
    string? Author,
    DateTimeOffset? PublishedUtc,
    int? PrepMinutes,
    int? CookMinutes,
    int? TotalMinutes,
    string? YieldText,
    IReadOnlyList<string> Ingredients,
    IReadOnlyList<string> Instructions,
    string? NotesText,
    bool HasStructuredJsonLd);

public sealed record PageMetrics(
    int PreambleWordCount,
    double TextToHtmlRatio,
    int ScriptTagCount,
    int ExternalLinkCount,
    int TrackerHeuristicHits);

/// <param name="Recipe">Null when the page holds no recognizable recipe.</param>
/// <param name="CanonicalUrl">The page's <c>rel=canonical</c> URL when it stays on the same site, else the page URL.</param>
public sealed record RecipeExtraction(ExtractedRecipe? Recipe, PageMetrics Metrics, string CanonicalUrl);

/// <summary>
/// Pulls a recipe out of untrusted HTML. Schema.org JSON-LD is preferred; pages without it fall back to a
/// deterministic heading heuristic ("Ingredients" then "Instructions" / "Directions" / "Method"). Page metrics
/// for <see cref="RecipeRanker"/> are measured on the raw document before any text is stripped.
/// Everything returned is plain text; no markup survives.
/// </summary>
public static partial class RecipeExtractor
{
    public const int MaxListItems = 200;
    public const int MaxItemLength = 2000;
    public const int MaxNotesLength = 4000;

    /// <summary>Ad, analytics and tracking script/pixel hosts and path fragments.</summary>
    public static readonly IReadOnlyList<string> TrackerPatterns =
    [
        "googlesyndication", "doubleclick", "mediavine", "adthrive", "taboola", "outbrain", "googletagmanager",
        "google-analytics", "googletagservices", "amazon-adsystem", "adsbygoogle", "connect.facebook.net", "hotjar",
        "criteo", "pubmatic", "rubiconproject", "scorecardresearch", "quantserve", "ezoic", "raptive", "moatads",
        "adnxs", "chartbeat", "newrelic", "clarity.ms", "pinimg.com/ct", "tiktok.com/i18n/pixel",
    ];

    private static readonly HashSet<string> NonContentTags = ["SCRIPT", "STYLE", "NOSCRIPT", "TEMPLATE", "SVG", "IFRAME", "HEAD"];
    private static readonly HashSet<string> ChromeTags = ["NAV", "HEADER", "FOOTER", "ASIDE", "FORM"];
    private static readonly string[] RecipeCardClassHints =
        ["wprm-recipe-container", "wprm-recipe", "tasty-recipes", "mv-create-card", "recipe-card", "easyrecipe", "recipe-ingredients"];

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        MaxDepth = 64,
    };

    public static RecipeExtraction Extract(string html, Uri pageUri)
    {
        var document = new HtmlParser().ParseDocument(html);
        var canonical = CanonicalUrl(document, pageUri);
        var ingredientsHeading = FindHeading(document, IngredientsHeading());
        var metrics = MeasurePage(document, html, pageUri, PreambleMarker(document, ingredientsHeading));

        var recipe = FromJsonLd(document) ?? FromHeadings(document, ingredientsHeading);
        if (recipe is not null)
        {
            var notes = CollectSection(FindHeading(document, NotesHeading()));
            if (notes.Count > 0)
            {
                recipe = recipe with { NotesText = Truncate(string.Join("\n", notes), MaxNotesLength) };
            }
        }

        return new RecipeExtraction(recipe, metrics, canonical);
    }

    // ------------------------------------------------------------------ JSON-LD

    private static ExtractedRecipe? FromJsonLd(IDocument document)
    {
        foreach (var script in document.QuerySelectorAll("script"))
        {
            var type = script.GetAttribute("type")?.Trim() ?? string.Empty;
            if (!type.StartsWith("application/ld+json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            JsonDocument json;
            try
            {
                json = JsonDocument.Parse(script.TextContent, JsonOptions);
            }
            catch (JsonException)
            {
                continue; // Malformed block: try the next one, then the heuristic.
            }

            using (json)
            {
                if (FindRecipeNode(json.RootElement) is { } node && FromRecipeNode(node) is { } recipe)
                {
                    return recipe;
                }
            }
        }
        return null;
    }

    /// <summary>Breadth-first search through objects, arrays and <c>@graph</c> for a node typed <c>Recipe</c>.</summary>
    private static JsonElement? FindRecipeNode(JsonElement root)
    {
        var queue = new Queue<JsonElement>();
        queue.Enqueue(root);
        var visited = 0;
        while (queue.Count > 0 && visited++ < 5000)
        {
            var element = queue.Dequeue();
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in element.EnumerateArray()) queue.Enqueue(child);
                continue;
            }
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            if (element.TryGetProperty("@type", out var type) && IsRecipeType(type))
            {
                return element;
            }
            foreach (var property in element.EnumerateObject())
            {
                if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    queue.Enqueue(property.Value);
                }
            }
        }
        return null;
    }

    public static bool IsRecipeType(JsonElement type) => type.ValueKind switch
    {
        JsonValueKind.String => IsRecipeTypeName(type.GetString()),
        JsonValueKind.Array => type.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && IsRecipeTypeName(t.GetString())),
        _ => false,
    };

    private static bool IsRecipeTypeName(string? name) =>
        name is not null
        && (name.Equals("Recipe", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("/Recipe", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(":Recipe", StringComparison.OrdinalIgnoreCase));

    private static ExtractedRecipe? FromRecipeNode(JsonElement node)
    {
        var ingredients = Strings(Property(node, "recipeIngredient") ?? Property(node, "ingredients"));
        var instructions = new List<string>();
        if (Property(node, "recipeInstructions") is { } steps)
        {
            CollectInstructions(steps, instructions, depth: 0);
        }

        var title = Clean(Text(Property(node, "name")), MaxItemLength);
        if (title.Length == 0 || (ingredients.Count == 0 && instructions.Count == 0))
        {
            return null;
        }

        var prep = ParseIsoDurationMinutes(Text(Property(node, "prepTime")));
        var cook = ParseIsoDurationMinutes(Text(Property(node, "cookTime")));
        var total = ParseIsoDurationMinutes(Text(Property(node, "totalTime")));
        if (total is null or 0 && (prep ?? 0) + (cook ?? 0) > 0)
        {
            total = (prep ?? 0) + (cook ?? 0);
        }

        var description = Clean(Text(Property(node, "description")), MaxNotesLength);
        return new ExtractedRecipe(
            Truncate(title, RecipeModel.MaxTitleLength),
            NullIfEmpty(Truncate(Authors(Property(node, "author")), 200)),
            FeedParser.ParseDate(Text(Property(node, "datePublished"))),
            prep,
            cook,
            total is 0 ? null : total,
            NullIfEmpty(Truncate(Yield(Property(node, "recipeYield")), 200)),
            Cap(ingredients),
            Cap(instructions),
            NullIfEmpty(description),
            HasStructuredJsonLd: true);
    }

    private static void CollectInstructions(JsonElement element, List<string> output, int depth)
    {
        if (depth > 8 || output.Count >= MaxListItems)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                output.AddRange(SplitInstructionText(element.GetString()));
                break;
            case JsonValueKind.Array:
                foreach (var child in element.EnumerateArray()) CollectInstructions(child, output, depth + 1);
                break;
            case JsonValueKind.Object:
                if (Property(element, "itemListElement") is { } items)
                {
                    // HowToSection (or ItemList): flatten its steps; the section name prefixes its first step.
                    var start = output.Count;
                    CollectInstructions(items, output, depth + 1);
                    var section = Clean(Text(Property(element, "name")), 200);
                    if (section.Length > 0 && output.Count > start && !output[start].StartsWith(section, StringComparison.OrdinalIgnoreCase))
                    {
                        output[start] = $"{section}: {output[start]}";
                    }
                }
                else
                {
                    // HowToStep / HowToDirection / HowToTip: "text", falling back to "name".
                    var text = Clean(Text(Property(element, "text")), MaxItemLength);
                    if (text.Length == 0) text = Clean(Text(Property(element, "name")), MaxItemLength);
                    if (text.Length > 0) output.Add(text);
                }
                break;
        }
    }

    /// <summary>A single instructions string may hold HTML list items, paragraphs or line breaks.</summary>
    private static IEnumerable<string> SplitInstructionText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }
        var parts = StepSeparator().Split(value);
        return parts.Select(p => Clean(p, MaxItemLength)).Where(p => p.Length > 0);
    }

    private static JsonElement? Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    private static string? Text(JsonElement? element) => element switch
    {
        null => null,
        { ValueKind: JsonValueKind.String } e => e.GetString(),
        { ValueKind: JsonValueKind.Number } e => e.GetRawText(),
        { ValueKind: JsonValueKind.Object } e => Text(Property(e, "name")) ?? Text(Property(e, "text")) ?? Text(Property(e, "@value")),
        { ValueKind: JsonValueKind.Array } e => e.EnumerateArray().Select(x => Text(x)).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)),
        _ => null,
    };

    private static List<string> Strings(JsonElement? element) => element switch
    {
        { ValueKind: JsonValueKind.Array } e => e.EnumerateArray().Select(x => Clean(Text(x), MaxItemLength)).Where(x => x.Length > 0).ToList(),
        { ValueKind: JsonValueKind.String } e => SplitInstructionText(e.GetString()).ToList(),
        _ => [],
    };

    private static string Authors(JsonElement? element)
    {
        var names = element is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Select(a => Clean(Text(a), 200))
            : [Clean(Text(element), 200)];
        return string.Join(", ", names.Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary><c>recipeYield</c> is often <c>["4", "4 servings"]</c>: prefer the most descriptive value.</summary>
    private static string Yield(JsonElement? element)
    {
        var values = element is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Select(v => Clean(Text(v), 200)).Where(v => v.Length > 0).ToList()
            : [Clean(Text(element), 200)];
        return values.FirstOrDefault(v => v.Any(char.IsLetter)) ?? values.FirstOrDefault() ?? string.Empty;
    }

    /// <summary>
    /// ISO 8601 duration (<c>P[n]Y[n]M[n]W[n]DT[n]H[n]M[n]S</c>, fractions allowed) to whole minutes.
    /// Null when the value is missing or malformed. Years and months are rejected as nonsensical for recipes.
    /// </summary>
    public static int? ParseIsoDurationMinutes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var match = IsoDuration().Match(value.Trim());
        if (!match.Success || match.Groups.Cast<Group>().Skip(1).All(g => !g.Success) || value.Trim().EndsWith('T')
            || match.Groups["y"].Success || match.Groups["mo"].Success)
        {
            return null;
        }

        double Part(string name) =>
            match.Groups[name].Success ? double.Parse(match.Groups[name].Value.Replace(',', '.'), CultureInfo.InvariantCulture) : 0;

        var minutes = Part("w") * 7 * 24 * 60 + Part("d") * 24 * 60 + Part("h") * 60 + Part("m") + Part("s") / 60;
        return minutes is < 0 or > 60 * 24 * 60 ? null : (int)Math.Round(minutes, MidpointRounding.AwayFromZero);
    }

    // ------------------------------------------------------------------ Heading heuristic

    private static ExtractedRecipe? FromHeadings(IDocument document, IElement? ingredientsHeading)
    {
        var ingredients = CollectSection(ingredientsHeading);
        var instructions = CollectSection(FindHeading(document, InstructionsHeading()));
        if (ingredients.Count == 0 || instructions.Count == 0)
        {
            return null;
        }

        var title = Meta(document, "property", "og:title")
            ?? document.QuerySelector("h1")?.TextContent
            ?? document.Title;
        title = Clean(title, RecipeModel.MaxTitleLength);
        if (title.Length == 0)
        {
            title = "Untitled recipe";
        }

        return new ExtractedRecipe(
            title,
            NullIfEmpty(Clean(Meta(document, "name", "author"), 200)),
            FeedParser.ParseDate(Meta(document, "property", "article:published_time")
                ?? document.QuerySelector("time[datetime]")?.GetAttribute("datetime")),
            null, null, null, null,
            Cap(ingredients),
            Cap(instructions),
            null,
            HasStructuredJsonLd: false);
    }

    private static IElement? FindHeading(IDocument document, Regex pattern) =>
        document.QuerySelectorAll("h1, h2, h3, h4, h5, h6")
            .FirstOrDefault(h => pattern.IsMatch(h.TextContent) && h.TextContent.Trim().Length <= 80);

    private static int HeadingLevel(IElement element) =>
        element.LocalName is ['h', var digit] && char.IsAsciiDigit(digit) ? digit - '0' : 0;

    /// <summary>
    /// Items that follow <paramref name="heading"/> until the next heading of the same or higher rank: list
    /// items when there are lists, otherwise paragraphs. If the heading sits alone in a wrapper (e.g.
    /// <c>&lt;div&gt;&lt;h2&gt;Ingredients&lt;/h2&gt;&lt;/div&gt;&lt;ul&gt;…</c>), the wrapper's siblings are searched, up to three levels.
    /// </summary>
    private static List<string> CollectSection(IElement? heading)
    {
        var items = new List<string>();
        if (heading is null)
        {
            return items;
        }

        var level = HeadingLevel(heading);
        var anchor = heading;
        for (var climb = 0; climb < 3 && items.Count == 0 && anchor is not null && anchor.LocalName != "body"; climb++)
        {
            var listItems = new List<string>();
            var paragraphs = new List<string>();
            for (var sibling = anchor.NextElementSibling; sibling is not null; sibling = sibling.NextElementSibling)
            {
                if (IsSectionBoundary(sibling, level))
                {
                    break;
                }
                listItems.AddRange(ListItems(sibling));
                if (sibling.LocalName == "p")
                {
                    paragraphs.Add(Clean(sibling.TextContent, MaxItemLength));
                }
                else
                {
                    paragraphs.AddRange(sibling.QuerySelectorAll("p").Select(p => Clean(p.TextContent, MaxItemLength)));
                }
            }
            items = (listItems.Count > 0 ? listItems : paragraphs).Where(i => i.Length > 0).Take(MaxListItems).ToList();
            anchor = anchor.ParentElement;
        }
        return items;
    }

    private static bool IsSectionBoundary(IElement element, int level)
    {
        var own = HeadingLevel(element);
        if (own > 0 && own <= level)
        {
            return true;
        }
        return element.QuerySelectorAll("h1, h2, h3, h4, h5, h6").Any(h => HeadingLevel(h) <= level);
    }

    /// <summary>Leaf list items only, so nested lists are not counted twice.</summary>
    private static IEnumerable<string> ListItems(IElement element)
    {
        IEnumerable<IElement> candidates = element.LocalName == "li"
            ? [element, .. element.QuerySelectorAll("li")]
            : element.QuerySelectorAll("li");
        return candidates
            .Where(li => li.QuerySelector("li") is null)
            .Select(li => Clean(li.TextContent, MaxItemLength))
            .Where(t => t.Length > 0);
    }

    // ------------------------------------------------------------------ Page metrics

    private static IElement? PreambleMarker(IDocument document, IElement? ingredientsHeading)
    {
        var card = document.Body?.Descendants<IElement>().FirstOrDefault(e =>
        {
            var className = e.ClassName;
            return className is not null && RecipeCardClassHints.Any(h => className.Contains(h, StringComparison.OrdinalIgnoreCase));
        });

        if (card is null) return ingredientsHeading;
        if (ingredientsHeading is null) return card;
        // Whichever comes first in document order.
        return (card.CompareDocumentPosition(ingredientsHeading) & DocumentPositions.Following) != 0 ? card : ingredientsHeading;
    }

    private static PageMetrics MeasurePage(IDocument document, string html, Uri pageUri, IElement? marker)
    {
        var scripts = 0;
        var trackers = 0;
        foreach (var script in document.QuerySelectorAll("script"))
        {
            if (IsExecutableScript(script.GetAttribute("type")))
            {
                scripts++;
            }
            if (ContainsTracker(script.GetAttribute("src")) || (script.GetAttribute("src") is null && ContainsTracker(script.TextContent)))
            {
                trackers++;
            }
        }
        foreach (var element in document.QuerySelectorAll("iframe[src], img[src], link[href]"))
        {
            if (ContainsTracker(element.GetAttribute("src") ?? element.GetAttribute("href")))
            {
                trackers++;
            }
        }

        var pageDomain = RegistrableDomain(pageUri.IdnHost);
        var externalLinks = 0;
        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            if (Uri.TryCreate(pageUri, anchor.GetAttribute("href"), out var target)
                && (target.Scheme == Uri.UriSchemeHttp || target.Scheme == Uri.UriSchemeHttps)
                && !string.Equals(RegistrableDomain(target.IdnHost), pageDomain, StringComparison.OrdinalIgnoreCase))
            {
                externalLinks++;
            }
        }

        var (textLength, preambleWords) = MeasureText(document.Body, marker);
        var ratio = html.Length == 0 ? 0 : Math.Round(Math.Min(1, (double)textLength / html.Length), 4);
        return new PageMetrics(preambleWords, ratio, scripts, externalLinks, trackers);
    }

    private static bool IsExecutableScript(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return true;
        var t = type.Split(';')[0].Trim().ToLowerInvariant();
        return t is "module" or "text/javascript" or "application/javascript" or "application/ecmascript"
            or "text/ecmascript" or "text/jscript" or "text/livescript";
    }

    private static bool ContainsTracker(string? value) =>
        !string.IsNullOrEmpty(value) && TrackerPatterns.Any(p => value.Contains(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// One pass over visible text in document order: total visible characters (for the text/HTML ratio) and the
    /// words that come before <paramref name="marker"/> (the preamble), skipping navigation, header and footer chrome.
    /// </summary>
    private static (int TextLength, int PreambleWords) MeasureText(IElement? body, IElement? marker)
    {
        if (body is null)
        {
            return (0, 0);
        }

        var textLength = 0;
        var preambleWords = 0;
        var beforeMarker = marker is not null;
        var stack = new Stack<(INode Node, bool InChrome)>();
        stack.Push((body, false));
        while (stack.Count > 0)
        {
            var (node, inChrome) = stack.Pop();
            if (node is IElement element)
            {
                if (ReferenceEquals(element, marker))
                {
                    beforeMarker = false;
                }
                if (NonContentTags.Contains(element.TagName))
                {
                    continue;
                }
                var chrome = inChrome || ChromeTags.Contains(element.TagName);
                for (var i = element.ChildNodes.Length - 1; i >= 0; i--)
                {
                    stack.Push((element.ChildNodes[i], chrome));
                }
            }
            else if (node is IText text)
            {
                var data = Whitespace().Replace(text.Data, " ").Trim();
                if (data.Length == 0) continue;
                textLength += data.Length + 1;
                if (beforeMarker && !inChrome)
                {
                    preambleWords += Word().Count(data);
                }
            }
        }
        return (textLength, marker is null ? 0 : preambleWords);
    }

    // ------------------------------------------------------------------ URLs and domains

    /// <summary>
    /// The page's same-site <c>rel=canonical</c>, else the page URL. A canonical that names the bare home page from a
    /// deeper page is a site template mistake (every page would collapse into one recipe), so it is ignored too.
    /// </summary>
    private static string CanonicalUrl(IDocument document, Uri pageUri)
    {
        var href = document.QuerySelector("link[rel~='canonical' i][href]")?.GetAttribute("href");
        if (href is not null
            && Uri.TryCreate(pageUri, href.Trim(), out var canonical)
            && (canonical.Scheme == Uri.UriSchemeHttp || canonical.Scheme == Uri.UriSchemeHttps)
            && string.Equals(RegistrableDomain(canonical.IdnHost), RegistrableDomain(pageUri.IdnHost), StringComparison.OrdinalIgnoreCase)
            && !(IsHomePage(canonical) && !IsHomePage(pageUri)))
        {
            return WithoutFragment(canonical);
        }
        return WithoutFragment(pageUri);
    }

    private static bool IsHomePage(Uri uri) => uri.AbsolutePath is "/" or "";

    public static string WithoutFragment(Uri uri) => new UriBuilder(uri) { Fragment = string.Empty }.Uri.AbsoluteUri;

    /// <summary>The host shown to users and used for obscurity: lowercase, without a leading <c>www.</c>.</summary>
    public static string SourceDomainOf(Uri uri)
    {
        var host = uri.IdnHost.ToLowerInvariant();
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }

    private static readonly HashSet<string> SecondLevelLabels = ["co", "com", "org", "net", "gov", "ac", "edu", "or", "ne", "go"];

    /// <summary>
    /// Approximates the registrable domain without a public-suffix list: the last two labels, or the last
    /// three for common two-letter country second-level zones such as <c>co.uk</c> or <c>com.au</c>.
    /// </summary>
    public static string RegistrableDomain(string host)
    {
        var labels = host.ToLowerInvariant().TrimEnd('.').Split('.');
        if (labels.Length <= 2 || System.Net.IPAddress.TryParse(host.Trim('[', ']'), out _))
        {
            return host.ToLowerInvariant();
        }
        var take = labels[^1].Length == 2 && SecondLevelLabels.Contains(labels[^2]) ? 3 : 2;
        return string.Join('.', labels[^Math.Min(take, labels.Length)..]);
    }

    // ------------------------------------------------------------------ Text helpers

    private static string? Meta(IDocument document, string attribute, string value) =>
        document.QuerySelectorAll("meta")
            .FirstOrDefault(m => string.Equals(m.GetAttribute(attribute), value, StringComparison.OrdinalIgnoreCase))
            ?.GetAttribute("content");

    private static string Clean(string? value, int maxLength) => HtmlText.ToPlainText(value, maxLength);

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..(maxLength - 1)].TrimEnd() + "…";

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private static List<string> Cap(List<string> items) => items.Take(MaxListItems).ToList();

    [GeneratedRegex(@"^P(?:(?<y>\d+(?:[.,]\d+)?)Y)?(?:(?<mo>\d+(?:[.,]\d+)?)M)?(?:(?<w>\d+(?:[.,]\d+)?)W)?(?:(?<d>\d+(?:[.,]\d+)?)D)?(?:T(?:(?<h>\d+(?:[.,]\d+)?)H)?(?:(?<m>\d+(?:[.,]\d+)?)M)?(?:(?<s>\d+(?:[.,]\d+)?)S)?)?$", RegexOptions.IgnoreCase)]
    private static partial Regex IsoDuration();

    [GeneratedRegex(@"\bingredients?\b", RegexOptions.IgnoreCase)]
    private static partial Regex IngredientsHeading();

    [GeneratedRegex(@"\b(instructions?|directions?|method)\b", RegexOptions.IgnoreCase)]
    private static partial Regex InstructionsHeading();

    [GeneratedRegex(@"^\s*(recipe\s+)?(notes?|tips)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NotesHeading();

    [GeneratedRegex(@"<\s*(?:/?li|/?p|br\s*/?|/?ol|/?ul)\b[^>]*>|\r?\n", RegexOptions.IgnoreCase)]
    private static partial Regex StepSeparator();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}'’-]*")]
    private static partial Regex Word();
}
