using System.Globalization;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

/// <summary>Small persistent markers in <c>app_settings</c> (discovery clock, API backoff, tombstones).</summary>
public static class AutodeskSettings
{
    public const string LastDiscoveryUtc = "autodesk.discovery.last-run-utc";
    public const string StackExchangeBackoffUntil = "autodesk.stackexchange.backoff-until";
    public const string GitHubBackoffUntil = "autodesk.github.backoff-until";
    public const string GitHubNextQueryIndex = "autodesk.github.next-query-index";
    public const string BlogrollScannedUntil = "autodesk.blogroll.scanned-until";

    /// <summary>A built-in starter source that was already added once (so deleting it sticks).</summary>
    public static string BuiltInSeeded(string feedUrl) => $"autodesk.builtin-seeded:{feedUrl}";

    /// <summary>A source the user deleted: discovery must never add it back.</summary>
    public static string Removed(string feedUrl) => $"autodesk.removed:{feedUrl}";

    public static async Task<string?> GetAsync(PulseDbContext db, string key, CancellationToken ct) =>
        (await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, ct))?.Value;

    public static async Task SetAsync(PulseDbContext db, string key, string value, DateTimeOffset now, CancellationToken ct)
    {
        var existing = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (existing is null)
        {
            db.AppSettings.Add(new AppSetting { Key = key, Value = value, UpdatedUtc = now });
        }
        else
        {
            existing.Value = value;
            existing.UpdatedUtc = now;
        }
        await db.SaveChangesAsync(ct);
    }

    public static async Task<DateTimeOffset?> GetTimeAsync(PulseDbContext db, string key, CancellationToken ct) =>
        await GetAsync(db, key, ct) is { } raw
        && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
            ? value
            : null;

    public static Task SetTimeAsync(PulseDbContext db, string key, DateTimeOffset value, DateTimeOffset now, CancellationToken ct) =>
        SetAsync(db, key, value.ToString("O", CultureInfo.InvariantCulture), now, ct);
}

public sealed record StarterSource(string Name, string FeedUrl, AutodeskOriginChannel Channel, string DefaultProductsCsv);

/// <summary>Built-in starter sources, added once each on startup when <c>AutodeskPulse:SeedBuiltInSources</c> is on.</summary>
public static class AutodeskStarterSources
{
    public static readonly IReadOnlyList<StarterSource> All =
    [
        new("Revit Official Blog", "https://blogs.autodesk.com/revit/feed/", AutodeskOriginChannel.RssAtom, "Revit"),
        new("AEC Tech Drop (Revit)", "https://www.autodesk.com/blogs/aec/tag/autodesk-revit/feed/", AutodeskOriginChannel.RssAtom, "Revit"),
        new("AutoCAD Blog", "https://www.autodesk.com/blogs/autocad/feed/?redirected=1", AutodeskOriginChannel.RssAtom, "AutoCAD"),
        new("AEC Tech Drop (Civil 3D 2026.2)", "https://www.autodesk.com/blogs/aec/tag/whats-new-civil-3d-2026-2/feed/", AutodeskOriginChannel.RssAtom, "Civil 3D"),
        new("pyRevit Releases", "https://github.com/pyrevitlabs/pyRevit/releases.atom", AutodeskOriginChannel.GitHubReleasesAtom, "Revit"),
        new("Autodesk revit-ifc Releases", "https://github.com/Autodesk/revit-ifc/releases.atom", AutodeskOriginChannel.GitHubReleasesAtom, "Revit,General"),
        new("Dynamo Releases", "https://github.com/DynamoDS/Dynamo/releases.atom", AutodeskOriginChannel.GitHubReleasesAtom, "Revit,Civil 3D,General"),
        new("Nice3point RevitTemplates Releases", "https://github.com/Nice3point/RevitTemplates/releases.atom", AutodeskOriginChannel.GitHubReleasesAtom, "Revit"),
    ];
}

/// <summary>Waits between rate-limited API calls. Replaceable in tests so throttling is checked without sleeping.</summary>
public class DiscoveryThrottle(TimeProvider timeProvider)
{
    public virtual Task DelayAsync(TimeSpan delay, CancellationToken ct) =>
        delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, timeProvider, ct);
}

public static class AutodeskSourceRegistry
{
    /// <summary>Normalizes and syntax-checks a URL; null when it is not a safe absolute http(s) URL.</summary>
    public static string? Normalize(string url) =>
        SafeUrlValidator.ValidateSyntax(url) is { IsAllowed: true, Uri: { } uri } ? uri.AbsoluteUri : null;

    /// <summary>The channel a URL belongs to (a GitHub <c>releases.atom</c> feed counts as GitHub Releases).</summary>
    public static AutodeskOriginChannel ChannelFor(string kind, string feedUrl) =>
        kind == FeedSourceKinds.StackExchange ? AutodeskOriginChannel.StackExchangeApi
        : kind == FeedSourceKinds.GitHubReleases || IsGitHubReleasesAtom(feedUrl) ? AutodeskOriginChannel.GitHubReleasesAtom
        : AutodeskOriginChannel.RssAtom;

    public static bool IsGitHubReleasesAtom(string feedUrl) =>
        Uri.TryCreate(feedUrl, UriKind.Absolute, out var uri)
        && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.EndsWith("/releases.atom", StringComparison.OrdinalIgnoreCase);

    /// <summary>For GitHub feeds the repository page, otherwise the origin.</summary>
    public static string SiteRootFor(string feedUrl)
    {
        var uri = new Uri(feedUrl);
        if (IsGitHubReleasesAtom(feedUrl))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/');
            if (segments.Length >= 2) return $"https://github.com/{segments[0]}/{segments[1]}";
        }
        return uri.GetLeftPart(UriPartial.Authority) + "/";
    }

    /// <summary>True when a source with this URL exists, or the user deleted one (tombstone).</summary>
    public static async Task<bool> IsKnownAsync(PulseDbContext db, string feedUrl, CancellationToken ct) =>
        await db.AutodeskFeedSources.AnyAsync(s => s.FeedUrl == feedUrl, ct)
        || await AutodeskSettings.GetAsync(db, AutodeskSettings.Removed(feedUrl), ct) is not null;

    /// <summary>Adds an automatically discovered source as a <see cref="SourceLifecycleState.Candidate"/>. Null if known.</summary>
    public static async Task<AutodeskFeedSource?> AddCandidateAsync(
        PulseDbContext db, string name, string feedUrl, DiscoveryChannel via, AutodeskOriginChannel channel,
        string? siteRootUrl, string defaultProductsCsv, DateTimeOffset now, CancellationToken ct)
    {
        if (Normalize(feedUrl) is not { } url || await IsKnownAsync(db, url, ct))
        {
            return null;
        }

        var source = new AutodeskFeedSource
        {
            Id = Guid.CreateVersion7(),
            Name = name.Length <= 200 ? name : name[..200],
            FeedUrl = url,
            Kind = FeedSourceKinds.RssAtom,
            DefaultProductsCsv = defaultProductsCsv,
            State = SourceLifecycleState.Candidate,
            StateChangedUtc = now,
            DiscoveredVia = via,
            OriginChannel = channel,
            SiteRootUrl = siteRootUrl,
        };
        db.AutodeskFeedSources.Add(source);
        await db.SaveChangesAsync(ct);
        return source;
    }
}

/// <summary>
/// Topicality and freshness of a feed, 0–1: 80 % the share of recent items that name an Autodesk product or topic
/// keyword, 20 % recency (1 when the newest item is under 30 days old, falling to 0 at the dormancy threshold).
/// </summary>
public static class AutodeskQuality
{
    public const int RecentItems = 20;

    public static int KeywordItemCount(IEnumerable<ParsedFeedEntry> entries, AutodeskClassifier classifier) =>
        entries.Count(e => classifier.MentionsKeywords(e.Title, e.SummaryText));

    public static double? Score(IReadOnlyList<ParsedFeedEntry> entries, AutodeskClassifier classifier, DateTimeOffset now, TimeSpan dormancy)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        var recent = entries.OrderByDescending(e => e.PublishedUtc ?? DateTimeOffset.MinValue).Take(RecentItems).ToList();
        var ratio = (double)KeywordItemCount(recent, classifier) / recent.Count;

        var newest = recent.Max(e => e.PublishedUtc);
        var recency = newest is not { } n ? 0.5
            : now - n <= TimeSpan.FromDays(30) ? 1.0
            : Math.Clamp(1 - (now - n - TimeSpan.FromDays(30)) / (dormancy > TimeSpan.FromDays(31) ? dormancy - TimeSpan.FromDays(30) : TimeSpan.FromDays(1)), 0, 1);

        return Math.Round(0.8 * ratio + 0.2 * recency, 3);
    }
}
