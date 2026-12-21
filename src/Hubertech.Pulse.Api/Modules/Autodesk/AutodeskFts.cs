using System.Text;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

/// <summary>
/// Keeps the <c>autodesk_pulse_items_fts</c> FTS5 table in step with items (explicitly, inside the same
/// transaction as the item writes) and turns free text into a MATCH expression that cannot fail to parse.
/// </summary>
public static class AutodeskFts
{
    public const int MaxQueryTerms = 12;
    public const int MaxQueryLength = 200;

    /// <summary>EF Core stores Guid keys in SQLite as uppercase TEXT; the FTS row key uses the same form.</summary>
    public static string Key(Guid id) => id.ToString("D").ToUpperInvariant();

    /// <summary>
    /// Every whitespace-separated term becomes a quoted FTS5 string with a prefix wildcard, so operators,
    /// column filters and punctuation (<c>C#</c>, <c>Transaction.Commit</c>, <c>-</c>, <c>*</c>, <c>:</c>, <c>^</c>)
    /// are taken literally. Embedded double quotes are removed. Terms are ANDed. Returns null when nothing
    /// searchable remains.
    /// </summary>
    public static string? BuildMatchQuery(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var text = input.Length > MaxQueryLength ? input[..MaxQueryLength] : input;
        var terms = text
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Replace("\"", string.Empty, StringComparison.Ordinal))
            .Where(t => t.Any(char.IsLetterOrDigit))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxQueryTerms)
            .ToList();

        if (terms.Count == 0)
        {
            return null;
        }

        var builder = new StringBuilder();
        foreach (var term in terms)
        {
            if (builder.Length > 0) builder.Append(' ');
            builder.Append('"').Append(term).Append("\"*");
        }
        return builder.ToString();
    }

    /// <summary>Ids of items matching the query, as a composable subquery (parameterized MATCH).</summary>
    public static IQueryable<Guid> MatchingItemIds(PulseDbContext db, string matchQuery) =>
        db.Database.SqlQuery<Guid>(
            $"SELECT item_id AS \"Value\" FROM autodesk_pulse_items_fts WHERE autodesk_pulse_items_fts MATCH {matchQuery}");

    public static async Task UpsertAsync(PulseDbContext db, AutodeskPulseItem item, CancellationToken ct)
    {
        var key = Key(item.Id);
        await db.Database.ExecuteSqlAsync($"DELETE FROM autodesk_pulse_items_fts WHERE item_id = {key}", ct);
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO autodesk_pulse_items_fts (item_id, title, summary_text, products, tags, author)
            VALUES ({key}, {item.Title}, {item.SummaryText}, {item.DetectedProductsCsv}, {item.TagsCsv}, {item.Author ?? string.Empty})
            """, ct);
    }

    public static Task DeleteForSourceAsync(PulseDbContext db, Guid sourceId, CancellationToken ct)
    {
        var key = Key(sourceId);
        return db.Database.ExecuteSqlAsync(
            $"DELETE FROM autodesk_pulse_items_fts WHERE item_id IN (SELECT Id FROM autodesk_pulse_items WHERE FeedSourceId = {key})", ct);
    }
}
