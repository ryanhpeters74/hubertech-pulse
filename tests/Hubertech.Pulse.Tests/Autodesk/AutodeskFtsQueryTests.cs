using Hubertech.Pulse.Api.Modules.Autodesk;

namespace Hubertech.Pulse.Tests.Autodesk;

public class AutodeskFtsQueryTests
{
    [Theory]
    [InlineData("C#", "\"C#\"*")]
    [InlineData("AcDb", "\"AcDb\"*")]
    [InlineData("Transaction.Commit", "\"Transaction.Commit\"*")]
    [InlineData("  revit   2025 ", "\"revit\"* \"2025\"*")]
    [InlineData("say \"hello world\"", "\"say\"* \"hello\"* \"world\"*")]
    [InlineData("pre-release", "\"pre-release\"*")]
    [InlineData("AND OR NOT NEAR(", "\"AND\"* \"OR\"* \"NOT\"* \"NEAR(\"*")]
    [InlineData("title:secret ^start col*", "\"title:secret\"* \"^start\"* \"col*\"*")]
    public void Quotes_every_term_so_fts5_syntax_is_inert(string input, string expected) =>
        Assert.Equal(expected, AutodeskFts.BuildMatchQuery(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("#")]
    [InlineData("\"\"\" *** - :")]
    public void Returns_null_when_nothing_searchable_remains(string? input) =>
        Assert.Null(AutodeskFts.BuildMatchQuery(input));

    [Fact]
    public void Limits_term_count_and_removes_duplicates()
    {
        var query = AutodeskFts.BuildMatchQuery(string.Join(' ', Enumerable.Range(1, 30).Select(i => $"t{i}")) + " t1 T1");
        Assert.Equal(AutodeskFts.MaxQueryTerms, query!.Split(' ').Length);
    }
}
