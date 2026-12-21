using Scraper.Core.Graph;

namespace Scraper.UnitTests.Graph;

/// <summary>What extraction accepts and rejects (graph/ontology.md, "Validation"), on the real CS 445 record.</summary>
public sealed class ExtractionValidatorTests
{
    private static readonly CourseRecord Cs445 = Samples.Record("csu-catalog", "csu:CS 445");

    private static ExtractionResult Validate(string json) => ExtractionValidator.Validate(json, Cs445, Ontology.Default);

    private static string Output(string requires = "", string excludes = "", string topics = "", string extra = "") => $$"""
        { "requires": [{{requires}}], "excludes": [{{excludes}}], "crossListed": [], "replaces": [], "topics": [{{topics}}] {{extra}} }
        """;

    [Fact]
    public void The_ontology_example_is_accepted_with_its_logic()
    {
        var result = Validate(Output(
            requires: """
                {"course":"CS 165","kind":"prerequisite","group":1,"minGrade":"C","concurrent":false,"span":"CS 165 with a minimum grade of C"},
                {"course":"cs345","kind":"prerequisite","group":2,"minGrade":"C","concurrent":false,"span":"CS 345 with a minimum grade of C"},
                {"course":"DSCI 445","kind":"prerequisite","group":2,"minGrade":"C","concurrent":false,"span":"DSCI 445 with a minimum grade of C"}
                """,
            excludes: """{"course":"CS 480A3","span":"CS 445 and CS 480A3"}""",
            topics: """{"topic":"artificial intelligence","span":"deep learning"}"""));

        Assert.True(result.Parsed);
        Assert.Empty(result.Rejected);
        Assert.Equal(5, result.Facts.Count);
        var cs345 = result.Facts.Single(f => f.To == "csu:CS 345");
        Assert.Equal(("REQUIRES", "csu:CS 445", GraphFact.Model), (cs345.Type, cs345.From, cs345.Source));
        Assert.Equal(("prerequisite", 2, "C", false), ((string?)cs345.Properties["kind"], (int?)cs345.Properties["group"], (string?)cs345.Properties["minGrade"], (bool?)cs345.Properties["concurrent"]));
        Assert.Contains(result.Facts, f => f.Type == "EXCLUDES" && f.To == "csu:CS 480A3");
        Assert.Contains(result.Facts, f => f.Type == "COVERS" && f.To == "artificial intelligence");
    }

    [Theory]
    [InlineData("""{"course":"CS 165","kind":"required","group":1,"minGrade":"","concurrent":false,"span":"CS 165"}""", "kind 'required' is not one of")]
    [InlineData("""{"course":"CS 165","kind":"prerequisite","group":0,"minGrade":"","concurrent":false,"span":"CS 165"}""", "group must be")]
    [InlineData("""{"course":"Data Structures","kind":"prerequisite","group":1,"minGrade":"","concurrent":false,"span":"CS 165"}""", "does not match the csu code pattern")]
    [InlineData("""{"course":"CS 445","kind":"prerequisite","group":1,"minGrade":"","concurrent":false,"span":"CS 445"}""", "from a course to itself")]
    [InlineData("""{"course":"CS 999","kind":"prerequisite","group":1,"minGrade":"","concurrent":false,"span":"CS 999 with a minimum grade of A"}""", "span is not in the record")]
    [InlineData("""{"course":"CS 165","kind":"prerequisite","group":1,"minGrade":"","concurrent":false,"span":"CS 165","weight":3}""", "property 'weight' is not declared")]
    [InlineData("""{"course":"CS 165","kind":"prerequisite","group":1,"minGrade":"","concurrent":false,"span":""}""", "no supporting span")]
    public void Invalid_requirements_are_rejected_with_the_reason(string item, string reason)
    {
        var result = Validate(Output(requires: item));

        Assert.Empty(result.Facts);
        Assert.Contains(reason, Assert.Single(result.Rejected).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Free_form_relations_topics_off_the_list_and_extra_properties_are_rejected()
    {
        var result = Validate(Output(
            excludes: """{"course":"CS 480A3","span":"CS 480A3","kind":"prerequisite"}""",
            topics: """{"topic":"Machine Learning","span":"deep learning"}""",
            extra: """, "teaches": [{"course":"CS 165","span":"CS 165"}]"""));

        Assert.Empty(result.Facts);
        Assert.Equal(3, result.Rejected.Count);
        Assert.Contains(result.Rejected, r => r.Reason == "'teaches' is not a relation of the ontology");
        Assert.Contains(result.Rejected, r => r.Reason == "topic 'Machine Learning' is not on the closed list");
        Assert.Contains(result.Rejected, r => r.Reason == "property 'kind' is not declared for EXCLUDES");
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[1, 2]")]
    [InlineData("""{"requires": [""")]
    public void Output_that_is_not_a_json_object_is_rejected_whole(string output)
    {
        var result = Validate(output);

        Assert.False(result.Parsed);
        Assert.Empty(result.Facts);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void Repeated_items_count_once()
    {
        const string item = """{"course":"CS 165","kind":"prerequisite","group":1,"minGrade":"C","concurrent":false,"span":"CS 165 with a minimum grade of C"}""";

        Assert.Single(Validate(Output(requires: item + "," + item)).Facts);
    }
}
