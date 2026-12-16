using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Scraper.Core.Content;

namespace Scraper.Core.Indexing;

/// <summary>A chunking setting. Two are compared in the evaluation (<see cref="Small"/>, <see cref="Large"/>).</summary>
/// <param name="MaxTokens">Target size. Only a piece that cannot be split (one table row, one sentence) may exceed it.</param>
/// <param name="OverlapUnits">Units repeated from the end of the previous chunk (same page), to keep context across a cut.</param>
/// <param name="PackRecords">On sites with a record pattern (one CSU course), put several records in one chunk; when false, one record per chunk.</param>
public sealed record ChunkingOptions(string Name, int MaxTokens, int OverlapUnits, bool PackRecords)
{
    /// <summary>One course per chunk, no overlap: precise hits, short context.</summary>
    public static readonly ChunkingOptions Small = new("small", 300, 0, PackRecords: false);

    /// <summary>Several courses or sections per chunk, one unit of overlap: more context per hit.</summary>
    public static readonly ChunkingOptions Large = new("large", 800, 1, PackRecords: true);

    public static ChunkingOptions ByName(string name) =>
        name.Equals(Small.Name, StringComparison.OrdinalIgnoreCase) ? Small
        : name.Equals(Large.Name, StringComparison.OrdinalIgnoreCase) ? Large
        : throw new ArgumentException($"Unknown chunking setting '{name}' (use small or large)", nameof(name));
}

/// <summary>
/// One chunk of a document version. Document ID, version, URL and site are added when it is stored;
/// the chunk itself knows where it sits in the page.
/// </summary>
/// <param name="Ordinal">Position in the document, from 0.</param>
/// <param name="HeadingPath">Headings in effect for the chunk's first content block, outermost first.</param>
/// <param name="Text">The chunk's content. Its leading headings are in <see cref="HeadingPath"/>; later headings are their own lines.</param>
/// <param name="Tokens">Estimated tokens (4 characters each) of <see cref="Text"/>.</param>
/// <param name="EmbeddingText">What is embedded: page title and heading path, then the text.</param>
/// <param name="ContentHash">SHA-256 of <see cref="EmbeddingText"/>: same hash, same embedding (the cache key).</param>
public sealed record TextChunk(int Ordinal, IReadOnlyList<string> HeadingPath, string Text, int Tokens, string EmbeddingText, string ContentHash);

/// <summary>
/// Structure-aware chunking of a cleaned page (its Phase 1 blocks), never a fixed-length cut:
///   1. Walk the blocks, keeping the heading path. A heading is glued to the content after it,
///      and a short label paragraph ("Prerequisite") to the block it labels.
///   2. On sites with a record pattern (CSU: "CS 165 Title Credits: 4"), a matching paragraph starts a
///      record that keeps all its blocks together.
///   3. A unit larger than the limit is split where it is safe: a table between rows (header repeated),
///      a list between items, a paragraph between sentences. A table row is never cut.
///   4. Units are packed into chunks up to the limit, with optional overlap.
/// </summary>
public static partial class Chunker
{
    private const int CharsPerToken = 4;

    public static IReadOnlyList<TextChunk> Chunk(
        string title, IReadOnlyList<ContentBlock> blocks, ChunkingOptions options, Regex? recordStart = null)
    {
        var units = Split(BuildUnits(blocks, recordStart), options.MaxTokens);
        var chunks = new List<TextChunk>();
        var current = new List<Unit>();

        foreach (var unit in units)
        {
            // One record per chunk unless records are packed: a record starts a chunk, and so does
            // the first non-record unit after one.
            var recordBoundary = current.Count > 0 && !options.PackRecords && (unit.IsRecord || current[^1].IsRecord);
            if (recordBoundary || (current.Count > 0 && Tokens(current) + unit.Tokens > options.MaxTokens))
            {
                chunks.Add(Build(title, chunks.Count, current));
                List<Unit> overlap = [.. current.TakeLast(options.OverlapUnits)];
                current = overlap.Count > 0 && Tokens(overlap) + unit.Tokens <= options.MaxTokens ? overlap : [];
            }

            current.Add(unit);
        }

        if (current.Count > 0)
        {
            chunks.Add(Build(title, chunks.Count, current));
        }

        return chunks;
    }

    /// <summary>Plain-text form of a block inside a chunk.</summary>
    public static string Render(ContentBlock block) => block.Type switch
    {
        BlockTypes.List => string.Join("\n", (block.Items ?? []).Select(i => "- " + i)),
        BlockTypes.Table => string.Join("\n", new[] { Row(block.Headers ?? []) }.Where(h => h.Length > 0)
            .Concat((block.Rows ?? []).Select(Row))),
        _ => block.Text ?? string.Empty,
    };

    private static string Row(IReadOnlyList<string> cells) => string.Join(" | ", cells);

    private static int Estimate(string text) => (text.Length + CharsPerToken - 1) / CharsPerToken;

    private static int Tokens(IEnumerable<Unit> units) => units.Sum(u => u.Tokens);

    /// <summary>Step 1 and 2: blocks into units that must stay together.</summary>
    private static List<Unit> BuildUnits(IReadOnlyList<ContentBlock> blocks, Regex? recordStart)
    {
        var units = new List<Unit>();
        var path = new List<(int Level, string Text)>();
        var pending = new List<ContentBlock>(); // headings and labels waiting for the block they introduce
        Unit? record = null;
        ContentBlock? previous = null;

        foreach (var block in blocks)
        {
            if (previous is not null && previous.Type == block.Type && Render(previous) == Render(block))
            {
                continue; // the same block twice in a row (OCW repeats its description): keep one
            }

            previous = block;
            if (block.Type == BlockTypes.Heading)
            {
                record = null; // a heading ends the current record
                var level = block.Level ?? 1;
                path.RemoveAll(h => h.Level >= level);
                path.Add((level, block.Text ?? string.Empty));
                pending.Add(block);
                continue;
            }

            if (Render(block).Length == 0)
            {
                continue;
            }

            // The headings in effect for this block, its own lead headings included.
            IReadOnlyList<string> currentPath = [.. path.Select(h => h.Text)];
            var startsRecord = recordStart is not null && block.Type == BlockTypes.Paragraph && recordStart.IsMatch(block.Text ?? string.Empty);

            if (record is not null && !startsRecord && pending.Count == 0)
            {
                record.Blocks.Add(block); // the rest of the current record (description, prerequisites)
                continue;
            }

            var unit = new Unit(currentPath, [.. pending, block], startsRecord);
            pending.Clear();

            if (IsLabel(block))
            {
                pending.AddRange(unit.Blocks); // glue "Prerequisite" (and any heading above it) to the next block
                continue;
            }

            units.Add(unit);
            record = startsRecord ? unit : null;
        }

        if (pending.Count > 0)
        {
            units.Add(new Unit([.. path.Select(h => h.Text)], [.. pending], false));
        }

        return units;
    }

    /// <summary>A short paragraph without final punctuation that names the next block: "Prerequisite", "Breadth Requirements".</summary>
    private static bool IsLabel(ContentBlock block) =>
        block.Type == BlockTypes.Paragraph && block.Text is { Length: > 0 and <= 40 } text &&
        text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 4 && !".:;!?)".Contains(text[^1], StringComparison.Ordinal);

    /// <summary>Step 3: units over the limit are split where it is safe.</summary>
    private static List<Unit> Split(List<Unit> units, int maxTokens)
    {
        var result = new List<Unit>();
        foreach (var unit in units)
        {
            if (unit.Tokens <= maxTokens)
            {
                result.Add(unit);
                continue;
            }

            // Lead-in headings and labels stay with the first piece.
            var lead = unit.Blocks.TakeWhile(b => b.Type == BlockTypes.Heading || IsLabel(b)).ToList();
            var first = true;
            foreach (var block in unit.Blocks.Skip(lead.Count))
            {
                foreach (var piece in Pieces(block, maxTokens - (first ? Estimate(string.Join("\n", lead.Select(Render))) : 0)))
                {
                    result.Add(new Unit(unit.Path, first ? [.. lead, piece] : [piece], unit.IsRecord && first));
                    first = false;
                }
            }
        }

        return result; // the pieces are packed back together where they fit
    }

    private static IEnumerable<ContentBlock> Pieces(ContentBlock block, int maxTokens)
    {
        maxTokens = Math.Max(maxTokens, 50);
        if (Estimate(Render(block)) <= maxTokens)
        {
            return [block];
        }

        return block.Type switch
        {
            BlockTypes.Table => Group(block.Rows ?? [], r => Estimate(Row(r)) + 1, maxTokens - Estimate(Row(block.Headers ?? [])))
                .Select(rows => ContentBlock.TableBlock(block.Headers ?? [], rows)),
            BlockTypes.List => Group(block.Items ?? [], i => Estimate(i) + 1, maxTokens)
                .Select(items => ContentBlock.ListBlock(block.Ordered ?? false, items)),
            _ => SentenceWindows(block.Text ?? string.Empty, maxTokens).Select(ContentBlock.ParagraphBlock),
        };
    }

    /// <summary>Consecutive items up to the limit; an item is never cut (one too large stays alone).</summary>
    private static IEnumerable<List<T>> Group<T>(IReadOnlyList<T> items, Func<T, int> size, int maxTokens)
    {
        var group = new List<T>();
        var tokens = 0;
        foreach (var item in items)
        {
            if (group.Count > 0 && tokens + size(item) > maxTokens)
            {
                yield return group;
                group = [];
                tokens = 0;
            }

            group.Add(item);
            tokens += size(item);
        }

        if (group.Count > 0)
        {
            yield return group;
        }
    }

    /// <summary>A long paragraph as sentence windows; each window repeats the previous window's last sentence.</summary>
    private static IEnumerable<string> SentenceWindows(string text, int maxTokens)
    {
        var sentences = SentenceEnd().Split(text).Where(s => s.Length > 0).ToList();
        var window = new List<string>();
        foreach (var sentence in sentences)
        {
            if (window.Count > 0 && Estimate(string.Join(" ", window)) + Estimate(sentence) > maxTokens)
            {
                yield return string.Join(" ", window);
                window = window.Count > 1 && Estimate(window[^1]) + Estimate(sentence) <= maxTokens ? [window[^1]] : [];
            }

            window.Add(sentence);
        }

        if (window.Count > 0)
        {
            yield return string.Join(" ", window);
        }
    }

    private static TextChunk Build(string title, int ordinal, List<Unit> units)
    {
        // The chunk's lead headings are its heading path: not repeated in the text (unless nothing else is left).
        var path = units[0].Path;
        var lead = units[0].Blocks.TakeWhile(b => b.Type == BlockTypes.Heading && path.Contains(b.Text ?? string.Empty)).Count();
        var blocks = units.SelectMany(u => u.Blocks).ToList();
        var text = string.Join("\n", blocks.Skip(lead < blocks.Count ? lead : 0).Select(Render));
        // The title, then the heading path; a first heading that repeats the title is not repeated.
        var context = string.Join(" > ", new[] { title }.Concat(path.Count > 0 && path[0] == title ? path.Skip(1) : path));
        var embeddingText = $"{context}\n{text}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(embeddingText)));
        return new TextChunk(ordinal, path, text, Estimate(text), embeddingText, hash);
    }

    // A sentence ends at . ! or ? followed by a space and a capital letter or digit.
    [GeneratedRegex(@"(?<=[.!?])\s+(?=[A-Z0-9(])")]
    private static partial Regex SentenceEnd();

    private sealed class Unit(IReadOnlyList<string> path, List<ContentBlock> blocks, bool isRecord)
    {
        public IReadOnlyList<string> Path { get; } = path;

        public List<ContentBlock> Blocks { get; } = blocks;

        public bool IsRecord { get; } = isRecord;

        public int Tokens => Estimate(string.Join("\n", Blocks.Select(Render)));
    }
}
