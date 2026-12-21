using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hubertech.Pulse.Api.Modules.Recipes;

/// <summary>One line of the transparent score breakdown. Rewards are positive points, penalties negative.</summary>
public sealed record ScoreComponent(string Key, string Label, double Points, double MaxPoints, string Detail);

public sealed record ScoreBreakdown(double Score, IReadOnlyList<ScoreComponent> Components);

/// <summary>Everything the ranker needs, so stored rows can be re-scored without refetching pages.</summary>
public sealed record RankingInput(
    int IngredientCount,
    int InstructionCount,
    bool HasStructuredJsonLd,
    double TextToHtmlRatio,
    int ScriptTagCount,
    int TrackerHeuristicHits,
    int ExternalLinkCount,
    int PreambleWordCount,
    int OtherRecipesOnDomain);

/// <summary>
/// Deterministic 0–100 "anti-SEO" score. Rewards complete structured recipes, text-heavy pages and obscure
/// domains (<c>1 / log2(n + 2)</c>, where n is the number of other stored recipes from the same domain); penalizes
/// script weight, ad/analytics trackers, link farms and long preambles. Every component is recorded.
/// </summary>
public static class RecipeRanker
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
    };

    public static ScoreBreakdown Score(RankingInput input, RankingWeights w)
    {
        var components = new List<ScoreComponent>();

        var ingredientShare = Fraction(input.IngredientCount, w.FullIngredientCount);
        var instructionShare = Fraction(input.InstructionCount, w.FullInstructionCount);
        components.Add(new("completeness", "Structured completeness",
            Round(w.Completeness * (ingredientShare + instructionShare) / 2), w.Completeness,
            $"{input.IngredientCount} ingredients, {input.InstructionCount} steps"));

        components.Add(new("structuredData", "Schema.org recipe data",
            input.HasStructuredJsonLd ? Round(w.StructuredData) : 0, w.StructuredData,
            input.HasStructuredJsonLd ? "JSON-LD recipe found" : "No JSON-LD; recovered from headings"));

        components.Add(new("textRatio", "Text-to-HTML ratio",
            Round(w.TextRatio * Fraction(input.TextToHtmlRatio, w.FullTextToHtmlRatio)), w.TextRatio,
            $"{input.TextToHtmlRatio.ToString("P1", CultureInfo.InvariantCulture)} of the page is readable text"));

        var obscurity = 1.0 / Math.Log2(Math.Max(0, input.OtherRecipesOnDomain) + 2);
        components.Add(new("obscurity", "Domain obscurity",
            Round(w.Obscurity * obscurity), w.Obscurity,
            input.OtherRecipesOnDomain == 0
                ? "The only stored recipe from this site"
                : $"{input.OtherRecipesOnDomain} other stored recipes from this site"));

        components.Add(new("scripts", "Script weight",
            -Round(w.ScriptPenalty * Excess(input.ScriptTagCount, w.ScriptAllowance, w.ScriptsForFullPenalty)), w.ScriptPenalty,
            $"{input.ScriptTagCount} script tags ({w.ScriptAllowance} allowed free)"));

        components.Add(new("trackers", "Ads and trackers",
            -Round(w.TrackerPenalty * Fraction(input.TrackerHeuristicHits, w.TrackersForFullPenalty)), w.TrackerPenalty,
            input.TrackerHeuristicHits == 0 ? "No known ad or analytics scripts" : $"{input.TrackerHeuristicHits} known ad/analytics references"));

        components.Add(new("externalLinks", "Outbound links",
            -Round(w.ExternalLinkPenalty * Excess(input.ExternalLinkCount, w.ExternalLinkAllowance, w.ExternalLinksForFullPenalty)), w.ExternalLinkPenalty,
            $"{input.ExternalLinkCount} links to other sites ({w.ExternalLinkAllowance} allowed free)"));

        components.Add(new("preamble", "Preamble before the recipe",
            -Round(w.PreamblePenalty * Excess(input.PreambleWordCount, w.PreambleAllowanceWords, w.PreambleWordsForFullPenalty)), w.PreamblePenalty,
            $"{input.PreambleWordCount} words before the ingredients ({w.PreambleAllowanceWords} allowed free)"));

        var score = Round(Math.Clamp(components.Sum(c => c.Points), 0, 100));
        return new ScoreBreakdown(score, components);
    }

    public static (double Score, string BreakdownJson) Apply(RecipeDocument document, int otherRecipesOnDomain, RankingWeights weights)
    {
        var breakdown = Score(InputFor(document, otherRecipesOnDomain), weights);
        document.AntiSeoScore = breakdown.Score;
        document.ScoreBreakdownJson = JsonSerializer.Serialize(breakdown, JsonOptions);
        return (breakdown.Score, document.ScoreBreakdownJson);
    }

    public static RankingInput InputFor(RecipeDocument d, int otherRecipesOnDomain) => new(
        RecipeJson.Count(d.IngredientsJson), RecipeJson.Count(d.InstructionsJson), d.HasStructuredJsonLd,
        d.TextToHtmlRatio, d.ScriptTagCount, d.TrackerHeuristicHits, d.ExternalLinkCount, d.PreambleWordCount,
        otherRecipesOnDomain);

    private static double Fraction(double value, double full) => full <= 0 ? 1 : Math.Clamp(value / full, 0, 1);

    private static double Excess(double value, double allowance, double full) =>
        full <= allowance ? (value > allowance ? 1 : 0) : Math.Clamp((value - allowance) / (full - allowance), 0, 1);

    private static double Round(double value) => Math.Round(value, 1, MidpointRounding.AwayFromZero);
}

public static class RecipeJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Stored as relaxed JSON so non-ASCII text (½, é) stays literal and ingredient substring filters can match it.
    /// The values are only ever rendered as text by the SPA.
    /// </summary>
    public static string Serialize(IReadOnlyList<string> values) => JsonSerializer.Serialize(values, Options);

    public static IReadOnlyList<string> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static int Count(string? json) => Deserialize(json).Count;
}
