using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Scraper.Api.Auth;
using Scraper.Data;
using Scraper.Data.Search;
using Scraper.Infrastructure.Sites;

namespace Scraper.Api.Endpoints;

/// <summary>Read-only access to raw pages, cleaned documents, their versions and links, and search.</summary>
public static class DocumentEndpoints
{
    public static void MapDocumentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/pages/{id:guid}/raw", GetRawAsync)
            .RequireAuthorization(Policies.Viewer)
            .WithTags("Pages")
            .WithSummary("Raw HTML and fetch details of the latest fetch of a page")
            .Produces<RawPage>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var docs = app.MapGroup("/documents").WithTags("Documents").RequireAuthorization(Policies.Viewer);

        docs.MapGet("/", ListAsync)
            .WithSummary("Cleaned documents, filterable by site and paginated")
            .Produces<Paged<DocumentSummary>>()
            .ProducesValidationProblem();

        docs.MapGet("/{id:guid}", GetAsync)
            .WithSummary("One cleaned document: structured blocks and site-specific fields")
            .Produces<DocumentDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        docs.MapGet("/{id:guid}/versions", VersionsAsync)
            .WithSummary("Version history of a document (newest first)")
            .Produces<IReadOnlyList<VersionSummary>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        docs.MapGet("/{id:guid}/versions/{version:int}", VersionAsync)
            .WithSummary("The content of one old version")
            .Produces<VersionDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        docs.MapGet("/{id:guid}/links", LinksAsync)
            .WithSummary("Outgoing links of the current version (target URL, link text, target document if crawled)")
            .Produces<IReadOnlyList<LinkInfo>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        app.MapGet("/export", Export)
            .RequireAuthorization(Policies.Viewer)
            .WithTags("Documents")
            .WithSummary("All documents of a site as JSON Lines (one document per line, with its older versions)")
            .Produces<ExportedDocument>(StatusCodes.Status200OK, "application/x-ndjson")
            .ProducesValidationProblem();

        app.MapGet("/search", SearchAsync)
            .RequireAuthorization(Policies.Viewer)
            .WithTags("Search")
            .WithSummary("Full-text keyword search with highlighted snippets (PostgreSQL tsvector or SQL Server FULLTEXT)")
            .Produces<SearchResult>()
            .ProducesValidationProblem();
    }

    private static async Task<IResult> GetRawAsync(Guid id, ScraperDbContext db, CancellationToken ct)
    {
        var page = await db.Pages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);
        var fetch = page is null ? null : await db.PageFetches.AsNoTracking()
            .Where(f => f.PageId == id).OrderByDescending(f => f.FetchedAt).FirstOrDefaultAsync(ct);
        if (page is null || fetch is null)
        {
            return Results.Problem($"Page {id} not found.", statusCode: StatusCodes.Status404NotFound);
        }

        return Results.Ok(new RawPage(
            page.Id, page.Url, page.SiteKey, fetch.StatusCode, fetch.NotModified, fetch.FetchMode, fetch.FetchedAt,
            fetch.DurationMs, page.ETag, page.LastModified, Json.Map(fetch.HeadersJson), fetch.RawHtml,
            fetch.ContentHash, page.IsRemoved, fetch.CrawlId));
    }

    private static async Task<IResult> ListAsync(
        ScraperDbContext db, CancellationToken ct, string? site = null, bool includeRemoved = false, int page = 1, int pageSize = 20)
    {
        var errors = Validation.Paging(page, pageSize);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var query = db.Documents.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(site))
        {
            query = query.Where(d => d.SiteKey == site);
        }

        if (!includeRemoved)
        {
            query = query.Where(d => !d.IsRemoved);
        }

        var total = await query.CountAsync(ct);
        var items = await query.OrderBy(d => d.SiteKey).ThenBy(d => d.Url)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(d => new DocumentSummary(d.Id, d.PageId, d.SiteKey, d.Url, d.Title, d.Version, d.CrawledAt, d.IsRemoved))
            .ToListAsync(ct);

        return Results.Ok(new Paged<DocumentSummary>(items, total, page, pageSize));
    }

    private static async Task<IResult> GetAsync(Guid id, ScraperDbContext db, CancellationToken ct)
    {
        var d = await db.Documents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return d is null
            ? NotFound(id)
            : Results.Ok(new DocumentDetail(d.Id, d.PageId, d.SiteKey, d.Url, d.Title, d.Version, d.ContentHash, d.CrawledAt,
                d.IsRemoved, Json.Blocks(d.BlocksJson), Json.Map(d.FieldsJson)));
    }

    private static async Task<IResult> VersionsAsync(Guid id, ScraperDbContext db, CancellationToken ct)
    {
        if (!await db.Documents.AnyAsync(d => d.Id == id, ct))
        {
            return NotFound(id);
        }

        var versions = await db.DocumentVersions.AsNoTracking()
            .Where(v => v.DocumentId == id)
            .OrderByDescending(v => v.Version)
            .Select(v => new VersionSummary(v.Version, v.Title, v.ContentHash, v.CrawlId, v.CrawledAt))
            .ToListAsync(ct);
        return Results.Ok(versions);
    }

    private static async Task<IResult> VersionAsync(Guid id, int version, ScraperDbContext db, CancellationToken ct)
    {
        var v = await db.DocumentVersions.AsNoTracking().FirstOrDefaultAsync(x => x.DocumentId == id && x.Version == version, ct);
        return v is null
            ? Results.Problem($"Version {version} of document {id} not found.", statusCode: StatusCodes.Status404NotFound)
            : Results.Ok(new VersionDetail(v.Version, v.Title, v.ContentHash, v.CrawlId, v.CrawledAt, Json.Blocks(v.BlocksJson), Json.Map(v.FieldsJson)));
    }

    private static async Task<IResult> LinksAsync(Guid id, ScraperDbContext db, CancellationToken ct)
    {
        var doc = await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
        if (doc is null)
        {
            return NotFound(id);
        }

        var links = await (
                from v in db.DocumentVersions
                where v.DocumentId == id && v.Version == doc.Version
                join l in db.Links on v.Id equals l.DocumentVersionId
                join p in db.Pages on l.TargetUrlHash equals p.UrlHash into pages
                from p in pages.DefaultIfEmpty()
                join t in db.Documents on p.Id equals t.PageId into targets
                from t in targets.DefaultIfEmpty()
                orderby l.Ordinal
                select new LinkInfo(l.TargetUrl, l.Text, t == null ? null : t.Id))
            .AsNoTracking()
            .ToListAsync(ct);
        return Results.Ok(links);
    }

    private static async Task<IResult> SearchAsync(
        ISearchService search, CancellationToken ct, string? q = null, string? site = null, int page = 1, int pageSize = 10)
    {
        var errors = Validation.Paging(page, pageSize);
        if (string.IsNullOrWhiteSpace(q) || q.Length > 200)
        {
            errors["q"] = ["q is required (1-200 characters)"];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var result = await search.SearchAsync(q!.Trim(), string.IsNullOrWhiteSpace(site) ? null : site, page, pageSize, ct);
        return Results.Ok(result);
    }

    /// <summary>
    /// Streams the site's documents in URL order, in batches, so memory use stays flat however
    /// large the site is. Older versions are loaded only for documents that have them.
    /// </summary>
    private static IResult Export(HttpContext http, ScraperDbContext db, SiteCatalog sites, string? site = null, bool includeRemoved = false)
    {
        if (string.IsNullOrWhiteSpace(site) || sites.Find(site) is null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["site"] = ["site is required and must be one of the configured sites (GET /sites)"],
            });
        }

        return Results.Stream(
            async stream =>
            {
                const int batchSize = 200;
                var ct = http.RequestAborted;
                var newline = "\n"u8.ToArray();
                string? lastUrl = null;
                while (true)
                {
                    var query = db.Documents.AsNoTracking().Where(d => d.SiteKey == site);
                    if (!includeRemoved)
                    {
                        query = query.Where(d => !d.IsRemoved);
                    }

                    if (lastUrl is not null)
                    {
                        query = query.Where(d => string.Compare(d.Url, lastUrl) > 0);
                    }

                    var batch = await query.OrderBy(d => d.Url).Take(batchSize).ToListAsync(ct);
                    if (batch.Count == 0)
                    {
                        break;
                    }

                    var withHistory = batch.Where(d => d.Version > 1).Select(d => d.Id).ToList();
                    var history = (await db.DocumentVersions.AsNoTracking()
                            .Where(v => withHistory.Contains(v.DocumentId))
                            .OrderBy(v => v.Version)
                            .ToListAsync(ct))
                        .ToLookup(v => v.DocumentId);

                    foreach (var d in batch)
                    {
                        var previous = history[d.Id]
                            .Where(v => v.Version < d.Version)
                            .Select(v => new VersionDetail(v.Version, v.Title, v.ContentHash, v.CrawlId, v.CrawledAt,
                                Json.Blocks(v.BlocksJson), Json.Map(v.FieldsJson)))
                            .ToList();
                        var line = new ExportedDocument(d.Id, d.Url, d.SiteKey, d.Title, Json.Blocks(d.BlocksJson), Json.Map(d.FieldsJson),
                            d.ContentHash, d.CrawledAt, d.Version, d.IsRemoved, previous);
                        await JsonSerializer.SerializeAsync(stream, line, Json.Export, ct);
                        await stream.WriteAsync(newline, ct);
                    }

                    lastUrl = batch[^1].Url;
                }
            },
            "application/x-ndjson",
            $"{site}.jsonl");
    }

    private static IResult NotFound(Guid id) => Results.Problem($"Document {id} not found.", statusCode: StatusCodes.Status404NotFound);
}
