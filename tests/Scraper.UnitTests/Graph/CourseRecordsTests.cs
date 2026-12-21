using Scraper.Core.Graph;

namespace Scraper.UnitTests.Graph;

/// <summary>Course records and rule facts read from the real crawled pages, with no model.</summary>
public sealed class CourseRecordsTests
{
    [Fact]
    public void Every_course_of_the_three_catalogs_becomes_one_record()
    {
        var csu = Samples.Records("csu-catalog");
        var uoft = Samples.Records("uoft-artsci");
        var mit = Samples.Records("mit-ocw");

        // 7,729 CSU record lines, but 289 courses are listed twice on their page.
        Assert.Equal((7440, 443, 118), (csu.Count, uoft.Count, mit.Count));
        Assert.Equal(csu.Count, csu.Select(r => r.Key).Distinct().Count());
        Assert.Empty(Samples.Records("testsite-catalog")); // not part of the graph
    }

    [Fact]
    public void A_csu_record_has_its_header_facts_and_its_labelled_sections()
    {
        var r = Samples.Record("csu-catalog", "csu:CS 445");

        Assert.Equal(("Introduction to Machine Learning", "4", "3-2-0"), (r.Title, r.Credits, r.Hours));
        Assert.Equal(("csu:CS", "Computer Science", "CS"), (r.DepartmentKey, r.DepartmentName, r.DepartmentCode));
        Assert.StartsWith("(CS 165 with a minimum grade of C) and", r.Sections.Single(s => s.Label == "Prerequisite").Text, StringComparison.Ordinal);
        Assert.StartsWith("CS 445 Introduction to Machine Learning Credits: 4 (3-2-0)\nCourse Description:", r.Text, StringComparison.Ordinal);
        Assert.True(r.NeedsModel);
    }

    [Fact]
    public void One_letter_csu_subjects_are_records_too()
    {
        var r = Samples.Record("csu-catalog", "csu:E 140");

        Assert.Equal(("English", "E"), (r.DepartmentName, r.DepartmentCode));
    }

    [Fact]
    public void A_toronto_record_reads_its_labelled_paragraphs()
    {
        var r = Samples.Record("uoft-artsci", "uoft:CSC311H1");
        var facts = RuleFacts.For(r, Ontology.Default, "https://artsci.calendar.utoronto.ca/course/csc311h1");

        Assert.Equal(("Introduction to Machine Learning", "24L/12T", "uoft:CSC"), (r.Title, r.Hours, r.DepartmentKey));
        Assert.Contains(r.Sections, s => s.Label == "Exclusion" && s.Text.StartsWith("CSC411H1, STA314H1", StringComparison.Ordinal));
        Assert.Contains("\nPrerequisite: CSC207H1/ CSC207H5/ CSCB07H3;", r.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("24L/12T", r.Text, StringComparison.Ordinal); // rule facts are not sent to the model
        Assert.Contains(facts, f => f.Type == "REPLACES" && f.To == "uoft:CSC411H1" && f.Source == GraphFact.Rules);
        Assert.Contains(facts, f => f.Type == "COUNTS_FOR" && f.To == "uoft:5");
        Assert.Contains(facts, f => f.Type == "BreadthCategory" && (string?)f.Properties["name"] == "The Physical and Mathematical Universes");
    }

    [Fact]
    public void An_mit_record_takes_its_number_term_department_and_topics_from_the_page()
    {
        var r = Samples.Record("mit-ocw", "mit:18.06:spring-2010");
        var facts = RuleFacts.For(r, Ontology.Default, "https://ocw.mit.edu/courses/18-06-linear-algebra-spring-2010");

        Assert.Equal(("Linear Algebra", "Spring 2010", "Undergraduate", "mit:mathematics"), (r.Title, r.Term, r.Level, r.DepartmentKey));
        Assert.Equal(["Mathematics", "Linear Algebra", "Science"], r.PageTopics.Select(t => t.Topic));
        Assert.False(r.NeedsModel);
        Assert.Contains(facts, f => f.Type == "COVERS" && f.To == "linear algebra" && f.Span == "Mathematics Linear Algebra");
    }

    [Fact]
    public void An_mit_course_keeps_its_earlier_number()
    {
        var r = Samples.Records("mit-ocw").Single(x => x.Code == "18.650");

        Assert.Equal([("18.443", "18.650 (formerly 18.443) | Spring 2015 | Undergraduate")], r.PreviousCodes);
    }

    [Fact]
    public void Rule_facts_use_only_ontology_types_and_known_keys()
    {
        var ontology = Ontology.Default;
        var all = new[] { "csu-catalog", "uoft-artsci", "mit-ocw" }
            .SelectMany(site => Samples.Records(site).SelectMany(r => RuleFacts.For(r, ontology, "u")))
            .ToList();

        Assert.All(all, f => Assert.True(
            f.Kind == GraphFact.Node ? ontology.NodeTypes.Contains(f.Type) : ontology.EdgeTypes.ContainsKey(f.Type), f.Type));
        Assert.Equal(7440 + 443 + 118, all.Count(f => f.Type == "Course"));
        Assert.Equal(all.Count(f => f.Type == "Course") - 4, all.Count(f => f.Type == "IN_DEPARTMENT")); // four MIT RES. pages name no department
        Assert.Equal(77, all.Where(f => f.Type == "REPLACES" && f.From.StartsWith("uoft:", StringComparison.Ordinal)).Select(f => f.From).Distinct().Count());
    }
}
