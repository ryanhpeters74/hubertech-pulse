using System.Linq.Expressions;
using System.Reflection;
using Hubertech.Pulse.Api.Persistence;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

/// <summary>The UI's Channel filter values (<c>?channel=</c>).</summary>
public static class AutodeskChannels
{
    public const string Blogs = "blogs";
    public const string StackOverflow = "stackoverflow";
    public const string GitHub = "github";

    public static readonly IReadOnlyList<string> All = [Blogs, StackOverflow, GitHub];

    public static string For(AutodeskOriginChannel channel) => channel switch
    {
        AutodeskOriginChannel.StackExchangeApi => StackOverflow,
        AutodeskOriginChannel.GitHubReleasesAtom => GitHub,
        _ => Blogs,
    };

    public static AutodeskOriginChannel? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Blogs => AutodeskOriginChannel.RssAtom,
        StackOverflow => AutodeskOriginChannel.StackExchangeApi,
        GitHub => AutodeskOriginChannel.GitHubReleasesAtom,
        _ => null,
    };
}

public static class AutodeskSort
{
    public const string Newest = "newest";
    public const string Oldest = "oldest";
    public const string Source = "source";

    public static readonly IReadOnlyList<string> All = [Newest, Oldest, Source];
}

/// <summary>
/// Normalized item filter. Product, version and tag lists are OR-ed within a facet and AND-ed across
/// facets; the free-text query goes through FTS5.
/// </summary>
public sealed record AutodeskItemFilter
{
    public string? Query { get; init; }
    public IReadOnlyList<string> Products { get; init; } = [];
    public IReadOnlyList<string> Versions { get; init; } = [];
    public IReadOnlyList<string> Tags { get; init; } = [];
    public Guid? SourceId { get; init; }
    public bool UnreadOnly { get; init; }
    public bool BookmarkedOnly { get; init; }
    public DateTimeOffset? SinceUtc { get; init; }

    /// <summary>Only items whose source belongs to this channel (null = all).</summary>
    public AutodeskOriginChannel? Channel { get; init; }

    /// <summary>Builds a filter from raw query-string values, mapping known names to their configured spelling.</summary>
    public static AutodeskItemFilter Create(
        AutodeskPulseOptions options, string? q, string? product, string? version, string? tag,
        Guid? sourceId, bool? unreadOnly, bool? bookmarkedOnly, DateTimeOffset? sinceUtc) => new()
    {
        Query = q,
        Products = Csv.Split(product).Select(p => options.CanonicalProduct(p) ?? p).ToList(),
        Versions = Csv.Split(version).Select(v => options.CanonicalVersion(v) ?? v).ToList(),
        Tags = Csv.Split(tag)
            .Select(t => options.TopicKeywords.FirstOrDefault(k => k.Equals(t, StringComparison.OrdinalIgnoreCase)) ?? t)
            .ToList(),
        SourceId = sourceId,
        UnreadOnly = unreadOnly ?? false,
        BookmarkedOnly = bookmarkedOnly ?? false,
        SinceUtc = sinceUtc,
    };

    public IQueryable<AutodeskPulseItem> Apply(PulseDbContext db, IQueryable<AutodeskPulseItem> items)
    {
        if (AutodeskFts.BuildMatchQuery(Query) is { } match)
        {
            var ids = AutodeskFts.MatchingItemIds(db, match);
            items = items.Where(i => ids.Contains(i.Id));
        }
        if (Products.Count > 0) items = items.Where(CsvContainsAny<AutodeskPulseItem>(i => i.DetectedProductsCsv, Products));
        if (Versions.Count > 0) items = items.Where(CsvContainsAny<AutodeskPulseItem>(i => i.DetectedVersionsCsv, Versions));
        if (Tags.Count > 0) items = items.Where(CsvContainsAny<AutodeskPulseItem>(i => i.TagsCsv, Tags));
        if (SourceId is { } sourceId) items = items.Where(i => i.FeedSourceId == sourceId);
        if (UnreadOnly) items = items.Where(i => !i.IsRead);
        if (BookmarkedOnly) items = items.Where(i => i.IsBookmarked);
        if (SinceUtc is { } since) items = items.Where(i => (i.PublishedUtc ?? i.FetchedUtc) >= since);
        if (Channel is { } channel) items = items.Where(i => i.FeedSource!.OriginChannel == channel);
        return items;
    }

    public static IQueryable<AutodeskPulseItem> Sort(IQueryable<AutodeskPulseItem> items, string sort) => sort switch
    {
        AutodeskSort.Oldest => items.OrderBy(i => i.PublishedUtc ?? i.FetchedUtc).ThenBy(i => i.Id),
        AutodeskSort.Source => items.OrderBy(i => i.FeedSource!.Name)
            .ThenByDescending(i => i.PublishedUtc ?? i.FetchedUtc).ThenBy(i => i.Id),
        _ => items.OrderByDescending(i => i.PublishedUtc ?? i.FetchedUtc).ThenBy(i => i.Id),
    };

    private sealed record Token(string Value);

    private static readonly MethodInfo Concat3 = typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string), typeof(string)])!;
    private static readonly MethodInfo StringContains = typeof(string).GetMethod(nameof(string.Contains), [typeof(string)])!;

    /// <summary>
    /// <c>("," + csv + ",").Contains(",value,") || ...</c> with each value as a SQL parameter, so "APS"
    /// never matches inside another value and the filter is an exact element match.
    /// </summary>
    public static Expression<Func<T, bool>> CsvContainsAny<T>(
        Expression<Func<T, string>> csv, IEnumerable<string> values)
    {
        var wrapped = Expression.Call(Concat3, Expression.Constant(","), csv.Body, Expression.Constant(","));
        Expression? body = null;
        foreach (var value in values)
        {
            var token = Expression.Property(Expression.Constant(new Token($",{value},")), nameof(Token.Value));
            var test = Expression.Call(wrapped, StringContains, token);
            body = body is null ? test : Expression.OrElse(body, test);
        }
        return Expression.Lambda<Func<T, bool>>(body ?? Expression.Constant(true), csv.Parameters);
    }
}
