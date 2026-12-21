using System.Security.Cryptography;
using System.Text;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

public sealed record UpsertCounts(int Inserted, int Updated, int Skipped);

/// <summary>
/// Idempotent upsert keyed by (FeedSourceId, ExternalId). Must run inside the caller's transaction so
/// item rows, FTS rows and the source's bookkeeping commit (or roll back) together.
/// Read/bookmark state is never touched by ingestion.
/// </summary>
public sealed class AutodeskIngestionService(PulseDbContext db, AutodeskClassifier classifier, TimeProvider timeProvider)
{
    public async Task<UpsertCounts> UpsertAsync(AutodeskFeedSource source, IReadOnlyList<ParsedFeedEntry> entries, CancellationToken ct)
    {
        var unique = entries
            .GroupBy(e => e.ExternalId, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        var externalIds = unique.Select(e => e.ExternalId).ToList();

        var existing = await db.AutodeskItems
            .Where(i => i.FeedSourceId == source.Id && externalIds.Contains(i.ExternalId))
            .ToDictionaryAsync(i => i.ExternalId, StringComparer.Ordinal, ct);

        var now = timeProvider.GetUtcNow();
        var changed = new List<AutodeskPulseItem>();
        int inserted = 0, updated = 0, skipped = 0;

        foreach (var entry in unique)
        {
            var classification = classifier.Classify(entry.Title, entry.SummaryText, source.DefaultProductsCsv, source.DefaultTagsCsv);
            var hash = ContentHash(entry);

            if (existing.TryGetValue(entry.ExternalId, out var item))
            {
                if (item.ContentHash == hash
                    && item.DetectedProductsCsv == classification.ProductsCsv
                    && item.DetectedVersionsCsv == classification.VersionsCsv
                    && item.TagsCsv == classification.TagsCsv)
                {
                    skipped++;
                    continue;
                }

                Apply(item, entry, classification, hash);
                updated++;
            }
            else
            {
                item = new AutodeskPulseItem
                {
                    Id = Guid.CreateVersion7(),
                    FeedSourceId = source.Id,
                    ExternalId = entry.ExternalId,
                    Title = entry.Title,
                    Url = entry.Url,
                    ContentHash = hash,
                    FetchedUtc = now,
                };
                Apply(item, entry, classification, hash);
                db.AutodeskItems.Add(item);
                inserted++;
            }
            changed.Add(item);
        }

        await db.SaveChangesAsync(ct);
        foreach (var item in changed)
        {
            await AutodeskFts.UpsertAsync(db, item, ct);
        }

        source.ItemCount = await db.AutodeskItems.CountAsync(i => i.FeedSourceId == source.Id, ct);
        return new UpsertCounts(inserted, updated, skipped);
    }

    /// <summary>Re-runs classification for a source's stored items (after its default products/tags change).</summary>
    public async Task<int> ReclassifySourceAsync(AutodeskFeedSource source, CancellationToken ct)
    {
        var items = await db.AutodeskItems.Where(i => i.FeedSourceId == source.Id).ToListAsync(ct);
        var changed = new List<AutodeskPulseItem>();
        foreach (var item in items)
        {
            var c = classifier.Classify(item.Title, item.SummaryText, source.DefaultProductsCsv, source.DefaultTagsCsv);
            if (item.DetectedProductsCsv != c.ProductsCsv || item.DetectedVersionsCsv != c.VersionsCsv || item.TagsCsv != c.TagsCsv)
            {
                item.DetectedProductsCsv = c.ProductsCsv;
                item.DetectedVersionsCsv = c.VersionsCsv;
                item.TagsCsv = c.TagsCsv;
                changed.Add(item);
            }
        }

        await db.SaveChangesAsync(ct);
        foreach (var item in changed)
        {
            await AutodeskFts.UpsertAsync(db, item, ct);
        }
        return changed.Count;
    }

    private static void Apply(AutodeskPulseItem item, ParsedFeedEntry entry, Classification classification, string hash)
    {
        item.Title = entry.Title;
        item.Url = entry.Url;
        item.Author = entry.Author;
        item.PublishedUtc = entry.PublishedUtc;
        item.SummaryText = entry.SummaryText;
        item.DetectedProductsCsv = classification.ProductsCsv;
        item.DetectedVersionsCsv = classification.VersionsCsv;
        item.TagsCsv = classification.TagsCsv;
        item.ContentHash = hash;
        item.ScoreOrVotes = entry.Qa?.Score;
        item.AnswerCount = entry.Qa?.AnswerCount;
        item.IsAnswered = entry.Qa?.IsAnswered;
    }

    /// <summary>Q&amp;A counters are part of the hash (votes change), but only when present, so RSS hashes are unchanged.</summary>
    public static string ContentHash(ParsedFeedEntry entry) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f',
            entry.Title, entry.Url, entry.Author ?? string.Empty,
            entry.PublishedUtc?.ToUnixTimeMilliseconds().ToString() ?? string.Empty, entry.SummaryText)
            + (entry.Qa is { } qa ? $"\u001f{qa.Score}\u001f{qa.AnswerCount}\u001f{qa.IsAnswered}" : string.Empty))));
}
