using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Hubertech.Pulse.Api.Modules.Recipes;

public static class RecipeSeedKinds
{
    public const string RssAtom = "RssAtom";
    public const string Sitemap = "Sitemap";
    public const string SinglePage = "SinglePage";

    public static readonly IReadOnlyList<string> All = [RssAtom, Sitemap, SinglePage];

    public static string? Normalize(string? value) =>
        All.FirstOrDefault(k => string.Equals(k, value?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// A recipe source with a shared lifecycle (<see cref="BackoffPolicy"/>): Candidate sources found by discovery become
/// Active once they yield a recipe that passes the anti-SEO bar; failing or bloated sources go Stale, Quarantined
/// and finally Retired, unless the user pins them.
/// </summary>
public sealed class RecipeSeed : ISourceHealthState
{
    public const int DefaultMaxPages = 25;
    public const int MaxPagesHardCap = 100;

    public Guid Id { get; set; }
    public required string Name { get; set; }
    public required string Url { get; set; }
    public required string Kind { get; set; }
    public bool IsEnabled { get; set; } = true;
    public int MaxPagesPerCrawl { get; set; } = DefaultMaxPages;
    public DateTimeOffset? LastCrawledUtc { get; set; }
    public string? LastError { get; set; }

    public SourceLifecycleState State { get; set; } = SourceLifecycleState.Active;
    public DiscoveryChannel DiscoveredVia { get; set; } = DiscoveryChannel.Manual;

    /// <summary>The site this source stands for (lowercase host without <c>www.</c>, as in <see cref="RecipeDocument.SourceDomain"/>).</summary>
    public string? DomainHost { get; set; }

    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? NextRetryUtc { get; set; }
    public DateTimeOffset? LastSuccessUtc { get; set; }
    public int? LastHttpStatus { get; set; }

    /// <summary>Mean anti-SEO score of this source's stored recipes (0 until it has any).</summary>
    public double AvgAntiSeoScore { get; set; }

    /// <summary>Stored recipes that came from this source.</summary>
    public int RecipesYielded { get; set; }

    public bool UserPinned { get; set; }
    public DateTimeOffset? StateChangedUtc { get; set; }

    public List<RecipeDocument> Documents { get; set; } = [];

    // Not stored: recipe sources are judged by AvgAntiSeoScore, not by feed recency or the generic quality score.
    private DateTimeOffset? _lastPublishedUtc;

    DateTimeOffset? ISourceHealthState.LastPublishedUtc { get => _lastPublishedUtc; set => _lastPublishedUtc = value; }

    double? ISourceHealthState.QualityScore { get => RecipesYielded == 0 ? null : AvgAntiSeoScore / 100; set { } }
}

/// <summary>
/// One rotating discovery query (<c>recipe_discovery_queries</c>). The least recently run query goes next, and
/// <see cref="LastPageFetched"/> advances only after a successful search, so restarts continue where they left off.
/// </summary>
public sealed class DiscoveryQueryState
{
    public const int MaxQueryLength = 200;

    public Guid Id { get; set; }
    public required string QueryText { get; set; }
    public int LastPageFetched { get; set; }
    public DateTimeOffset? LastRunUtc { get; set; }
    public string? LastError { get; set; }
    public int RecipesFound { get; set; }
}

public sealed class RecipeDocument
{
    public Guid Id { get; set; }
    public Guid SeedId { get; set; }
    public RecipeSeed? Seed { get; set; }

    public required string CanonicalUrl { get; set; }
    public required string SourceDomain { get; set; }
    public required string Title { get; set; }
    public string? Author { get; set; }
    public DateTimeOffset? PublishedUtc { get; set; }
    public DateTimeOffset CrawledUtc { get; set; }
    public int? PrepMinutes { get; set; }
    public int? CookMinutes { get; set; }
    public int? TotalMinutes { get; set; }
    public string? YieldText { get; set; }

    /// <summary>JSON <c>string[]</c>, plain text only.</summary>
    public string IngredientsJson { get; set; } = "[]";

    /// <summary>JSON <c>string[]</c>, plain text only.</summary>
    public string InstructionsJson { get; set; } = "[]";

    public string? NotesText { get; set; }
    public bool HasStructuredJsonLd { get; set; }
    public int PreambleWordCount { get; set; }
    public double TextToHtmlRatio { get; set; }
    public int ScriptTagCount { get; set; }
    public int ExternalLinkCount { get; set; }
    public int TrackerHeuristicHits { get; set; }
    public double AntiSeoScore { get; set; }
    public string ScoreBreakdownJson { get; set; } = "{}";
    public bool IsSaved { get; set; }
}

public static class RecipeModel
{
    public const int MaxUrlLength = 2048;
    public const int MaxTitleLength = 300;
    public const int MaxErrorLength = 1000;

    // Same INTEGER Unix-millisecond encoding as Autodesk Pulse, so SQLite can sort and compare natively.
    private static readonly ValueConverter<DateTimeOffset, long> UnixMs = new(
        v => v.ToUnixTimeMilliseconds(), v => DateTimeOffset.FromUnixTimeMilliseconds(v));

    private static readonly ValueConverter<DateTimeOffset?, long?> NullableUnixMs = new(
        v => v.HasValue ? v.Value.ToUnixTimeMilliseconds() : null,
        v => v.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(v.Value) : null);

    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RecipeSeed>(e =>
        {
            e.ToTable("recipe_seeds");
            e.HasKey(s => s.Id);
            e.Property(s => s.Name).HasMaxLength(200);
            e.Property(s => s.Url).HasMaxLength(MaxUrlLength);
            e.HasIndex(s => s.Url).IsUnique();
            e.Property(s => s.Kind).HasMaxLength(16);
            e.Property(s => s.MaxPagesPerCrawl).HasDefaultValue(RecipeSeed.DefaultMaxPages);
            e.Property(s => s.LastError).HasMaxLength(MaxErrorLength);
            e.Property(s => s.LastCrawledUtc).HasConversion(NullableUnixMs);
            e.HasMany(s => s.Documents).WithOne(d => d.Seed).HasForeignKey(d => d.SeedId).OnDelete(DeleteBehavior.Cascade);
            e.Property(s => s.State).HasColumnName("LifecycleState").HasConversion<string>().HasMaxLength(16);
            e.Property(s => s.DiscoveredVia).HasConversion<string>().HasMaxLength(16);
            e.Property(s => s.DomainHost).HasMaxLength(253);
            e.HasIndex(s => s.DomainHost);
            e.HasIndex(s => s.State);
            e.Property(s => s.NextRetryUtc).HasConversion(NullableUnixMs);
            e.Property(s => s.LastSuccessUtc).HasConversion(NullableUnixMs);
            e.Property(s => s.StateChangedUtc).HasConversion(NullableUnixMs);
        });

        modelBuilder.Entity<DiscoveryQueryState>(e =>
        {
            e.ToTable("recipe_discovery_queries");
            e.HasKey(q => q.Id);
            e.Property(q => q.QueryText).HasMaxLength(DiscoveryQueryState.MaxQueryLength);
            e.HasIndex(q => q.QueryText).IsUnique();
            e.Property(q => q.LastError).HasMaxLength(MaxErrorLength);
            e.Property(q => q.LastRunUtc).HasConversion(NullableUnixMs);
        });

        modelBuilder.Entity<RecipeDocument>(e =>
        {
            e.ToTable("recipe_documents");
            e.HasKey(d => d.Id);
            e.Property(d => d.CanonicalUrl).HasMaxLength(MaxUrlLength);
            e.HasIndex(d => d.CanonicalUrl).IsUnique();
            e.Property(d => d.SourceDomain).HasMaxLength(253);
            e.HasIndex(d => d.SourceDomain);
            e.HasIndex(d => d.AntiSeoScore);
            e.Property(d => d.Title).HasMaxLength(MaxTitleLength);
            e.Property(d => d.Author).HasMaxLength(200);
            e.Property(d => d.YieldText).HasMaxLength(200);
            e.Property(d => d.NotesText).HasMaxLength(4000);
            e.Property(d => d.ScoreBreakdownJson).HasMaxLength(8000);
            e.Property(d => d.PublishedUtc).HasConversion(NullableUnixMs);
            e.Property(d => d.CrawledUtc).HasConversion(UnixMs);
        });
    }
}
