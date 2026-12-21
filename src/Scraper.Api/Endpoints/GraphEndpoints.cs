using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Scraper.Api.Auth;
using Scraper.Core.Ai;
using Scraper.Core.Content;
using Scraper.Core.Graph;
using Scraper.Data;
using Scraper.Data.Entities;
using Scraper.Infrastructure.Ai;
using Scraper.Infrastructure.Graph;
using Scraper.Infrastructure.Queue;

namespace Scraper.Api.Endpoints;

/// <summary>
/// Phase 2 graph extraction (M9): queue it, follow it, read what it found, and compare two models on
/// the same records (the 50-record test of decision D1). PostgreSQL only. The API only queues jobs:
/// every model call runs on the workers.
///
/// The graph (M11): its build status, a rebuild (database work only, no model call), the merges of
/// entity resolution, node search, and a node's neighborhood walked with WITH RECURSIVE.
/// </summary>
public static class GraphEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapGraphEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/graph").WithTags("Graph");

        group.MapPost("/extract", QueueAsync).RequireAuthorization(Policies.Admin)
            .WithSummary("Queue graph extraction for every indexed catalog page (optionally one site), or for a fixed sample of course records (sample=50). Records already extracted with the same input are not sent again")
            .Produces<ExtractQueuedResponse>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        group.MapGet("/extract/status", StatusAsync).RequireAuthorization(Policies.Admin)
            .WithSummary("Extraction progress per site and model, facts stored, cost so far against the cap, queue")
            .Produces<ExtractStatusResponse>()
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        group.MapGet("/extractions", ListAsync).RequireAuthorization(Policies.Viewer)
            .WithSummary("Current extractions with their facts, provenance and rejected items (filter by course, model, status, site)")
            .Produces<ExtractionListResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        group.MapGet("/extract/compare", CompareAsync).RequireAuthorization(Policies.Admin)
            .WithSummary("Compare two models on the course records both extracted: relations found by both, by one only, rejected items and cost")
            .Produces<ExtractCompareResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        group.MapGet("/status", GraphStatusAsync).RequireAuthorization(Policies.Viewer)
            .WithSummary("The graph: last build, nodes and edges per type, merges per rule")
            .Produces<GraphStatusResponse>()
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        group.MapPost("/build", BuildAsync).RequireAuthorization(Policies.Admin)
            .WithSummary("Rebuild the graph tables from the current facts now (the workers also do it when facts change). force=true rebuilds even if nothing changed")
            .Produces<GraphBuildResult>()
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        group.MapGet("/merges", MergesAsync).RequireAuthorization(Policies.Viewer)
            .WithSummary("Entity-resolution merges with the rule that made each; sample=20 gives the fixed hand-check sample")
            .Produces<GraphMergesResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        group.MapGet("/nodes", SearchAsync).RequireAuthorization(Policies.Viewer)
            .WithSummary("Find nodes by code, name or alias (exact matches first)")
            .Produces<GraphSearchResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        group.MapGet("/nodes/{id}/neighbors", NeighborsAsync).RequireAuthorization(Policies.Viewer)
            .WithSummary("A node's neighborhood to the given depth (1-4), with every edge's source pages. types=REQUIRES,EXCLUDES limits the edges followed; direction=out|in|both")
            .Produces<Subgraph>()
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status501NotImplemented);
    }

    private static async Task<IResult> GraphStatusAsync(ScraperDbContext db, IConfiguration config, GraphBuilder builder, CancellationToken ct)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        var last = await db.GraphBuilds.AsNoTracking().OrderByDescending(b => b.Id).FirstOrDefaultAsync(ct);
        var nodes = await db.GraphNodes.AsNoTracking().GroupBy(n => n.Type).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var stubs = await db.GraphNodes.CountAsync(n => !n.Crawled, ct);
        var edges = await db.GraphEdges.AsNoTracking().GroupBy(e => e.Type).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var merges = await db.GraphMerges.AsNoTracking().GroupBy(m => m.Rule).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        return Results.Ok(new GraphStatusResponse(
            builder.Model,
            last is null ? null : new GraphBuildInfo(last.Id, last.StartedAt, last.FinishedAt, last.Model, last.Facts, last.Nodes, last.Edges, last.Merges, last.Problems, last.Error),
            nodes.OrderBy(n => n.Key, StringComparer.Ordinal).ToDictionary(n => n.Key, n => n.Count, StringComparer.Ordinal),
            stubs,
            edges.OrderBy(e => e.Key, StringComparer.Ordinal).ToDictionary(e => e.Key, e => e.Count, StringComparer.Ordinal),
            await db.GraphEvidence.CountAsync(ct),
            merges.OrderBy(m => m.Key, StringComparer.Ordinal).ToDictionary(m => m.Key, m => m.Count, StringComparer.Ordinal)));
    }

    private static async Task<IResult> BuildAsync(IConfiguration config, GraphBuilder builder, CancellationToken ct, bool force = false)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        return Results.Ok(await builder.BuildAsync(force, ct));
    }

    private static async Task<IResult> MergesAsync(
        ScraperDbContext db, IConfiguration config, CancellationToken ct, string? rule = null, int? sample = null, int limit = 50)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        if (sample is < 1 or > 100 || limit is < 1 or > 500)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["sample"] = ["sample: 1 to 100; limit: 1 to 500."] });
        }

        var query = db.GraphMerges.AsNoTracking();
        query = rule is null ? query : query.Where(m => m.Rule == rule);
        var rows = await (sample is null ? query.OrderBy(m => m.NodeKey).Take(limit) : query).ToListAsync(ct);
        var merges = rows.Select(m => new Merge(
            m.NodeKey, string.Empty, m.Rule,
            JsonSerializer.Deserialize<List<string>>(m.FormsJson, Json) ?? [],
            JsonSerializer.Deserialize<List<string>>(m.PagesJson, Json) ?? [],
            JsonSerializer.Deserialize<List<string>>(m.SpansJson, Json) ?? []));
        var picked = sample is null ? merges.ToList() : EntityResolver.SampleMerges(merges, sample.Value);
        var items = picked.Select(m => new GraphMergeItem(m.Key, m.Rule, m.Forms, m.Pages.Count, [.. m.Pages.Take(5)], m.Spans)).ToList();
        return Results.Ok(new GraphMergesResponse(await query.CountAsync(ct), items));
    }

    private static async Task<IResult> SearchAsync(IConfiguration config, GraphQueries graph, string q, CancellationToken ct, int limit = 20)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        if (string.IsNullOrWhiteSpace(q) || q.Length > 200 || limit is < 1 or > 100)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["q"] = ["q: 1 to 200 characters; limit: 1 to 100."] });
        }

        var nodes = await graph.FindAsync(q, limit, ct);
        return Results.Ok(new GraphSearchResponse(nodes.Count, nodes));
    }

    private static async Task<IResult> NeighborsAsync(
        IConfiguration config, GraphQueries graph, string id, CancellationToken ct,
        int depth = 1, string? types = null, string direction = "both", int limit = 200)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        var typeList = (types ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var errors = new Dictionary<string, string[]>();
        if (depth is < 1 or > GraphQueries.MaxDepth)
        {
            errors["depth"] = [$"Between 1 and {GraphQueries.MaxDepth}."];
        }

        if (typeList.FirstOrDefault(t => !Ontology.Default.EdgeTypes.ContainsKey(t)) is { } unknown)
        {
            errors["types"] = [$"'{unknown}' is not an edge type: {string.Join(", ", Ontology.Default.EdgeTypes.Keys)}."];
        }

        if (!GraphQueries.Directions.Contains(direction))
        {
            errors["direction"] = ["out, in or both."];
        }

        if (limit is < 1 or > GraphQueries.MaxNodes)
        {
            errors["limit"] = [$"Between 1 and {GraphQueries.MaxNodes}."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var subgraph = await graph.NeighborsAsync(id, depth, typeList, direction, limit, ct);
        return subgraph is null ? Results.NotFound() : Results.Ok(subgraph);
    }

    private static async Task<IResult> QueueAsync(
        ScraperDbContext db, IConfiguration config, IOptions<ExtractionOptions> extraction, IOptions<AiOptions> ai,
        IExtractPublisher publisher, CancellationToken ct, string? site = null, string? model = null, int? sample = null)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        if (!extraction.Value.Enabled)
        {
            return Results.Problem("Extraction is off. Set Extraction__Enabled=true on the API and the workers (it calls a paid model).",
                statusCode: StatusCodes.Status409Conflict, title: "Extraction is off");
        }

        var ontology = Ontology.Default;
        var errors = new Dictionary<string, string[]>();
        var sites = ontology.Institutions.Values.Select(i => i.Site).ToList();
        if (site is not null && !sites.Contains(site, StringComparer.Ordinal))
        {
            errors["site"] = [$"Not a catalog of the graph. Use one of: {string.Join(", ", sites)}."];
        }

        if (model is not null && string.Equals(ai.Value.Chat.Provider, "Claude", StringComparison.OrdinalIgnoreCase) && !ai.Value.Prices.ContainsKey(model))
        {
            errors["model"] = [$"No price is configured for '{model}' (Ai__Prices__...), so its cost could not be capped. Priced: {string.Join(", ", ai.Value.Prices.Keys)}."];
        }

        if (sample is < 1 or > 200)
        {
            errors["sample"] = ["Between 1 and 200 records."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var wanted = site is null ? sites : [site];
        var documents = await (from d in db.Documents.AsNoTracking()
                               where !d.IsRemoved && wanted.Contains(d.SiteKey)
                               select new
                               {
                                   d.Id,
                                   d.Version,
                                   d.SiteKey,
                                   d.Url,
                                   d.Title,
                                   d.BlocksJson,
                                   d.FieldsJson,
                                   Indexed = db.DocumentIndexes.Any(i => i.DocumentId == d.Id && i.Setting == GraphExtractor.SmallSetting && i.Version >= d.Version),
                                   CrawlId = db.DocumentVersions.Where(v => v.DocumentId == d.Id && v.Version == d.Version).Select(v => v.CrawlId).FirstOrDefault(),
                               })
                               .OrderBy(d => d.SiteKey).ThenBy(d => d.Url)
                               .ToListAsync(ct);
        var indexed = documents.Where(d => d.Indexed).ToList();
        var jobs = new List<ExtractJob>();
        var courses = 0;
        if (sample is { } size)
        {
            // A fixed sample (the same every time): mostly CSU prerequisite logic, some Toronto, as decision D1 says.
            var records = indexed
                .SelectMany(d => CourseRecords.Read(ontology, d.SiteKey, d.Title,
                        JsonSerializer.Deserialize<Dictionary<string, string>>(d.FieldsJson, Json) ?? [],
                        JsonSerializer.Deserialize<List<ContentBlock>>(d.BlocksJson, Json) ?? [])
                    .Where(r => r.NeedsModel && HasRequirement(r))
                    .Select(r => (Doc: d, Record: r)))
                .OrderBy(x => GraphExtractor.Hash(x.Record.Key), StringComparer.Ordinal)
                .ToList();
            var toronto = Math.Max(1, size / 5);
            var picked = records.Where(x => x.Record.Institution == "csu").Take(size - toronto)
                .Concat(records.Where(x => x.Record.Institution == "uoft").Take(toronto))
                .ToList();
            courses = picked.Count;
            jobs.AddRange(picked.GroupBy(x => x.Doc.Id).Select(g =>
            {
                var d = g.First().Doc;
                return new ExtractJob(d.Id, d.Version, d.CrawlId, d.SiteKey, d.Url, model, [.. g.Select(x => x.Record.Key)]);
            }));
        }
        else
        {
            jobs.AddRange(indexed.Select(d => new ExtractJob(d.Id, d.Version, d.CrawlId, d.SiteKey, d.Url, model)));
        }

        foreach (var job in jobs)
        {
            await publisher.PublishAsync(job, ct: ct);
        }

        return Results.Accepted("/graph/extract/status", new ExtractQueuedResponse(jobs.Count, courses, documents.Count - indexed.Count, model));
    }

    /// <summary>A record whose requirements a model must read: CSU "Prerequisite:" other than "None", or a Toronto requirement section.</summary>
    private static bool HasRequirement(CourseRecord r) => r.Sections.Any(s =>
        s.Label is "Prerequisite" or "Corequisite" or "Recommended Preparation" && !s.Text.StartsWith("None", StringComparison.OrdinalIgnoreCase));

    private static async Task<IResult> StatusAsync(
        ScraperDbContext db, IConfiguration config, IOptions<ExtractionOptions> extraction, IModels models, ExtractQueue queue,
        GraphExtractor extractor, CancellationToken ct)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        var rows = await db.GraphExtractions.AsNoTracking().Where(e => e.IsCurrent)
            .GroupBy(e => new { e.SiteKey, e.Model, e.Status })
            .Select(g => new { g.Key.SiteKey, g.Key.Model, g.Key.Status, Count = g.Count(), Accepted = g.Sum(e => e.Accepted), Rejected = g.Sum(e => e.Rejected), Cached = g.Count(e => e.FromCache) })
            .ToListAsync(ct);
        var sites = rows.GroupBy(r => new { r.SiteKey, r.Model })
            .Select(g => new ExtractStatusRow(
                g.Key.SiteKey,
                g.Key.Model,
                g.Sum(r => r.Count),
                g.ToDictionary(r => r.Status, r => r.Count, StringComparer.Ordinal),
                g.Sum(r => r.Accepted),
                g.Sum(r => r.Rejected),
                g.Sum(r => r.Cached)))
            .OrderBy(r => r.Site, StringComparer.Ordinal).ThenBy(r => r.Model, StringComparer.Ordinal)
            .ToList();

        QueueInfo? queueInfo = null;
        try
        {
            var s = await queue.GetStatsAsync(ct);
            queueInfo = new QueueInfo(s.Ready, s.Retrying, s.Poison, s.Consumers, s.Total);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // the queue is unreachable: report the database side only
        }

        string? model = null;
        try
        {
            model = models.Chat(ModelRole.Extraction).Model;
        }
        catch (InvalidOperationException)
        {
            // no extraction model configured
        }

        return Results.Ok(new ExtractStatusResponse(
            extraction.Value.Enabled, model, GraphExtractor.PromptVersion, await extractor.SpentAsync(ct), extraction.Value.MaxCostUsd,
            await db.ExtractedFacts.CountAsync(f => f.IsCurrent, ct), queueInfo, sites));
    }

    private static async Task<IResult> ListAsync(
        ScraperDbContext db, IConfiguration config, CancellationToken ct,
        string? course = null, string? model = null, string? status = null, string? site = null, int limit = 20)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        if (limit is < 1 or > 200)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["limit"] = ["Between 1 and 200."] });
        }

        var query = db.GraphExtractions.AsNoTracking().Where(e => e.IsCurrent);
        query = course is null ? query : query.Where(e => e.CourseKey == course);
        query = model is null ? query : query.Where(e => e.Model == model);
        query = status is null ? query : query.Where(e => e.Status == status);
        query = site is null ? query : query.Where(e => e.SiteKey == site);
        var extractions = await query.OrderBy(e => e.CourseKey).ThenBy(e => e.Model).Take(limit).ToListAsync(ct);
        var ids = extractions.Select(e => e.Id).ToList();
        var facts = (await db.ExtractedFacts.AsNoTracking().Where(f => ids.Contains(f.ExtractionId)).OrderBy(f => f.Id).ToListAsync(ct))
            .ToLookup(f => f.ExtractionId);

        var items = extractions.Select(e => new ExtractionItem(
            e.CourseKey, e.Model, e.Status, e.Url, e.DocumentVersion, e.ChunkId, e.PromptVersion, e.FromCache, e.CreatedAt,
            [.. facts[e.Id].Select(f => new FactItem(f.Kind, f.Type, f.FromKey, f.ToKey,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(f.PropertiesJson, Json) ?? [], f.Span, f.Source, f.ChunkId))],
            e.RejectionsJson is null ? [] : JsonSerializer.Deserialize<List<Rejection>>(e.RejectionsJson, Json) ?? []))
            .ToList();
        return Results.Ok(new ExtractionListResponse(items.Count, items));
    }

    private static async Task<IResult> CompareAsync(ScraperDbContext db, IConfiguration config, string a, string b, CancellationToken ct)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b) || a == b)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["a"] = ["Give two different models: a and b."] });
        }

        var extractions = await db.GraphExtractions.AsNoTracking()
            .Where(e => e.IsCurrent && (e.Model == a || e.Model == b))
            .Select(e => new { e.Id, e.CourseKey, e.Model, e.Status, e.Rejected })
            .ToListAsync(ct);
        var both = extractions.GroupBy(e => e.CourseKey).Where(g => g.Any(e => e.Model == a) && g.Any(e => e.Model == b)).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var ids = extractions.Where(e => both.Contains(e.CourseKey)).Select(e => e.Id).ToList();
        var facts = await db.ExtractedFacts.AsNoTracking().Where(f => ids.Contains(f.ExtractionId))
            .Select(f => new { f.FromKey, f.Model, f.Type, f.ToKey, f.PropertiesJson })
            .ToListAsync(ct);

        var courses = new List<CompareCourse>();
        int relationsA = 0, relationsB = 0, sameRelation = 0, sameExactly = 0;
        foreach (var course in both.Order(StringComparer.Ordinal))
        {
            var fa = facts.Where(f => f.FromKey == course && f.Model == a).ToList();
            var fb = facts.Where(f => f.FromKey == course && f.Model == b).ToList();
            var ra = fa.Select(f => Relation(f.Type, f.ToKey, f.PropertiesJson)).ToHashSet(StringComparer.Ordinal);
            var rb = fb.Select(f => Relation(f.Type, f.ToKey, f.PropertiesJson)).ToHashSet(StringComparer.Ordinal);
            var ea = fa.Select(f => $"{f.Type}|{f.ToKey}|{f.PropertiesJson}").ToHashSet(StringComparer.Ordinal);
            var eb = fb.Select(f => $"{f.Type}|{f.ToKey}|{f.PropertiesJson}").ToHashSet(StringComparer.Ordinal);
            relationsA += ra.Count;
            relationsB += rb.Count;
            sameRelation += ra.Intersect(rb).Count();
            sameExactly += ea.Intersect(eb).Count();
            courses.Add(new CompareCourse(course, [.. ra.Intersect(rb).Order(StringComparer.Ordinal)], [.. ra.Except(rb).Order(StringComparer.Ordinal)], [.. rb.Except(ra).Order(StringComparer.Ordinal)]));
        }

        ModelSide Side(string model)
        {
            var mine = extractions.Where(e => e.Model == model && both.Contains(e.CourseKey)).ToList();
            return new ModelSide(model, mine.Count, mine.Count(e => e.Status == "Invalid"), mine.Sum(e => e.Rejected),
                model == a ? relationsA : relationsB);
        }

        var costs = await db.ModelCalls.AsNoTracking()
            .Where(m => m.Role == nameof(ModelRole.Extraction) && (m.Model == a || m.Model == b))
            .GroupBy(m => m.Model)
            .Select(g => new { Model = g.Key, Cost = g.Sum(m => m.CostUsd ?? 0m), Calls = g.Count() })
            .ToListAsync(ct);
        var union = relationsA + relationsB - sameRelation;
        return Results.Ok(new ExtractCompareResponse(
            both.Count,
            Side(a),
            Side(b),
            sameRelation,
            sameExactly,
            union == 0 ? 1 : Math.Round(sameRelation / (double)union, 3),
            costs.ToDictionary(c => c.Model, c => new ModelCost(c.Calls, c.Cost), StringComparer.Ordinal),
            courses));
    }

    /// <summary>A relation regardless of its finer properties: type, target and, for REQUIRES, the kind.</summary>
    private static string Relation(string type, string? to, string propertiesJson)
    {
        var kind = type == "REQUIRES" && JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(propertiesJson, Json) is { } p
            && p.TryGetValue("kind", out var k) ? $" ({k.GetString()})" : string.Empty;
        return $"{type} {to}{kind}";
    }
}
