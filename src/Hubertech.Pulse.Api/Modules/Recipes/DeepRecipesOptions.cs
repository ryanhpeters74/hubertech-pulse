namespace Hubertech.Pulse.Api.Modules.Recipes;

public sealed class RecipeSeedSourceOptions
{
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Kind { get; set; } = RecipeSeedKinds.RssAtom;
    public int MaxPagesPerCrawl { get; set; } = RecipeSeed.DefaultMaxPages;
}

/// <summary>
/// Weights and thresholds for <see cref="RecipeRanker"/>. Reward weights add up to the 100-point scale;
/// penalties subtract from it. Every value is configurable under <c>DeepRecipes:RankingWeights</c>.
/// </summary>
public sealed class RankingWeights
{
    // Rewards (maximum points).
    public double Completeness { get; set; } = 30;
    public double StructuredData { get; set; } = 10;
    public double TextRatio { get; set; } = 25;
    public double Obscurity { get; set; } = 35;

    // Penalties (maximum points deducted).
    public double ScriptPenalty { get; set; } = 15;
    public double TrackerPenalty { get; set; } = 25;
    public double ExternalLinkPenalty { get; set; } = 10;
    public double PreamblePenalty { get; set; } = 20;

    // Thresholds.
    public int FullIngredientCount { get; set; } = 5;
    public int FullInstructionCount { get; set; } = 3;
    public double FullTextToHtmlRatio { get; set; } = 0.25;
    public int ScriptAllowance { get; set; } = 5;
    public int ScriptsForFullPenalty { get; set; } = 40;
    public int TrackersForFullPenalty { get; set; } = 5;
    public int ExternalLinkAllowance { get; set; } = 20;
    public int ExternalLinksForFullPenalty { get; set; } = 120;
    public int PreambleAllowanceWords { get; set; } = 150;
    public int PreambleWordsForFullPenalty { get; set; } = 1200;
}

/// <summary>Marginalia Search API settings (<c>DeepRecipes:Discovery</c>).</summary>
public sealed class MarginaliaDiscoveryOptions
{
    public const string DefaultBaseUrl = "https://api2.marginalia-search.com";
    public const string PublicKey = "public";

    /// <summary>HTTPS only. Anything else (including the retired api.marginalia.nu hosts) falls back to the default.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>
    /// <c>public</c> shares one rate-limited pool that answers HTTP 429 (or 503) when busy. A free non-commercial key can be
    /// requested from contact@marginalia-search.com; set it with <c>DeepRecipes__Discovery__ApiKey</c>.
    /// </summary>
    public string ApiKey { get; set; } = PublicKey;

    public int DefaultCount { get; set; } = 20;
    public int TimeoutMs { get; set; } = 150;
    public int MaxPerDomain { get; set; } = 2;
    public int MaxPagesInspectedPerRun { get; set; } = 25;
    public double MinAntiSeoScoreToAdmit { get; set; } = 45;
    public List<string> StarterQueries { get; set; } = [];

    public const string DefaultWibyBaseUrl = "https://wiby.me";

    /// <summary>
    /// When Marginalia is rate limited, fails or returns nothing usable, ask Wiby (keyless, small-web search) for the
    /// same query and page. Hits go through the same safety, robots.txt and ranking checks.
    /// </summary>
    public bool WibyFallbackEnabled { get; set; } = true;

    /// <summary>HTTPS only; anything else falls back to <see cref="DefaultWibyBaseUrl"/>.</summary>
    public string WibyBaseUrl { get; set; } = DefaultWibyBaseUrl;

    public bool UsesPublicKey => string.IsNullOrWhiteSpace(ApiKey) || ApiKey.Trim() == PublicKey;
}

public sealed class LinkGraphOptions
{
    public bool Enabled { get; set; } = true;
    public int MaxNewDomainsPerRun { get; set; } = 10;

    /// <summary>Only pages at least this clean contribute outbound links.</summary>
    public double MinSourceScore { get; set; } = 65;
}

/// <summary>Bound from the <c>DeepRecipes</c> section.</summary>
public sealed class DeepRecipesOptions
{
    public const string SectionName = "DeepRecipes";

    /// <summary>
    /// Re-crawl cadence for Active RSS/sitemap sources while the app is open (default 6 h). <c>0</c> turns re-crawling
    /// off; discovery still runs on its own schedule.
    /// </summary>
    public double CrawlIntervalHours { get; set; } = 6;

    /// <summary>Delay before the first background pass; unset = <c>AutoDiscovery:StartupDelaySeconds</c>.</summary>
    public int? StartupDelaySeconds { get; set; }

    /// <summary>Run web discovery automatically (on launch when due, then every <see cref="DiscoveryIntervalHours"/>).</summary>
    public bool AutoDiscoverOnStartup { get; set; } = true;

    public double DiscoveryIntervalHours { get; set; } = 6;

    public MarginaliaDiscoveryOptions Discovery { get; set; } = new();
    public LinkGraphOptions LinkGraph { get; set; } = new();

    /// <summary>Add <see cref="RecipeStarterSources"/> once each on startup, so a first run has recipes without a Marginalia key.</summary>
    public bool SeedBuiltInSources { get; set; } = true;

    public List<RecipeSeedSourceOptions> SeedSources { get; set; } = [];

    public RankingWeights RankingWeights { get; set; } = new();

    public bool ScheduledCrawlingEnabled => CrawlIntervalHours > 0;

    public TimeSpan CrawlInterval => TimeSpan.FromHours(Math.Max(CrawlIntervalHours, 1.0 / 60));

    public TimeSpan DiscoveryInterval => TimeSpan.FromHours(Math.Max(DiscoveryIntervalHours, 0.25));

    /// <summary>Clamps every discovery setting into its documented range.</summary>
    public void Normalize()
    {
        var d = Discovery;
        d.BaseUrl = IsHttpsUrl(d.BaseUrl) ? d.BaseUrl.Trim().TrimEnd('/') : MarginaliaDiscoveryOptions.DefaultBaseUrl;
        d.WibyBaseUrl = Uri.TryCreate(d.WibyBaseUrl?.Trim(), UriKind.Absolute, out var wiby) && wiby.Scheme == Uri.UriSchemeHttps
            ? d.WibyBaseUrl.Trim().TrimEnd('/')
            : MarginaliaDiscoveryOptions.DefaultWibyBaseUrl;
        d.ApiKey = string.IsNullOrWhiteSpace(d.ApiKey) ? MarginaliaDiscoveryOptions.PublicKey : d.ApiKey.Trim();
        d.DefaultCount = Math.Clamp(d.DefaultCount, 1, 100);
        d.TimeoutMs = Math.Clamp(d.TimeoutMs, 50, 250);
        d.MaxPerDomain = Math.Clamp(d.MaxPerDomain, 1, 100);
        d.MaxPagesInspectedPerRun = Math.Clamp(d.MaxPagesInspectedPerRun, 1, 200);
        d.MinAntiSeoScoreToAdmit = Math.Clamp(d.MinAntiSeoScoreToAdmit, 0, 100);
        d.StarterQueries = d.StarterQueries
            .Select(q => q.Trim())
            .Where(q => q.Length is > 0 and <= DiscoveryQueryState.MaxQueryLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        LinkGraph.MaxNewDomainsPerRun = Math.Clamp(LinkGraph.MaxNewDomainsPerRun, 0, 100);
        LinkGraph.MinSourceScore = Math.Clamp(LinkGraph.MinSourceScore, 0, 100);
    }

    private static bool IsHttpsUrl(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host is not ("api.marginalia.nu" or "api.marginalia-search.com");
}
