using Hubertech.Pulse.Api.Modules.Recipes;

namespace Hubertech.Pulse.Tests.Recipes;

public class RecipeExtractorTests
{
    private static readonly Uri Page = new("https://quiet-kitchen.example.com/soup/");

    [Fact]
    public void Parses_recipe_inside_a_graph_with_steps_sections_and_durations()
    {
        const string html = """
            <html><head>
            <script type="application/ld+json">{"@context":"https://schema.org","@type":"WebSite","name":"Quiet Kitchen"}</script>
            <script type="application/ld+json">
            {"@context":"https://schema.org","@graph":[
              {"@type":"Organization","name":"Quiet Kitchen"},
              {"@type":["Recipe","NewsArticle"],"name":"Tomato &amp; Bean Soup",
               "author":[{"@type":"Person","name":"Ana Ruiz"},{"@type":"Person","name":"Ben Ode"}],
               "datePublished":"2024-03-01T08:00:00+01:00",
               "prepTime":"PT15M","cookTime":"PT1H5M","totalTime":"P0DT1H20M",
               "recipeYield":["4","4 bowls"],
               "recipeIngredient":["2 cans <b>cannellini</b> beans","1 onion, diced","½ tsp smoked paprika"],
               "recipeInstructions":[
                 {"@type":"HowToSection","name":"Base","itemListElement":[
                   {"@type":"HowToStep","text":"Soften the onion."},
                   {"@type":"HowToStep","name":"Add the paprika."}]},
                 {"@type":"HowToSection","name":"Finish","itemListElement":[
                   {"@type":"HowToStep","text":"Add beans and simmer."}]},
                 "Season to taste."]}
            ]}
            </script></head><body><h1>Soup</h1><h3>Notes</h3><p>Keeps for 3 days.</p></body></html>
            """;

        var result = RecipeExtractor.Extract(html, Page);

        var recipe = Assert.IsType<ExtractedRecipe>(result.Recipe);
        Assert.True(recipe.HasStructuredJsonLd);
        Assert.Equal("Tomato & Bean Soup", recipe.Title);
        Assert.Equal("Ana Ruiz, Ben Ode", recipe.Author);
        Assert.Equal(new DateTimeOffset(2024, 3, 1, 7, 0, 0, TimeSpan.Zero), recipe.PublishedUtc);
        Assert.Equal((15, 65, 80), (recipe.PrepMinutes, recipe.CookMinutes, recipe.TotalMinutes));
        Assert.Equal("4 bowls", recipe.YieldText);
        Assert.Equal(["2 cans cannellini beans", "1 onion, diced", "½ tsp smoked paprika"], recipe.Ingredients);
        Assert.Equal(["Base: Soften the onion.", "Add the paprika.", "Finish: Add beans and simmer.", "Season to taste."], recipe.Instructions);
        Assert.Equal("Keeps for 3 days.", recipe.NotesText);
    }

    [Fact]
    public void Accepts_a_top_level_array_and_html_instruction_strings()
    {
        const string html = """
            <script type="application/ld+json">[{"@type":"BreadcrumbList"},{"@type":"http://schema.org/Recipe","name":"Flatbread",
              "recipeIngredient":"200 g flour","recipeInstructions":"<p>Mix flour and water.</p><p>Rest 10 minutes.</p>\nCook in a dry pan."}]</script>
            """;

        var recipe = RecipeExtractor.Extract(html, Page).Recipe!;

        Assert.Equal(["200 g flour"], recipe.Ingredients);
        Assert.Equal(["Mix flour and water.", "Rest 10 minutes.", "Cook in a dry pan."], recipe.Instructions);
        Assert.Null(recipe.TotalMinutes);
    }

    [Fact]
    public void Total_time_falls_back_to_prep_plus_cook_and_malformed_json_is_skipped()
    {
        const string html = """
            <script type="application/ld+json">{ this is not json </script>
            <script type="application/ld+json">{"@type":"Recipe","name":"Rice","prepTime":"PT5M","cookTime":"PT18M","totalTime":"PT0M",
              "recipeIngredient":["1 cup rice"],"recipeInstructions":[{"@type":"HowToStep","text":"Simmer."}]}</script>
            """;

        Assert.Equal(23, RecipeExtractor.Extract(html, Page).Recipe!.TotalMinutes);
    }

    [Theory]
    [InlineData("PT30M", 30)]
    [InlineData("PT1H", 60)]
    [InlineData("PT1H30M", 90)]
    [InlineData("P0DT2H5M", 125)]
    [InlineData("P1DT2H", 1560)]
    [InlineData("PT90S", 2)]
    [InlineData("PT45S", 1)]
    [InlineData("PT0.5H", 30)]
    [InlineData("pt20m", 20)]
    [InlineData("P1W", 10080)]
    [InlineData("PT0M", 0)]
    [InlineData("", null)]
    [InlineData("30 minutes", null)]
    [InlineData("PT", null)]
    [InlineData("P", null)]
    [InlineData("P1DT", null)]
    [InlineData("P1Y", null)]
    [InlineData("P2M", null)]
    [InlineData("PT-5M", null)]
    public void Parses_iso8601_durations_to_minutes(string value, int? expected) =>
        Assert.Equal(expected, RecipeExtractor.ParseIsoDurationMinutes(value));

    [Fact]
    public void Falls_back_to_headings_when_json_ld_is_missing()
    {
        const string html = """
            <html><head><title>Site | Lentil Salad</title><meta property="og:title" content="Lentil Salad">
            <meta name="author" content="Kim Lee"></head><body>
            <nav><a href="/">Home</a> <a href="/about">About my journey through every lentil</a></nav>
            <h1>Lentil Salad</h1>
            <p>This salad got me through a long winter of soup fatigue.</p>
            <div class="section"><h2>Ingredients</h2></div>
            <ul><li>1 cup lentils</li><li>Dressing<ul><li>2 tbsp olive oil</li><li>1 lemon</li></ul></li></ul>
            <h2>Method</h2>
            <p>Cook the lentils until tender.</p>
            <p>Toss with the dressing.</p>
            <h2>More recipes</h2><ul><li>Not an instruction</li></ul>
            </body></html>
            """;

        var result = RecipeExtractor.Extract(html, Page);

        var recipe = Assert.IsType<ExtractedRecipe>(result.Recipe);
        Assert.False(recipe.HasStructuredJsonLd);
        Assert.Equal("Lentil Salad", recipe.Title);
        Assert.Equal("Kim Lee", recipe.Author);
        Assert.Equal(["1 cup lentils", "2 tbsp olive oil", "1 lemon"], recipe.Ingredients);
        Assert.Equal(["Cook the lentils until tender.", "Toss with the dressing."], recipe.Instructions);
        // Nav chrome is not preamble; the H1 and the intro paragraph are.
        Assert.Equal(13, result.Metrics.PreambleWordCount);
    }

    [Fact]
    public void Pages_without_a_recipe_return_null_but_still_report_metrics()
    {
        var result = RecipeExtractor.Extract("<html><body><h1>About</h1><p>Hello.</p><script>1</script></body></html>", Page);

        Assert.Null(result.Recipe);
        Assert.Equal(1, result.Metrics.ScriptTagCount);
    }

    [Fact]
    public void Measures_scripts_trackers_external_links_and_canonical_url()
    {
        const string html = """
            <html><head>
            <link rel="canonical" href="https://www.quiet-kitchen.example.com/soup/#top">
            <script src="/app.js"></script>
            <script type="module">import x from "./x.js";</script>
            <script type="application/ld+json">{}</script>
            <script async src="https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js"></script>
            <script>(function(){var s=document.createElement('script');s.src='https://securepubads.g.doubleclick.net/tag/js/gpt.js';})();</script>
            </head><body>
            <iframe src="https://widgets.outbrain.com/x"></iframe>
            <a href="/other">internal</a>
            <a href="https://quiet-kitchen.example.com/x">same site</a>
            <a href="https://blog.quiet-kitchen.example.com/x">subdomain, same site</a>
            <a href="https://elsewhere.example.org/x">external</a>
            <a href="mailto:hi@example.org">mail</a>
            </body></html>
            """;

        var result = RecipeExtractor.Extract(html, Page);

        Assert.Equal(4, result.Metrics.ScriptTagCount);
        Assert.Equal(3, result.Metrics.TrackerHeuristicHits);
        Assert.Equal(1, result.Metrics.ExternalLinkCount);
        Assert.Equal("https://www.quiet-kitchen.example.com/soup/", result.CanonicalUrl);
        Assert.InRange(result.Metrics.TextToHtmlRatio, 0.001, 0.5);
    }

    [Fact]
    public void Ignores_a_canonical_link_that_sends_every_page_to_the_home_page()
    {
        var result = RecipeExtractor.Extract("""<link rel="canonical" href="https://www.quiet-kitchen.example.com/">""", Page);

        Assert.Equal(Page.AbsoluteUri, result.CanonicalUrl);
        Assert.Equal("https://www.quiet-kitchen.example.com/", RecipeExtractor.Extract(
            """<link rel="canonical" href="https://www.quiet-kitchen.example.com/">""", new Uri("https://www.quiet-kitchen.example.com/?ref=x")).CanonicalUrl);
    }

    [Fact]
    public void Ignores_a_canonical_link_that_points_to_another_site()
    {
        var result = RecipeExtractor.Extract("""<link rel="canonical" href="https://aggregator.example.net/stolen">""", Page);

        Assert.Equal(Page.AbsoluteUri, result.CanonicalUrl);
    }

    [Theory]
    [InlineData("www.example.com", "example.com")]
    [InlineData("a.b.example.co.uk", "example.co.uk")]
    [InlineData("example.com", "example.com")]
    [InlineData("recipes.example.com.au", "example.com.au")]
    public void Approximates_registrable_domains(string host, string expected) =>
        Assert.Equal(expected, RecipeExtractor.RegistrableDomain(host));
}
