using System.Text.Json;
using System.Text.RegularExpressions;
using Scraper.Core.Content;
using Scraper.Core.Indexing;
using Xunit.Abstractions;

namespace Scraper.UnitTests.Core;

/// <summary>
/// Both chunking settings on the real crawled pages (samples/*.jsonl, exported from the database):
/// nothing is lost, no table row is cut, chunks stay within the limit, one CSU course per small chunk.
/// Also prints the size statistics used in docs/phase2/chunking.md.
/// </summary>
public sealed partial class ChunkerRealDataTests(ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex CsuCourse = new(@"^[A-Z]{1,4} \d{3}[A-Z0-9]{0,2} .*Credits?: ");

    public static TheoryData<string, string> Cases => new()
    {
        { "csu-catalog", "small" }, { "csu-catalog", "large" },
        { "uoft-artsci", "small" }, { "uoft-artsci", "large" },
        { "mit-ocw", "small" }, { "mit-ocw", "large" },
        { "testsite-catalog", "small" }, { "testsite-catalog", "large" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Real_pages_are_chunked_without_loss_and_within_limits(string site, string setting)
    {
        var options = ChunkingOptions.ByName(setting);
        var pattern = site == "csu-catalog" ? CsuCourse : null;
        var docs = Load(site);
        var sizes = new List<int>();
        var courseStarts = 0;
        var chunksWithCourse = 0;

        foreach (var doc in docs)
        {
            var chunks = Chunker.Chunk(doc.Title, doc.Blocks, options, pattern);
            var lines = chunks.SelectMany(c => c.Text.Split('\n')).ToHashSet();
            var all = string.Join("\n", chunks.Select(c => c.Text));
            sizes.AddRange(chunks.Select(c => c.Tokens));

            foreach (var block in doc.Blocks)
            {
                switch (block.Type)
                {
                    case BlockTypes.Table:
                        // Every row is a whole line of some chunk: never cut mid-row.
                        Assert.All(block.Rows ?? [], r => Assert.Contains(string.Join(" | ", r), lines));
                        break;
                    case BlockTypes.List:
                        Assert.All(block.Items ?? [], i => Assert.Contains("- " + i, lines));
                        break;
                    case BlockTypes.Paragraph when block.Text is { Length: > 0 } text:
                        Assert.Contains(text[..Math.Min(40, text.Length)], all, StringComparison.Ordinal);
                        Assert.Contains(text[Math.Max(0, text.Length - 40)..], all, StringComparison.Ordinal);
                        if (pattern?.IsMatch(text) == true)
                        {
                            courseStarts++;
                        }

                        break;
                }
            }

            // Over the limit only when the chunk is one piece that cannot be split (a lead line plus one row or sentence).
            Assert.All(chunks, c => Assert.True(c.Tokens <= options.MaxTokens || c.Text.Split('\n').Length <= 3,
                $"{doc.Url} chunk {c.Ordinal}: {c.Tokens} tokens"));

            if (pattern is not null)
            {
                var perChunk = chunks.Select(c => c.Text.Split('\n').Count(pattern.IsMatch)).ToList();
                chunksWithCourse += perChunk.Count(n => n > 0);
                if (!options.PackRecords)
                {
                    Assert.All(perChunk, n => Assert.True(n <= 1, "two courses in one small chunk"));
                }
            }
        }

        if (pattern is not null && !options.PackRecords)
        {
            Assert.Equal(courseStarts, chunksWithCourse); // one course, one chunk
        }

        sizes.Sort();
        output.WriteLine($"STATS {site} {setting}: pages {docs.Count}, chunks {sizes.Count}, per page {sizes.Count / (double)docs.Count:F1}, " +
            $"tokens median {sizes[sizes.Count / 2]}, p95 {sizes[(int)(sizes.Count * 0.95)]}, max {sizes[^1]}" +
            (pattern is null ? string.Empty : $", courses {courseStarts}"));
    }

    private static List<SampleDoc> Load(string site)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "samples")))
        {
            dir = dir.Parent;
        }

        var file = Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("samples/ not found"), "samples", $"{site}.jsonl");
        return [.. File.ReadLines(file).Select(l => JsonSerializer.Deserialize<SampleDoc>(l, Json)!)];
    }

    private sealed record SampleDoc(string Url, string Title, List<ContentBlock> Blocks);
}
