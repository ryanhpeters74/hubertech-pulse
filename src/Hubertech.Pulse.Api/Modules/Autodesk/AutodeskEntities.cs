using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

public static class FeedSourceKinds
{
    public const string RssAtom = "RssAtom";
    public const string GitHubReleases = "GitHubReleases";

    /// <summary>Synthetic per-tag Stack Exchange source, synced by StackExchangeSyncService (never user-created).</summary>
    public const string StackExchange = "StackExchange";

    /// <summary>Kinds a user can add.</summary>
    public static readonly IReadOnlyList<string> All = [RssAtom, GitHubReleases];

    public static string? Normalize(string? kind) =>
        All.FirstOrDefault(k => string.Equals(k, kind?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>Which stream a source belongs to (the UI's Channel filter). Stored as text.</summary>
public enum AutodeskOriginChannel
{
    RssAtom,
    GitHubReleasesAtom,
    StackExchangeApi,
}

public static class SnippetLanguages
{
    public static readonly IReadOnlyList<string> All = ["csharp", "powershell", "lisp", "xml", "json", "text"];

    public static string? Normalize(string? language) =>
        All.FirstOrDefault(l => string.Equals(l, language?.Trim(), StringComparison.OrdinalIgnoreCase));
}

public sealed class AutodeskFeedSource : ISourceHealthState
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public required string FeedUrl { get; set; }
    public required string Kind { get; set; }
    public string DefaultProductsCsv { get; set; } = string.Empty;
    public string DefaultTagsCsv { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public string? ETag { get; set; }
    public DateTimeOffset? LastModifiedUtc { get; set; }
    public DateTimeOffset? LastSyncedUtc { get; set; }
    public string? LastError { get; set; }
    public int ItemCount { get; set; }

    // Self-healing lifecycle (see BackoffPolicy).
    public SourceLifecycleState State { get; set; } = SourceLifecycleState.Active;
    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? NextRetryUtc { get; set; }
    public DateTimeOffset? LastSuccessUtc { get; set; }
    public DateTimeOffset? LastPublishedUtc { get; set; }
    public int? LastHttpStatus { get; set; }
    public double? QualityScore { get; set; }
    public bool UserPinned { get; set; }
    public DiscoveryChannel DiscoveredVia { get; set; } = DiscoveryChannel.Manual;
    public DateTimeOffset? StateChangedUtc { get; set; }

    public AutodeskOriginChannel OriginChannel { get; set; } = AutodeskOriginChannel.RssAtom;

    /// <summary>Home page used to look for a moved feed; null = the feed URL's origin.</summary>
    public string? SiteRootUrl { get; set; }

    /// <summary>The previous feed URL when the address was last rewritten automatically (redirect or relocation).</summary>
    public string? HealedFromUrl { get; set; }

    public DateTimeOffset? HealedUtc { get; set; }

    public List<AutodeskPulseItem> Items { get; set; } = [];
}

public sealed class AutodeskPulseItem
{
    public Guid Id { get; set; }
    public Guid FeedSourceId { get; set; }
    public AutodeskFeedSource? FeedSource { get; set; }
    public required string ExternalId { get; set; }
    public required string Title { get; set; }
    public required string Url { get; set; }
    public string? Author { get; set; }
    public DateTimeOffset? PublishedUtc { get; set; }
    public DateTimeOffset FetchedUtc { get; set; }
    public string SummaryText { get; set; } = string.Empty;
    public string DetectedProductsCsv { get; set; } = string.Empty;
    public string DetectedVersionsCsv { get; set; } = string.Empty;
    public string TagsCsv { get; set; } = string.Empty;
    public required string ContentHash { get; set; }
    public bool IsRead { get; set; }
    public bool IsBookmarked { get; set; }

    // Stack Overflow questions only; null for RSS/Atom/GitHub items.
    public int? ScoreOrVotes { get; set; }
    public int? AnswerCount { get; set; }
    public bool? IsAnswered { get; set; }
}

public sealed class AutodeskSnippet
{
    public Guid Id { get; set; }
    public Guid? PulseItemId { get; set; }
    public AutodeskPulseItem? PulseItem { get; set; }
    public required string Title { get; set; }
    public required string Language { get; set; }
    public required string Code { get; set; }
    public string ProductsCsv { get; set; } = string.Empty;
    public string VersionsCsv { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}

public static class AutodeskModel
{
    public const string ItemsTable = "autodesk_pulse_items";
    public const string FtsTable = "autodesk_pulse_items_fts";

    public const int MaxTitleLength = 500;
    public const int MaxUrlLength = 2048;
    public const int MaxExternalIdLength = 512;
    public const int MaxSummaryLength = 4000;
    public const int MaxCodeLength = 100_000;

    /// <summary>
    /// SQLite cannot compare or ORDER BY EF's default TEXT DateTimeOffset encoding, so this module's
    /// timestamps are stored as UTC Unix milliseconds (INTEGER), which sort and filter natively.
    /// </summary>
    private static readonly ValueConverter<DateTimeOffset, long> UnixMs = new(
        v => v.ToUnixTimeMilliseconds(),
        v => DateTimeOffset.FromUnixTimeMilliseconds(v));

    private static readonly ValueConverter<DateTimeOffset?, long?> NullableUnixMs = new(
        v => v.HasValue ? v.Value.ToUnixTimeMilliseconds() : null,
        v => v.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(v.Value) : null);

    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AutodeskFeedSource>(e =>
        {
            e.ToTable("autodesk_feed_sources");
            e.HasKey(s => s.Id);
            e.Property(s => s.Name).HasMaxLength(200);
            e.Property(s => s.FeedUrl).HasMaxLength(MaxUrlLength);
            e.HasIndex(s => s.FeedUrl).IsUnique();
            e.Property(s => s.Kind).HasMaxLength(32);
            e.Property(s => s.DefaultProductsCsv).HasMaxLength(500);
            e.Property(s => s.DefaultTagsCsv).HasMaxLength(1000);
            e.Property(s => s.ETag).HasMaxLength(512);
            e.Property(s => s.LastError).HasMaxLength(1000);
            e.Property(s => s.LastModifiedUtc).HasConversion(NullableUnixMs);
            e.Property(s => s.LastSyncedUtc).HasConversion(NullableUnixMs);
            e.Property(s => s.State).HasColumnName("LifecycleState").HasConversion<string>().HasMaxLength(16);
            e.Property(s => s.OriginChannel).HasConversion<string>().HasMaxLength(24);
            e.Property(s => s.SiteRootUrl).HasMaxLength(MaxUrlLength);
            e.Property(s => s.HealedFromUrl).HasMaxLength(MaxUrlLength);
            e.Property(s => s.DiscoveredVia).HasConversion<string>().HasMaxLength(16);
            e.Property(s => s.NextRetryUtc).HasConversion(NullableUnixMs);
            e.Property(s => s.HealedUtc).HasConversion(NullableUnixMs);
            e.Property(s => s.LastSuccessUtc).HasConversion(NullableUnixMs);
            e.Property(s => s.LastPublishedUtc).HasConversion(NullableUnixMs);
            e.Property(s => s.StateChangedUtc).HasConversion(NullableUnixMs);
            e.HasIndex(s => s.State);
            e.HasMany(s => s.Items).WithOne(i => i.FeedSource).HasForeignKey(i => i.FeedSourceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AutodeskPulseItem>(e =>
        {
            e.ToTable(ItemsTable);
            e.HasKey(i => i.Id);
            e.HasIndex(i => new { i.FeedSourceId, i.ExternalId }).IsUnique();
            e.HasIndex(i => i.PublishedUtc);
            e.HasIndex(i => i.IsRead);
            e.Property(i => i.ExternalId).HasMaxLength(MaxExternalIdLength);
            e.Property(i => i.Title).HasMaxLength(MaxTitleLength);
            e.Property(i => i.Url).HasMaxLength(MaxUrlLength);
            e.Property(i => i.Author).HasMaxLength(200);
            e.Property(i => i.SummaryText).HasMaxLength(MaxSummaryLength);
            e.Property(i => i.DetectedProductsCsv).HasMaxLength(500);
            e.Property(i => i.DetectedVersionsCsv).HasMaxLength(200);
            e.Property(i => i.TagsCsv).HasMaxLength(1000);
            e.Property(i => i.ContentHash).HasMaxLength(64);
            e.Property(i => i.PublishedUtc).HasConversion(NullableUnixMs);
            e.Property(i => i.FetchedUtc).HasConversion(UnixMs);
        });

        modelBuilder.Entity<AutodeskSnippet>(e =>
        {
            e.ToTable("autodesk_snippets");
            e.HasKey(s => s.Id);
            e.Property(s => s.Title).HasMaxLength(200);
            e.Property(s => s.Language).HasMaxLength(16);
            e.Property(s => s.Code).HasMaxLength(MaxCodeLength);
            e.Property(s => s.ProductsCsv).HasMaxLength(500);
            e.Property(s => s.VersionsCsv).HasMaxLength(200);
            e.Property(s => s.Notes).HasMaxLength(4000);
            e.Property(s => s.CreatedUtc).HasConversion(UnixMs);
            e.Property(s => s.UpdatedUtc).HasConversion(UnixMs);
            e.HasOne(s => s.PulseItem).WithMany().HasForeignKey(s => s.PulseItemId).OnDelete(DeleteBehavior.SetNull);
        });
    }
}
