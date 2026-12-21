using System.Text.RegularExpressions;
using Scraper.Core.Content;
using Scraper.Core.Indexing;

namespace Scraper.UnitTests.Core;

public sealed class ChunkerTests
{
    private static readonly Regex CsuCourse = new(@"^[A-Z]{1,4} \d{3}[A-Z0-9]{0,2} .*Credits?: ");

    [Fact]
    public void Heading_path_follows_the_heading_levels_and_headings_stay_with_their_content()
    {
        ContentBlock[] blocks =
        [
            H(2, "Course Info"), P("Intro text."),
            H(3, "Departments"), L("Mathematics"),
            H(2, "Syllabus"), P("Weekly problem sets."),
        ];

        var chunks = Chunker.Chunk("18.06 Linear Algebra", blocks, new ChunkingOptions("tiny", 6, 0, true));

        Assert.Equal([["Course Info"], ["Course Info", "Departments"], ["Syllabus"]], chunks.Select(c => c.HeadingPath.ToArray()));
        Assert.Equal(["Intro text.", "- Mathematics", "Weekly problem sets."], chunks.Select(c => c.Text));
        Assert.Equal("18.06 Linear Algebra > Course Info > Departments\n- Mathematics", chunks[1].EmbeddingText);
    }

    [Fact]
    public void Small_setting_puts_one_csu_course_in_each_chunk_and_large_packs_them()
    {
        ContentBlock[] blocks =
        [
            H(3, "Courses"),
            P("CS 110 Personal Computing Credits: 4 (3-3-0)"), P("Course Description: Hardware and software concepts."),
            P("CS 165 CS2--Data Structures Credits: 4 (3-2-0)"), P("Course Description: Data structures."), P("Prerequisite: CS 164."),
            P("CS 192 First-Year Seminar Credit: 1 (0-0-1)"), P("Course Description: Computer science as a field."),
        ];

        var small = Chunker.Chunk("Computer Science (CS)", blocks, ChunkingOptions.Small, CsuCourse);
        var large = Chunker.Chunk("Computer Science (CS)", blocks, ChunkingOptions.Large, CsuCourse);

        Assert.Equal(3, small.Count);
        Assert.All(small, c => Assert.Single(c.Text.Split('\n'), l => CsuCourse.IsMatch(l)));
        Assert.Equal("CS 165 CS2--Data Structures Credits: 4 (3-2-0)\nCourse Description: Data structures.\nPrerequisite: CS 164.", small[1].Text);
        Assert.Equal(["Courses"], small[1].HeadingPath);
        Assert.Single(large);
    }

    [Fact]
    public void Table_is_split_between_rows_with_the_header_repeated_and_no_row_is_cut()
    {
        var rows = Enumerable.Range(1, 40).Select(i => (IReadOnlyList<string>)[$"Book {i}", $"£{i}.99", "In stock"]).ToList();
        ContentBlock[] blocks = [ContentBlock.TableBlock(["Title", "Price", "Availability"], rows)];

        var chunks = Chunker.Chunk("Books", blocks, new ChunkingOptions("t", 60, 0, true));

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.StartsWith("Title | Price | Availability\n", c.Text, StringComparison.Ordinal));
        var rowLines = chunks.SelectMany(c => c.Text.Split('\n').Skip(1)).ToList();
        Assert.Equal(rows.Select(r => string.Join(" | ", r)), rowLines); // every row once, whole, in order
    }

    [Fact]
    public void Long_paragraph_is_split_between_sentences_with_one_sentence_of_overlap()
    {
        var sentences = Enumerable.Range(1, 30).Select(i => $"Sentence number {i} talks about topic {i}.").ToList();
        ContentBlock[] blocks = [P(string.Join(" ", sentences))];

        var chunks = Chunker.Chunk("Page", blocks, new ChunkingOptions("t", 80, 0, true));

        Assert.True(chunks.Count > 2);
        Assert.All(chunks, c => Assert.True(c.Tokens <= 80, $"{c.Tokens} tokens"));
        Assert.All(chunks.SelectMany(c => c.Text.Split(". ")), s => Assert.StartsWith("Sentence number", s, StringComparison.Ordinal));
        for (var i = 1; i < chunks.Count; i++)
        {
            var lastOfPrevious = chunks[i - 1].Text.Split(". ")[^1].TrimEnd('.');
            Assert.StartsWith(lastOfPrevious, chunks[i].Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_short_label_stays_with_the_block_it_names()
    {
        ContentBlock[] blocks =
        [
            P("An introduction to methods for automated learning of relationships on the basis of empirical data."),
            P("Prerequisite"), P("CSC207H1/ CSC207H5; MAT235H1/ MAT237Y1"),
        ];

        var chunks = Chunker.Chunk("CSC311H1", blocks, new ChunkingOptions("t", 30, 0, true));

        Assert.Equal("Prerequisite\nCSC207H1/ CSC207H5; MAT235H1/ MAT237Y1", chunks[^1].Text);
    }

    [Fact]
    public void Overlap_repeats_the_last_unit_of_the_previous_chunk()
    {
        ContentBlock[] blocks = [.. Enumerable.Range(1, 6).Select(i => P($"Paragraph {i} has some words in it."))];

        var chunks = Chunker.Chunk("Page", blocks, new ChunkingOptions("t", 25, 1, true));

        Assert.True(chunks.Count > 1);
        for (var i = 1; i < chunks.Count; i++)
        {
            Assert.Equal(chunks[i - 1].Text.Split('\n')[^1], chunks[i].Text.Split('\n')[0]);
        }
    }

    [Fact]
    public void Repeated_block_is_kept_once_and_the_hash_depends_on_title_path_and_text()
    {
        ContentBlock[] blocks = [P("Same description."), P("Same description.")];

        var a = Assert.Single(Chunker.Chunk("Course A", blocks, ChunkingOptions.Small));
        var b = Assert.Single(Chunker.Chunk("Course B", blocks, ChunkingOptions.Small));

        Assert.Equal("Same description.", a.Text);
        Assert.Equal(64, a.ContentHash.Length);
        Assert.Equal(a.ContentHash, Assert.Single(Chunker.Chunk("Course A", blocks, ChunkingOptions.Small)).ContentHash);
        Assert.NotEqual(a.ContentHash, b.ContentHash);
    }

    [Fact]
    public void Title_repeated_as_the_first_heading_is_not_repeated_in_the_embedded_text()
    {
        ContentBlock[] blocks = [H(1, "Guide"), H(2, "Install"), P("Run the installer.")];

        var chunk = Assert.Single(Chunker.Chunk("Guide", blocks, ChunkingOptions.Small));

        Assert.Equal(["Guide", "Install"], chunk.HeadingPath);
        Assert.Equal(("Run the installer.", "Guide > Install\nRun the installer."), (chunk.Text, chunk.EmbeddingText));
    }

    private static ContentBlock H(int level, string text) => ContentBlock.HeadingBlock(level, text);

    private static ContentBlock P(string text) => ContentBlock.ParagraphBlock(text);

    private static ContentBlock L(params string[] items) => ContentBlock.ListBlock(false, items);
}
