using System.Text.Json;
using Hubertech.Pulse.Api.Modules.Recipes;

namespace Hubertech.Pulse.Tests.Recipes;

public class RecipeRankerTests
{
    private static readonly string[] Ingredients = ["2 eggs", "1 cup flour", "1 cup milk", "1 pinch salt", "1 tbsp butter"];

    [Fact]
    public void Clean_obscure_page_outranks_a_bloated_tracker_heavy_page()
    {
        var clean = RecipeExtractor.Extract(RecipeTestHost.CleanRecipe("Crepes", Ingredients), new Uri("https://tiny-blog.example.com/crepes"));
        var bloated = RecipeExtractor.Extract(RecipeTestHost.BloatedRecipe("Crepes", Ingredients), new Uri("https://mega-recipes.example.com/crepes"));
        var weights = new RankingWeights();

        var cleanScore = RecipeRanker.Score(Input(clean, otherOnDomain: 0), weights);
        var bloatedScore = RecipeRanker.Score(Input(bloated, otherOnDomain: 40), weights);

        Assert.True(cleanScore.Score > bloatedScore.Score + 40, $"clean {cleanScore.Score} vs bloated {bloatedScore.Score}");
        Assert.InRange(cleanScore.Score, 0, 100);
        Assert.InRange(bloatedScore.Score, 0, 100);
        Assert.True(bloated.Metrics.TrackerHeuristicHits >= 7);
        Assert.True(bloated.Metrics.PreambleWordCount > 500);
        Assert.Equal(0, clean.Metrics.TrackerHeuristicHits);

        // Every component is recorded, rewards positive and penalties negative.
        Assert.Equal(["completeness", "structuredData", "textRatio", "obscurity", "scripts", "trackers", "externalLinks", "preamble"],
            bloatedScore.Components.Select(c => c.Key));
        Assert.All(bloatedScore.Components.Skip(4), c => Assert.True(c.Points <= 0));
        Assert.Equal(-25, bloatedScore.Components.Single(c => c.Key == "trackers").Points);
    }

    [Fact]
    public void Obscurity_follows_one_over_log2_of_domain_count_plus_two()
    {
        var weights = new RankingWeights();
        double Obscurity(int others) => RecipeRanker.Score(new RankingInput(5, 3, true, 0.3, 0, 0, 0, 0, others), weights)
            .Components.Single(c => c.Key == "obscurity").Points;

        Assert.Equal(35, Obscurity(0));
        Assert.Equal(Math.Round(35 / Math.Log2(3), 1), Obscurity(1));
        Assert.Equal(Math.Round(35 / Math.Log2(10), 1), Obscurity(8));
    }

    [Fact]
    public void Weights_are_configurable_and_scores_are_clamped()
    {
        var input = new RankingInput(5, 3, true, 0.3, 0, 0, 0, 0, 0);
        Assert.Equal(100, RecipeRanker.Score(input, new RankingWeights()).Score);
        Assert.Equal(100, RecipeRanker.Score(input, new RankingWeights { Obscurity = 200 }).Score);

        var heavy = new RankingInput(0, 0, false, 0, 500, 50, 500, 5000, 1000);
        Assert.Equal(0, RecipeRanker.Score(heavy, new RankingWeights()).Score);
    }

    [Fact]
    public void Apply_writes_score_and_a_parseable_breakdown()
    {
        var document = new RecipeDocument
        {
            CanonicalUrl = "https://a.example.com/x", SourceDomain = "a.example.com", Title = "X",
            IngredientsJson = RecipeJson.Serialize(Ingredients), InstructionsJson = RecipeJson.Serialize(["Mix.", "Cook."]),
            HasStructuredJsonLd = true, TextToHtmlRatio = 0.2,
        };

        RecipeRanker.Apply(document, 0, new RankingWeights());

        var breakdown = JsonSerializer.Deserialize<ScoreBreakdown>(document.ScoreBreakdownJson, RecipeRanker.JsonOptions)!;
        Assert.Equal(document.AntiSeoScore, breakdown.Score);
        Assert.Equal(8, breakdown.Components.Count);
        Assert.Contains("5 ingredients, 2 steps", document.ScoreBreakdownJson);
    }

    private static RankingInput Input(RecipeExtraction e, int otherOnDomain) => new(
        e.Recipe!.Ingredients.Count, e.Recipe.Instructions.Count, e.Recipe.HasStructuredJsonLd, e.Metrics.TextToHtmlRatio,
        e.Metrics.ScriptTagCount, e.Metrics.TrackerHeuristicHits, e.Metrics.ExternalLinkCount, e.Metrics.PreambleWordCount, otherOnDomain);
}
