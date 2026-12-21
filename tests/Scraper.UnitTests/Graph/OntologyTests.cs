using Scraper.Core.Graph;

namespace Scraper.UnitTests.Graph;

public sealed class OntologyTests
{
    private readonly Ontology _ontology = Ontology.Default;

    [Fact]
    public void The_embedded_ontology_has_the_types_of_graph_ontology_md()
    {
        Assert.Equal(["BreadthCategory", "Course", "Department", "Institution", "Topic"], _ontology.NodeTypes.Order(StringComparer.Ordinal));
        Assert.Equal(9, _ontology.EdgeTypes.Count); // LINKS_TO (M15) is the ninth
        Assert.Equal(82, _ontology.Topics.Count);
        Assert.Equal(["prerequisite", "corequisite", "recommended"], _ontology.EdgeTypes["REQUIRES"].Properties["kind"].Enum);
        Assert.True(_ontology.EdgeTypes["EXCLUDES"].Symmetric);
        Assert.False(_ontology.EdgeTypes["COUNTS_FOR"].Llm);
        Assert.False(_ontology.EdgeTypes["LINKS_TO"].Llm);
        Assert.Equal("csu", _ontology.InstitutionForSite("csu-catalog")!.Key);
        Assert.Null(_ontology.InstitutionForSite("testsite-catalog"));
    }

    [Theory]
    [InlineData("csu", "cs320", "CS 320")]
    [InlineData("csu", "CS-320", "CS 320")]
    [InlineData("csu", "E 140", "E 140")]
    [InlineData("csu", "CS 480A3", "CS 480A3")]
    [InlineData("uoft", "csc 311 h1", "CSC311H1")]
    [InlineData("uoft", "MAT235Y1\u200B", "MAT235Y1")]
    [InlineData("mit", "18.650 (formerly 18.443)", "18.650")]
    [InlineData("mit", "14.310x", "14.310X")]
    [InlineData("mit", "RES.10-002", "RES.10-002")]
    public void Codes_are_normalized(string institution, string raw, string expected) =>
        Assert.Equal(expected, _ontology.NormalizeCode(institution, raw));

    [Theory]
    [InlineData("uoft", "CSC207")] // no campus suffix: ambiguous, so rejected (ontology rule 3)
    [InlineData("csu", "Computer Science 320")]
    [InlineData("mit", "Linear Algebra")]
    [InlineData("nowhere", "CS 320")]
    public void Codes_that_match_no_pattern_are_rejected(string institution, string raw) =>
        Assert.Null(_ontology.NormalizeCode(institution, raw));

    [Fact]
    public void Topics_match_the_closed_list_only()
    {
        Assert.Equal("Linear Algebra", _ontology.MatchTopic("  linear   ALGEBRA "));
        Assert.Null(_ontology.MatchTopic("machine learning"));
        Assert.Equal(["Mathematics", "Linear Algebra"], _ontology.SplitTopics("Mathematics Linear Algebra"));
        Assert.Equal(["Science", "Mathematics"], _ontology.SplitTopics("Science & Math Mathematics"));
        Assert.Equal(["Algorithms and Data Structures"], _ontology.SplitTopics("Algorithms and Data Structures"));
    }

    [Fact]
    public void Keys_follow_the_identity_rules()
    {
        Assert.Equal("csu:CS 445", Ontology.CourseKey("csu", "CS 445"));
        Assert.Equal("mit:18.06:spring-2010", Ontology.CourseKey("mit", "18.06", "Spring 2010"));
        Assert.Equal("artificial intelligence", Ontology.TopicKey("Artificial  Intelligence"));
    }
}
