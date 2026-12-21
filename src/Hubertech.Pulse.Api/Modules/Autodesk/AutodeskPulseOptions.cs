namespace Hubertech.Pulse.Api.Modules.Autodesk;

public sealed class StackExchangeOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Optional app key (raises the daily quota). Env: <c>AutodeskPulse__StackExchange__ApiKey</c>.</summary>
    public string ApiKey { get; set; } = string.Empty;

    public string Site { get; set; } = "stackoverflow";
    public List<string> Tags { get; set; } = [];
    public int PageSize { get; set; } = 30;

    /// <summary>Stop asking for more tags once <c>quota_remaining</c> drops below this.</summary>
    public int MinQuotaRemaining { get; set; } = 20;
}

public sealed class GitHubDiscoveryOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Optional token for search (30 instead of 10 requests/minute). Env: <c>AutodeskPulse__GitHub__Token</c>.</summary>
    public string Token { get; set; } = string.Empty;

    public List<string> SearchQueries { get; set; } = [];
    public int PerPage { get; set; } = 20;
    public int MaxCandidatesPerRun { get; set; } = 20;

    /// <summary>Unauthenticated search allows 10 requests/minute; 7 s keeps safely under it.</summary>
    public int UnauthenticatedDelaySeconds { get; set; } = 7;
    public int AuthenticatedDelaySeconds { get; set; } = 2;
}

public sealed class BlogrollDiscoveryOptions
{
    public bool Enabled { get; set; } = true;
    public int MaxCandidatesPerRun { get; set; } = 15;

    /// <summary>A discovered feed becomes Active only when at least this many of its items mention Autodesk keywords.</summary>
    public int MinKeywordMatches { get; set; } = 2;

    /// <summary>Recent articles whose pages are scanned for outbound links per run.</summary>
    public int MaxArticlesPerRun { get; set; } = 10;
}

public sealed class SeedFeedOptions
{
    public string Name { get; set; } = string.Empty;
    public string FeedUrl { get; set; } = string.Empty;
    public string Kind { get; set; } = FeedSourceKinds.RssAtom;
    public string DefaultProductsCsv { get; set; } = string.Empty;
    public string DefaultTagsCsv { get; set; } = string.Empty;
}

/// <summary>
/// Bound from the <c>AutodeskPulse</c> section. Collections default to empty here and are filled from
/// <see cref="Defaults"/> only when configuration leaves them empty, because the configuration binder
/// appends to (rather than replaces) pre-populated collections.
/// </summary>
public sealed class AutodeskPulseOptions
{
    public const string SectionName = "AutodeskPulse";
    public const string GeneralProduct = "General";

    public int SyncIntervalMinutes { get; set; } = 30;

    /// <summary>Delay before the startup catch-up pass; unset = <c>AutoDiscovery:StartupDelaySeconds</c>.</summary>
    public int? StartupDelaySeconds { get; set; }

    /// <summary>Turns the background catch-up/timer loop off (manual sync endpoints still work).</summary>
    public bool EnableBackgroundSync { get; set; } = true;

    public List<string> Versions { get; set; } = [];
    public Dictionary<string, string[]> ProductKeywords { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> TopicKeywords { get; set; } = [];
    public List<SeedFeedOptions> SeedFeeds { get; set; } = [];

    /// <summary>Adds the built-in starter sources (<see cref="AutodeskStarterSources"/>) once each.</summary>
    public bool SeedBuiltInSources { get; set; } = true;

    /// <summary>Runs source discovery automatically (on launch and every <see cref="DiscoveryIntervalHours"/>).</summary>
    public bool AutoDiscoverOnStartup { get; set; } = true;

    public double DiscoveryIntervalHours { get; set; } = 6;

    public StackExchangeOptions StackExchange { get; set; } = new();
    public GitHubDiscoveryOptions GitHub { get; set; } = new();
    public BlogrollDiscoveryOptions BlogrollDiscovery { get; set; } = new();

    public TimeSpan DiscoveryInterval => TimeSpan.FromHours(Math.Max(0.25, DiscoveryIntervalHours));

    public TimeSpan SyncInterval => TimeSpan.FromMinutes(Math.Max(1, SyncIntervalMinutes));

    /// <summary>Configured products in display order: Revit, AutoCAD, Civil 3D, APS, then others, General last.</summary>
    public IReadOnlyList<string> Products
    {
        get
        {
            string[] preferred = ["Revit", "AutoCAD", "Civil 3D", "APS"];
            var keys = ProductKeywords.Keys.ToList();
            if (!keys.Contains(GeneralProduct, StringComparer.OrdinalIgnoreCase))
            {
                keys.Add(GeneralProduct);
            }

            int Rank(string key)
            {
                if (key.Equals(GeneralProduct, StringComparison.OrdinalIgnoreCase)) return int.MaxValue;
                var index = Array.FindIndex(preferred, p => p.Equals(key, StringComparison.OrdinalIgnoreCase));
                return index >= 0 ? index : preferred.Length;
            }

            return keys.OrderBy(Rank).ThenBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public string? CanonicalProduct(string? value) =>
        Products.FirstOrDefault(p => string.Equals(p, value?.Trim(), StringComparison.OrdinalIgnoreCase));

    public string? CanonicalVersion(string? value) =>
        Versions.FirstOrDefault(v => string.Equals(v, value?.Trim(), StringComparison.OrdinalIgnoreCase));

    public void ApplyDefaults()
    {
        if (Versions.Count == 0) Versions.AddRange(Defaults.Versions);
        if (ProductKeywords.Count == 0)
        {
            foreach (var (product, terms) in Defaults.ProductKeywords) ProductKeywords[product] = terms;
        }
        if (TopicKeywords.Count == 0) TopicKeywords.AddRange(Defaults.TopicKeywords);
        if (StackExchange.Tags.Count == 0) StackExchange.Tags.AddRange(Defaults.StackExchangeTags);
        if (GitHub.SearchQueries.Count == 0) GitHub.SearchQueries.AddRange(Defaults.GitHubSearchQueries);
    }

    public static class Defaults
    {
        public static readonly string[] Versions = ["2023", "2024", "2025", "2026", "2027"];

        public static readonly IReadOnlyDictionary<string, string[]> ProductKeywords = new Dictionary<string, string[]>
        {
            ["Revit"] = ["Revit", "RevitAPI", "FilteredElementCollector", "DirectShape", "IUpdater", "ExternalEvent", "BIM"],
            ["Civil 3D"] = ["Civil 3D", "Civil3D", "C3D", "CivilDocument", "AeccDb", "TinSurface", "PipeNetwork", "PressurePipe", "Corridor", "Alignment", "Subassembly", "FeatureLine"],
            ["AutoCAD"] = ["AutoCAD", "AcDb", "ObjectARX", "AutoLISP", "CommandMethod", "BlockTableRecord", "PaletteSet", "ObjectId"],
            ["APS"] = ["Autodesk Platform Services", "APS", "Forge", "Design Automation", "Model Derivative", "Data Management"],
            ["General"] = ["Autodesk", "Navisworks", "Vault", "IFC"],
        };

        // Verified Stack Overflow tag slugs only; Civil 3D questions arrive through keyword matching.
        public static readonly string[] StackExchangeTags =
        [
            "revit-api", "autocad-plugin", "autocad", "autodesk-forge", "autodesk-designautomation",
            "autodesk-aec-data-model", "autodesk-construction-cloud", "autodesk",
        ];

        public static readonly string[] GitHubSearchQueries =
            ["revit api addin", "autocad .net plugin", "civil 3d api", "autodesk platform services"];

        public static readonly string[] TopicKeywords =
        [
            "Transaction", "FilteredElementCollector", "DirectShape", "Ribbon", "ExternalEvent", "IUpdater", "RevitAPI",
            "CommandMethod", "ObjectARX", "AutoLISP", "PaletteSet", "CivilDocument", "TinSurface", "Corridor", "Alignment",
            "PipeNetwork", "Subassembly", "WPF", "AddIn", "IFC", "APS", "DesignAutomation",
        ];
    }
}
