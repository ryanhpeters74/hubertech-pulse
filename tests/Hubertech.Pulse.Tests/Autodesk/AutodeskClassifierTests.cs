using Hubertech.Pulse.Api.Modules.Autodesk;

namespace Hubertech.Pulse.Tests.Autodesk;

public class AutodeskClassifierTests
{
    private static AutodeskClassifier CreateClassifier()
    {
        var options = new AutodeskPulseOptions();
        options.ApplyDefaults();
        return new AutodeskClassifier(options);
    }

    private readonly AutodeskClassifier _classifier = CreateClassifier();

    [Theory]
    [InlineData("Speed up FilteredElementCollector queries", "", "Revit")]
    [InlineData("revitapi tips", "", "Revit")]
    [InlineData("Jigs with ObjectARX", "Using AcDb.Line and CommandMethod", "AutoCAD")]
    [InlineData("TinSurface volume reports", "", "Civil 3D")]
    [InlineData("Civil3D pressure networks", "", "Civil 3D")]
    [InlineData("Model Derivative API changes", "", "APS")]
    [InlineData("Autodesk Platform Services webhooks", "", "APS")]
    [InlineData("Navisworks clash detective", "", "General")]
    public void Detects_each_product_from_title_and_summary(string title, string summary, string expected)
    {
        var result = _classifier.Classify(title, summary);
        Assert.Contains(expected, result.Products);
    }

    [Fact]
    public void Falls_back_to_general_when_nothing_matches()
    {
        Assert.Equal(["General"], _classifier.Classify("Weekly roundup", "Nothing product specific here").Products);
    }

    [Fact]
    public void Inherits_source_default_products_when_the_post_omits_them()
    {
        var result = _classifier.Classify("Tips for pipe sizing", "Short post", defaultProductsCsv: "civil 3d");

        Assert.Equal(["Civil 3D"], result.Products);
    }

    [Fact]
    public void Unions_detected_and_default_products_in_display_order()
    {
        var result = _classifier.Classify("FilteredElementCollector deep dive", "", defaultProductsCsv: "APS,AutoCAD");

        Assert.Equal(["Revit", "AutoCAD", "APS"], result.Products);
    }

    [Fact]
    public void Cross_tags_posts_that_mention_several_products()
    {
        var result = _classifier.Classify(
            "Civil 3D and AutoCAD 2026 interop",
            "Read BlockTableRecord entries from a CivilDocument before building a Corridor.");

        Assert.Equal(["AutoCAD", "Civil 3D"], result.Products);
        Assert.Equal(["2026"], result.Versions);
    }

    [Theory]
    [InlineData("Apps for everyone", "")]
    [InlineData("Mind the gaps", "")]
    [InlineData("AcDbLine is not a word match", "")]
    public void Matches_whole_words_only(string title, string summary)
    {
        Assert.Equal(["General"], _classifier.Classify(title, summary).Products);
    }

    [Theory]
    [InlineData("What's new in Revit 2024 and 2025.1", new[] { "2024", "2025" })]
    [InlineData("Posted 2023-05-01: Revit 2027 preview", new[] { "2027" })]
    [InlineData("R2026 SDK and v2023 samples", new[] { "2023", "2026" })]
    [InlineData("Release 20250 or 12023 are not versions", new string[0])]
    [InlineData("No version here", new string[0])]
    public void Extracts_configured_release_versions(string title, string[] expected)
    {
        Assert.Equal(expected, _classifier.Classify(title, "").Versions);
    }

    [Fact]
    public void Extracts_topic_keywords_and_appends_source_default_tags()
    {
        var result = _classifier.Classify(
            "Transaction.Commit inside an ExternalEvent",
            "A WPF AddIn that registers an IUpdater; Transactions are batched.",
            defaultTagsCsv: "Tips, Video");

        Assert.Equal(["Transaction", "ExternalEvent", "IUpdater", "WPF", "AddIn", "Tips", "Video"], result.Tags);
    }

    [Fact]
    public void Topic_matching_is_case_insensitive_but_requires_whole_words()
    {
        var result = _classifier.Classify("designautomation and directshape", "Transactions only");

        Assert.Contains("DesignAutomation", result.Tags);
        Assert.Contains("DirectShape", result.Tags);
        Assert.DoesNotContain("Transaction", result.Tags);
    }
}
