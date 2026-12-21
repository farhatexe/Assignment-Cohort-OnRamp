using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Scraper.Core.Ai;
using Scraper.Core.Content;
using Scraper.Core.Graph;
using Scraper.Data;
using Scraper.Data.Entities;

namespace Scraper.Infrastructure.Graph;

/// <param name="Outcome">Extracted, Skipped, Retired, or Budget (the spending cap was reached before every record was done).</param>
/// <param name="Called">Records sent to the model.</param>
/// <param name="Cached">Records whose input was extracted before (no call).</param>
public sealed record ExtractResult(string Outcome, int Records, int Called, int Cached, int Accepted, int Rejected, string? Reason = null)
{
    public static ExtractResult Skipped(string reason) => new("Skipped", 0, 0, 0, 0, 0, reason);
}

/// <summary>
/// Extracts the graph facts of one document version (M9), as a queued job on the workers:
///
///   1. Read the page's course records from its stored blocks and selector fields (<see cref="CourseRecords"/>).
///   2. Store the facts the page states structurally (<see cref="RuleFacts"/>): no model.
///   3. For each record that needs it, ask the extraction model (Claude Haiku 5.5, decision D1) for
///      the relations only it can read, with structured output; validate every item against the
///      ontology (<see cref="ExtractionValidator"/>); store accepted facts with their provenance and
///      the rejected ones with their reasons.
///
/// An input that was extracted before (same prompt, model and record text) is never sent again.
/// Calls stop when extraction has cost <see cref="ExtractionOptions.MaxCostUsd"/>.
/// </summary>
public sealed partial class GraphExtractor(
    ScraperDbContext db, IModels models, IOptions<ExtractionOptions> options, ILogger<GraphExtractor> logger)
{
    /// <summary>Changes whenever the rules that read records change, so their facts are written again.</summary>
    public const string RulesVersion = "rules-2"; // rules-2: no placeholder department for pages that name none

    public const string Operation = "extract";
    public const string SmallSetting = "small";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string SystemPrompt = LoadPrompt("extract.system.md");
    private static readonly string UserPrompt = LoadPrompt("extract.user.md");

    /// <summary>The first 12 hex digits of the prompts' hash: a changed prompt never reuses old answers.</summary>
    public static readonly string PromptVersion = Hash(SystemPrompt + "\n" + UserPrompt + "\nontology " + Ontology.Default.Version)[..12];

    public async Task<ExtractResult> ExtractAsync(ExtractJob job, CancellationToken ct)
    {
        var document = await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == job.DocumentId, ct);
        if (document is null)
        {
            return ExtractResult.Skipped("document not found");
        }

        if (document.IsRemoved)
        {
            var retired = await RetireAsync(document.Id, keep: null, ct);
            return new ExtractResult("Retired", 0, 0, 0, 0, 0, $"{retired} extractions retired");
        }

        var ontology = Ontology.Default;
        var blocks = JsonSerializer.Deserialize<List<ContentBlock>>(document.BlocksJson, Json) ?? [];
        var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(document.FieldsJson, Json) ?? [];
        var records = CourseRecords.Read(ontology, document.SiteKey, document.Title, fields, blocks);
        if (records.Count == 0)
        {
            return ExtractResult.Skipped("no course records on this page");
        }

        var chunks = await db.Chunks.AsNoTracking()
            .Where(c => c.DocumentId == document.Id && c.Setting == SmallSetting && c.IsCurrent && c.DocumentVersion == document.Version)
            .OrderBy(c => c.Ordinal)
            .Select(c => new ChunkText(c.Id, c.Text))
            .ToListAsync(ct);
        if (chunks.Count == 0)
        {
            // Provenance points at chunks: extraction waits for the index job of this version (retried with backoff).
            throw new InvalidOperationException($"v{document.Version} is not indexed yet (no current '{SmallSetting}' chunks)");
        }

        if (job.Courses is null)
        {
            // A course that is no longer on the page keeps no current facts.
            await RetireAsync(document.Id, keep: [.. records.Select(r => r.Key)], ct);
        }
        else
        {
            records = [.. records.Where(r => job.Courses.Contains(r.Key, StringComparer.Ordinal))];
        }

        var chat = job.Model is null ? models.Chat(ModelRole.Extraction) : models.Chat(ModelRole.Extraction, job.Model);
        var context = new Context(document, chunks.Select(c => c with { Normalized = ExtractionValidator.Normalize(c.Text) }).ToList(), chat, ModelName(chat));
        await RelinkAsync(context, records, ct);
        int called = 0, cached = 0, accepted = 0, rejected = 0;
        foreach (var record in records)
        {
            await WriteRulesAsync(context, record, ontology, ct);
            if (!record.NeedsModel)
            {
                continue;
            }

            var outcome = await ExtractRecordAsync(context, record, ontology, ct);
            if (outcome is null)
            {
                return new ExtractResult("Budget", records.Count, called, cached, accepted, rejected,
                    $"extraction has cost {options.Value.MaxCostUsd} USD (Extraction__MaxCostUsd); the remaining records wait for a later POST /graph/extract");
            }

            called += outcome.Value.Called ? 1 : 0;
            cached += outcome.Value.Cached ? 1 : 0;
            accepted += outcome.Value.Accepted;
            rejected += outcome.Value.Rejected;
        }

        return new ExtractResult("Extracted", records.Count, called, cached, accepted, rejected);
    }

    /// <summary>
    /// Points the provenance of a page's current facts at its current chunks. A page indexed again
    /// without a new version (a forced re-index after a chunking change) gets new chunks, and facts
    /// written before still name the old ones, which retrieval never shows. No model call: each fact's
    /// supporting text is found again in the new chunks. Runs after every index job and every extract job.
    /// </summary>
    /// <returns>The facts re-linked (0 when all were current).</returns>
    public async Task<int> RelinkAsync(Guid documentId, CancellationToken ct)
    {
        var document = await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (document is null || document.IsRemoved || Ontology.Default.InstitutionForSite(document.SiteKey) is null)
        {
            return 0;
        }

        var chunks = await db.Chunks.AsNoTracking()
            .Where(c => c.DocumentId == document.Id && c.Setting == SmallSetting && c.IsCurrent && c.DocumentVersion == document.Version)
            .OrderBy(c => c.Ordinal)
            .Select(c => new ChunkText(c.Id, c.Text))
            .ToListAsync(ct);
        if (chunks.Count == 0)
        {
            return 0;
        }

        var blocks = JsonSerializer.Deserialize<List<ContentBlock>>(document.BlocksJson, Json) ?? [];
        var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(document.FieldsJson, Json) ?? [];
        var records = CourseRecords.Read(Ontology.Default, document.SiteKey, document.Title, fields, blocks);
        var context = new Context(document, chunks.Select(c => c with { Normalized = ExtractionValidator.Normalize(c.Text) }).ToList(), null!, string.Empty);
        return await RelinkAsync(context, records, ct);
    }

    private async Task<int> RelinkAsync(Context context, IReadOnlyList<CourseRecord> records, CancellationToken ct)
    {
        var current = context.Chunks.Select(c => c.Id).ToList();
        var stale = await db.GraphExtractions
            .Where(e => e.DocumentId == context.Document.Id && e.IsCurrent && (e.ChunkId == null || !current.Contains(e.ChunkId.Value)))
            .ToListAsync(ct);
        if (stale.Count == 0)
        {
            return 0;
        }

        var byKey = records.GroupBy(r => r.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var ids = stale.Select(e => e.Id).ToList();
        var facts = await db.ExtractedFacts.Where(f => ids.Contains(f.ExtractionId)).ToListAsync(ct);
        foreach (var extraction in stale)
        {
            var start = byKey.TryGetValue(extraction.CourseKey, out var record)
                ? ChunkFor(context, record.Header) ?? ChunkFor(context, record.Text.Split('\n')[0]) ?? context.Chunks[0].Id
                : context.Chunks[0].Id;
            extraction.ChunkId = start;
            foreach (var fact in facts.Where(f => f.ExtractionId == extraction.Id))
            {
                fact.ChunkId = (fact.Span is null ? null : ChunkFor(context, fact.Span)) ?? start;
            }
        }

        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        logger.LogInformation("{Url}: provenance of {Facts} facts re-linked to the current chunks", context.Document.Url, facts.Count);
        return facts.Count;
    }

    /// <summary>The page's structural facts, written once per document version and rules version.</summary>
    private async Task WriteRulesAsync(Context context, CourseRecord record, Ontology ontology, CancellationToken ct)
    {
        var document = context.Document;
        var exists = await db.GraphExtractions.AnyAsync(e => e.DocumentId == document.Id && e.CourseKey == record.Key
            && e.Model == GraphExtraction.RulesModel && e.IsCurrent && e.DocumentVersion == document.Version && e.PromptVersion == RulesVersion, ct);
        if (exists)
        {
            return;
        }

        var facts = RuleFacts.For(record, ontology, document.Url);
        await StoreAsync(context, record, GraphExtraction.RulesModel, RulesVersion, Hash(RulesVersion + "\n" + record.Text), "Rules",
            facts, [], output: null, fromCache: false, ct);
    }

    /// <returns>null when the spending cap is reached; otherwise what happened to the record.</returns>
    private async Task<(bool Called, bool Cached, int Accepted, int Rejected)?> ExtractRecordAsync(
        Context context, CourseRecord record, Ontology ontology, CancellationToken ct)
    {
        var document = context.Document;
        var model = context.Model;
        var prompt = BuildPrompt(record, ontology);
        var inputHash = Hash($"{PromptVersion}\n{prompt}");

        var done = await db.GraphExtractions.AnyAsync(e => e.DocumentId == document.Id && e.CourseKey == record.Key && e.Model == model
            && e.IsCurrent && e.DocumentVersion == document.Version && e.InputHash == inputHash, ct);
        if (done)
        {
            return (false, false, 0, 0);
        }

        // The same input extracted before (another version, another page listing the same course): reuse its answer.
        var previous = await db.GraphExtractions.AsNoTracking()
            .Where(e => e.InputHash == inputHash && e.Model == model && e.PromptVersion == PromptVersion && e.Output != null
                && (e.Status == "Accepted" || e.Status == "Partial"))
            .OrderByDescending(e => e.Id)
            .Select(e => e.Output)
            .FirstOrDefaultAsync(ct);

        string status;
        string? output;
        if (previous is not null)
        {
            output = previous;
            status = string.Empty;
        }
        else
        {
            if (await SpentAsync(ct) >= options.Value.MaxCostUsd)
            {
                logger.LogWarning("Extraction stopped: the spending cap of {Cap} USD is reached", options.Value.MaxCostUsd);
                return null;
            }

            var response = await context.Chat.CompleteAsync(
                new ChatRequest(SystemPrompt, prompt, Operation)
                {
                    JsonSchema = ExtractionValidator.Schema,
                    MaxTokens = options.Value.MaxTokens,
                    CacheSystem = true,
                },
                ct);
            output = response.Text;
            status = response.Refused ? "Refused" : response.Truncated ? "Invalid" : string.Empty;
        }

        var result = status.Length == 0 ? ExtractionValidator.Validate(output, record, ontology) : new ExtractionResult(false, [], [], status == "Refused" ? "the model refused" : "the answer was cut off (max tokens)");
        if (status.Length == 0)
        {
            status = !result.Parsed ? "Invalid" : result.Rejected.Count == 0 ? "Accepted" : "Partial";
        }

        var rejections = result.Error is null ? result.Rejected : [new Rejection(Short(output), result.Error), .. result.Rejected];
        if (rejections.Count > 0)
        {
            logger.LogInformation("{Course} ({Model}): {Rejected} item(s) rejected: {Reasons}", record.Key, model, rejections.Count,
                string.Join("; ", rejections.Select(r => r.Reason).Distinct().Take(5)));
        }

        await StoreAsync(context, record, model, PromptVersion, inputHash, status, result.Facts, rejections, output, previous is not null, ct);
        return (previous is null, previous is not null, result.Facts.Count, rejections.Count);
    }

    /// <summary>Replaces the record's current extraction by this model with a new one and its facts, in one transaction.</summary>
    private async Task StoreAsync(
        Context context, CourseRecord record, string model, string promptVersion, string inputHash, string status,
        IReadOnlyList<GraphFact> facts, IReadOnlyList<Rejection> rejections, string? output, bool fromCache, CancellationToken ct)
    {
        var document = context.Document;
        var start = ChunkFor(context, record.Header) ?? ChunkFor(context, record.Text.Split('\n')[0]) ?? context.Chunks[0].Id;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({$"extract:{document.Id:N}"}, 0))", ct);

            var now = DateTimeOffset.UtcNow;
            var old = db.GraphExtractions.Where(e => e.DocumentId == document.Id && e.CourseKey == record.Key && e.Model == model && e.IsCurrent);
            await db.ExtractedFacts.Where(f => old.Any(e => e.Id == f.ExtractionId))
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.IsCurrent, false), ct);
            await old.ExecuteUpdateAsync(s => s.SetProperty(e => e.IsCurrent, false).SetProperty(e => e.RetiredAt, now), ct);

            var extraction = new GraphExtraction
            {
                DocumentId = document.Id,
                DocumentVersion = document.Version,
                SiteKey = document.SiteKey,
                Url = document.Url,
                CourseKey = record.Key,
                ChunkId = start,
                InputHash = inputHash,
                Model = model,
                PromptVersion = promptVersion,
                Status = status,
                Accepted = facts.Count,
                Rejected = rejections.Count,
                RejectionsJson = rejections.Count == 0 ? null : JsonSerializer.Serialize(rejections, Json),
                Output = output,
                FromCache = fromCache,
                IsCurrent = true,
                CreatedAt = now,
            };
            db.GraphExtractions.Add(extraction);
            await db.SaveChangesAsync(ct);

            db.ExtractedFacts.AddRange(facts.Select(f => new ExtractedFact
            {
                ExtractionId = extraction.Id,
                DocumentId = document.Id,
                DocumentVersion = document.Version,
                Url = document.Url,
                ChunkId = (f.Span is null ? null : ChunkFor(context, f.Span)) ?? start,
                Kind = f.Kind,
                Type = f.Type,
                FromKey = f.From,
                ToKey = f.To,
                PropertiesJson = JsonSerializer.Serialize(f.Properties, Json),
                Span = f.Span,
                Source = f.Source,
                Model = model,
                IsCurrent = true,
                CreatedAt = now,
            }));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        });
    }

    /// <summary>Retires current extractions of a document, except those of the courses in <paramref name="keep"/>.</summary>
    private async Task<int> RetireAsync(Guid documentId, IReadOnlyList<string>? keep, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var old = db.GraphExtractions.Where(e => e.DocumentId == documentId && e.IsCurrent && (keep == null || !keep.Contains(e.CourseKey)));
        await db.ExtractedFacts.Where(f => old.Any(e => e.Id == f.ExtractionId))
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.IsCurrent, false), ct);
        return await old.ExecuteUpdateAsync(s => s.SetProperty(e => e.IsCurrent, false).SetProperty(e => e.RetiredAt, now), ct);
    }

    /// <summary>What extraction calls have cost so far, in US dollars (from the usage log).</summary>
    public async Task<decimal> SpentAsync(CancellationToken ct) =>
        await db.ModelCalls.Where(m => m.Role == nameof(ModelRole.Extraction)).SumAsync(m => m.CostUsd ?? 0m, ct);

    /// <summary>The user message for one record. The record cannot close its tag and pose as instructions.</summary>
    public static string BuildPrompt(CourseRecord record, Ontology ontology) => UserPrompt
        .Replace("{{institution}}", ontology.Institutions[record.Institution].Name, StringComparison.Ordinal)
        .Replace("{{code}}", record.Code, StringComparison.Ordinal)
        .Replace("{{title}}", record.Title, StringComparison.Ordinal)
        .Replace("{{text}}", RecordTag().Replace(record.Text, "< /record>"), StringComparison.Ordinal);

    /// <summary>
    /// The name extractions are stored under. The fake model (no API key) answers with empty lists under
    /// the configured model's name, so its rows are marked "fake:": a real run never reuses them as cached answers.
    /// </summary>
    public static string ModelName(IChatModel chat) =>
        string.Equals(chat.Provider, "Fake", StringComparison.OrdinalIgnoreCase) ? $"fake:{chat.Model}" : chat.Model;

    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The first small chunk that contains the text (normalized), for provenance.</summary>
    private static long? ChunkFor(Context context, string text)
    {
        var needle = ExtractionValidator.Normalize(text);
        return needle.Length == 0 ? null : context.Chunks.FirstOrDefault(c => c.Normalized!.Contains(needle, StringComparison.Ordinal))?.Id;
    }

    private static string Short(string text) => text.Length > 300 ? text[..300] + "…" : text;

    private static string LoadPrompt(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Scraper.Infrastructure.Prompts.{name}")
            ?? throw new InvalidOperationException($"Prompt {name} is not embedded");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"</\s*record\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex RecordTag();

    private sealed record ChunkText(long Id, string Text)
    {
        public string? Normalized { get; init; }
    }

    private sealed record Context(Document Document, IReadOnlyList<ChunkText> Chunks, IChatModel Chat, string Model);
}
