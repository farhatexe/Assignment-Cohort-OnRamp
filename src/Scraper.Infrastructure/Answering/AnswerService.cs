using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Scraper.Core.Ai;
using Scraper.Infrastructure.Retrieval;

namespace Scraper.Infrastructure.Answering;

/// <param name="Setting">Chunking setting to retrieve from ("small" or "large").</param>
/// <param name="TopK">How many chunks the model sees.</param>
public sealed record AskQuery(string Question, string? Site, string Setting, int TopK);

/// <summary>One numbered citation: the exact source page and the passage that supports a claim.</summary>
/// <param name="Snippet">The quote, checked to appear in the chunk.</param>
public sealed record AnswerCitation(int Number, long ChunkId, Guid DocumentId, int Version, string Url, string Title, string Site, string Snippet);

/// <param name="Citations">Numbers of <see cref="AnswerCitation"/>.</param>
public sealed record AnswerClaim(string Text, IReadOnlyList<int> Citations);

/// <summary>A chunk the model was shown, as source number <see cref="Source"/>.</summary>
public sealed record RetrievedChunk(int Source, long ChunkId, string Url, string Site, string Title, double Score);

/// <summary>A cited answer, or a refusal when the sources do not contain the answer.</summary>
/// <param name="Text">The claims joined, each followed by its citation numbers: "CS 165 requires CS 164. [1]".</param>
/// <param name="Missing">What the question asks that the sources do not say (partial answers).</param>
/// <param name="RemovedCitations">Citations dropped by the check: unknown source, or a quote not in that source.</param>
/// <param name="DroppedClaims">Claims dropped because none of their citations survived.</param>
public sealed record Answer(
    string Question,
    string Mode,
    bool Answerable,
    string Text,
    IReadOnlyList<AnswerClaim> Claims,
    IReadOnlyList<AnswerCitation> Citations,
    string? Missing,
    int RemovedCitations,
    int DroppedClaims,
    IReadOnlyList<RetrievedChunk> Retrieved,
    string? Model,
    IReadOnlyList<string> Warnings);

/// <summary>The answer model failed or answered with something that is not the expected JSON.</summary>
public sealed class AnswerUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Cited answers from retrieved chunks (Phase 2, mode "rag"):
///   1. Hybrid search finds the chunks. None found: refuse without calling the model.
///   2. The Answer model (Claude Opus) gets the numbered chunks and must return claims, each citing
///      a source number and a quote copied from that source (structured output, prompts in Prompts/).
///   3. The citations are checked here, not trusted: a source that was not retrieved, or a quote that
///      is not in that source, is removed. A claim with no citation left is dropped. Nothing left: refusal.
/// </summary>
public sealed partial class AnswerService(HybridSearch search, IModels models, ILogger<AnswerService> logger)
{
    public const string Refusal = "The sources do not say.";

    /// <summary>At most this many chunks from one page, so the model sees more than one page.</summary>
    public const int MaxChunksPerDocument = 3;

    private const int MaxSnippet = 300;

    private static readonly string SystemPrompt = LoadPrompt("answer.system.md");
    private static readonly string UserPrompt = LoadPrompt("answer.user.md");

    /// <summary>The JSON the model must return (structured output).</summary>
    public static readonly JsonElement Schema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "answerable": { "type": "boolean" },
            "claims": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "text": { "type": "string" },
                  "citations": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "properties": { "source": { "type": "integer" }, "quote": { "type": "string" } },
                      "required": ["source", "quote"],
                      "additionalProperties": false
                    }
                  }
                },
                "required": ["text", "citations"],
                "additionalProperties": false
              }
            },
            "missing": { "type": "string" }
          },
          "required": ["answerable", "claims", "missing"],
          "additionalProperties": false
        }
        """).RootElement.Clone();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<Answer> AskAsync(AskQuery query, CancellationToken ct)
    {
        var found = await search.SearchAsync(new HybridQuery(query.Question, query.Site, query.Setting, query.TopK * 3), ct);
        var chunks = SelectChunks(found.Items, query.TopK);
        var retrieved = chunks.Select((c, i) => new RetrievedChunk(i + 1, c.ChunkId, c.Url, c.Site, c.Title, c.Score)).ToList();
        var warnings = found.Warnings.ToList();

        if (chunks.Count == 0)
        {
            return RefusalAnswer(query, retrieved, null, warnings, 0, 0, null);
        }

        var model = models.Chat(ModelRole.Answer);
        ChatResponse response;
        try
        {
            response = await model.CompleteAsync(
                new ChatRequest(SystemPrompt, BuildPrompt(query.Question, chunks), "ask") { JsonSchema = Schema, MaxTokens = 16_000 }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new AnswerUnavailableException($"The answer model is unavailable: {ex.Message}", ex);
        }

        if (response.Refused)
        {
            warnings.Add("The model declined to answer this question.");
            return RefusalAnswer(query, retrieved, response.Model, warnings, 0, 0, null);
        }

        ModelAnswer parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<ModelAnswer>(response.Text, Json) ?? throw new JsonException("empty answer");
        }
        catch (JsonException ex)
        {
            logger.LogWarning("Unreadable answer ({StopReason}): {Message}", response.StopReason, ex.Message);
            throw new AnswerUnavailableException(
                response.Truncated ? "The model's answer was cut off (max_tokens)." : "The model's answer was not the expected JSON.", ex);
        }

        return Check(query, parsed, chunks, retrieved, response.Model, warnings);
    }

    /// <summary>
    /// The chunks the model sees, best first: at most <see cref="MaxChunksPerDocument"/> from one page,
    /// and, when more than one site was found, two places kept for the other sites, so a question
    /// that needs two sites (A11) gets evidence from both. Places left empty by these caps are filled
    /// from the rest, best first.
    /// </summary>
    public static List<HybridHit> SelectChunks(IReadOnlyList<HybridHit> ranked, int topK)
    {
        var ordered = ranked.OrderByDescending(h => h.Score).ThenBy(h => h.ChunkId).ToList();
        var siteCap = ordered.Select(h => h.Site).Distinct().Count() > 1 ? Math.Max(1, topK - 2) : topK;
        var chosen = new List<HybridHit>();
        var perDocument = new Dictionary<Guid, int>();
        var perSite = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var hit in ordered)
        {
            if (chosen.Count == topK)
            {
                break;
            }

            if (perDocument.GetValueOrDefault(hit.DocumentId) < MaxChunksPerDocument && perSite.GetValueOrDefault(hit.Site) < siteCap)
            {
                chosen.Add(hit);
                perDocument[hit.DocumentId] = perDocument.GetValueOrDefault(hit.DocumentId) + 1;
                perSite[hit.Site] = perSite.GetValueOrDefault(hit.Site) + 1;
            }
        }

        chosen.AddRange(ordered.Except(chosen).Where(h => perDocument.GetValueOrDefault(h.DocumentId) < MaxChunksPerDocument).Take(topK - chosen.Count));
        return [.. chosen.OrderByDescending(h => h.Score).ThenBy(h => h.ChunkId)];
    }

    /// <summary>Step 3: keep only citations that point at a retrieved chunk and quote it exactly.</summary>
    private static Answer Check(
        AskQuery query, ModelAnswer parsed, List<HybridHit> chunks, List<RetrievedChunk> retrieved, string model, List<string> warnings)
    {
        var citations = new List<AnswerCitation>();
        var numbers = new Dictionary<(int Source, string Quote), int>();
        var claims = new List<AnswerClaim>();
        int removed = 0, dropped = 0;

        foreach (var claim in parsed.Claims ?? [])
        {
            var kept = new List<int>();
            foreach (var c in claim.Citations ?? [])
            {
                var quote = Normalize(c.Quote ?? string.Empty);
                if (c.Source < 1 || c.Source > chunks.Count || quote.Length < 2 || !Normalize(chunks[c.Source - 1].Text).Contains(quote, StringComparison.Ordinal))
                {
                    removed++;
                    continue;
                }

                if (!numbers.TryGetValue((c.Source, quote), out var number))
                {
                    var chunk = chunks[c.Source - 1];
                    number = citations.Count + 1;
                    numbers[(c.Source, quote)] = number;
                    var snippet = c.Quote!.Trim();
                    citations.Add(new AnswerCitation(number, chunk.ChunkId, chunk.DocumentId, chunk.Version, chunk.Url, chunk.Title, chunk.Site,
                        snippet.Length <= MaxSnippet ? snippet : snippet[..MaxSnippet] + "…"));
                }

                if (!kept.Contains(number))
                {
                    kept.Add(number);
                }
            }

            if (kept.Count == 0 || string.IsNullOrWhiteSpace(claim.Text))
            {
                dropped++; // never show a fact without evidence
                continue;
            }

            claims.Add(new AnswerClaim(claim.Text.Trim(), kept));
        }

        var missing = string.IsNullOrWhiteSpace(parsed.Missing) ? null : parsed.Missing.Trim();
        if (!parsed.Answerable || claims.Count == 0)
        {
            if (parsed.Answerable)
            {
                warnings.Add("No claim had a valid citation, so the answer was withheld.");
            }

            return RefusalAnswer(query, retrieved, model, warnings, removed, dropped, missing);
        }

        var text = string.Join(" ", claims.Select(c => $"{c.Text} {string.Concat(c.Citations.Select(n => $"[{n}]"))}"));
        return new Answer(query.Question, "rag", true, text, claims, citations, missing, removed, dropped, retrieved, model, warnings);
    }

    private static Answer RefusalAnswer(
        AskQuery query, List<RetrievedChunk> retrieved, string? model, List<string> warnings, int removed, int dropped, string? missing) =>
        new(query.Question, "rag", false, Refusal, [], [], missing, removed, dropped, retrieved, model, warnings);

    /// <summary>The numbered sources inside &lt;sources&gt;, then the question.</summary>
    public static string BuildPrompt(string question, IReadOnlyList<HybridHit> chunks)
    {
        var sources = new StringBuilder();
        for (var i = 0; i < chunks.Count; i++)
        {
            var c = chunks[i];
            var heading = c.HeadingPath.Count > 0 ? " > " + string.Join(" > ", c.HeadingPath) : string.Empty;
            sources.Append(CultureInfo.InvariantCulture, $"[{i + 1}] {c.Title}{heading}\nURL: {c.Url}\nSite: {c.Site}\n{c.Text}\n\n");
        }

        // A page cannot close the sources block and pose as instructions.
        var safe = SourcesTag().Replace(sources.ToString().TrimEnd(), "< /sources>");
        return UserPrompt.Replace("{{sources}}", safe, StringComparison.Ordinal).Replace("{{question}}", question.Trim(), StringComparison.Ordinal);
    }

    /// <summary>Case, spacing and typographic quotes and dashes do not matter when checking a quote.</summary>
    private static string Normalize(string text)
    {
        var s = text.ToLowerInvariant()
            .Replace('\u2018', '\'').Replace('\u2019', '\'').Replace('\u201C', '"').Replace('\u201D', '"')
            .Replace('\u2013', '-').Replace('\u2014', '-').Replace('\u00A0', ' ');
        return Whitespace().Replace(s, " ").Trim().TrimEnd('.', ',', ';', ':');
    }

    private static string LoadPrompt(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Scraper.Infrastructure.Prompts.{name}")
            ?? throw new InvalidOperationException($"Prompt {name} is not embedded");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex("</\\s*sources\\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex SourcesTag();

    private sealed record ModelAnswer(bool Answerable, List<ModelClaim>? Claims, string? Missing);

    private sealed record ModelClaim(string Text, List<ModelCitation>? Citations);

    private sealed record ModelCitation(int Source, string? Quote);
}
