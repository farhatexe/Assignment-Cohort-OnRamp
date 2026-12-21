using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Scraper.Core.Content;
using Scraper.Core.Validation;
using Scraper.Data.Entities;

namespace Scraper.Data;

/// <summary>Everything a worker learned from fetching one URL.</summary>
public sealed record FetchOutcome(
    Guid CrawlId,
    string SiteKey,
    string Url,
    string UrlHash,
    int StatusCode,
    bool NotModified,
    string FetchMode,
    DateTimeOffset FetchedAt,
    int DurationMs,
    IReadOnlyDictionary<string, string> Headers,
    string? RawHtml,
    string? ETag,
    string? LastModified,
    CleanedPage? Cleaned,
    int Attempt = 1);

/// <param name="DocumentId">Set when this call stored a new version (the document it belongs to).</param>
public sealed record SaveResult(ChangeKind Change, int Version, IReadOnlyList<string> ValidationErrors, Guid? DocumentId = null)
{
    public bool Rejected => ValidationErrors.Count > 0;
}

/// <summary>
/// All writes made by workers. Every method is idempotent: running the same job twice
/// (at-least-once delivery, a killed worker, a redelivered message) leaves the database
/// exactly as running it once. Unique keys do the heavy lifting; a unique-key violation
/// means "someone already did this", not an error.
/// </summary>
public sealed class CrawlStore(ScraperDbContext db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<Crawl> StartCrawlAsync(string siteKey, string mode, int maxPages, int maxDepth, string? user, CancellationToken ct)
    {
        var crawl = new Crawl
        {
            Id = Guid.CreateVersion7(),
            SiteKey = siteKey,
            Mode = mode,
            MaxPages = maxPages,
            MaxDepth = maxDepth,
            RequestedBy = user,
            StartedAt = DateTimeOffset.UtcNow,
        };
        db.Crawls.Add(crawl);
        await db.SaveChangesAsync(ct);
        return crawl;
    }

    /// <summary>Registers a URL in a crawl. Returns false when it was already registered.</summary>
    public async Task<bool> TryAddTaskAsync(Guid crawlId, string url, string urlHash, int depth, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        db.CrawlTasks.Add(new CrawlTask { CrawlId = crawlId, Url = url, UrlHash = urlHash, Depth = depth, CreatedAt = now, UpdatedAt = now });
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (DatabaseSetup.IsUniqueViolation(ex))
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    public Task<CrawlTask?> GetTaskAsync(Guid crawlId, string urlHash, CancellationToken ct) =>
        db.CrawlTasks.AsNoTracking().FirstOrDefaultAsync(t => t.CrawlId == crawlId && t.UrlHash == urlHash, ct);

    public Task<Page?> GetPageAsync(string urlHash, CancellationToken ct) =>
        db.Pages.AsNoTracking().FirstOrDefaultAsync(p => p.UrlHash == urlHash, ct);

    /// <summary>Links of the latest stored version of a page (used when the server answers 304).</summary>
    public async Task<IReadOnlyList<string>> GetLatestLinksAsync(string urlHash, CancellationToken ct)
    {
        var latestVersionId = await (
                from p in db.Pages
                join d in db.Documents on p.Id equals d.PageId
                join v in db.DocumentVersions on d.Id equals v.DocumentId
                where p.UrlHash == urlHash && v.Version == d.Version
                select (long?)v.Id)
            .FirstOrDefaultAsync(ct);

        return latestVersionId is null
            ? []
            : await db.Links.Where(l => l.DocumentVersionId == latestVersionId).OrderBy(l => l.Ordinal).Select(l => l.TargetUrl).ToListAsync(ct);
    }

    public Task<Crawl?> GetCrawlAsync(Guid crawlId, CancellationToken ct) =>
        db.Crawls.AsNoTracking().FirstOrDefaultAsync(c => c.Id == crawlId, ct);

    public async Task SetTaskStatusAsync(Guid crawlId, string urlHash, CrawlTaskStatus status, int attempts, string? error, CancellationToken ct)
    {
        error = Truncate(error, 2000);
        await db.CrawlTasks
            .Where(t => t.CrawlId == crawlId && t.UrlHash == urlHash)
            .ExecuteUpdateAsync(
                s => s.SetProperty(t => t.Status, status)
                    .SetProperty(t => t.Attempts, attempts)
                    .SetProperty(t => t.LastError, error)
                    .SetProperty(t => t.UpdatedAt, DateTimeOffset.UtcNow),
                ct);
    }

    /// <summary>
    /// Stores the raw fetch and, when content changed, a new immutable document version with its links.
    /// Runs in one transaction so a crash never leaves half a version behind.
    /// </summary>
    public async Task<SaveResult> SaveFetchAsync(FetchOutcome outcome, CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var result = await SaveFetchCoreAsync(outcome, ct);
                await tx.CommitAsync(ct);
                return result;
            });
        }
        catch (DbUpdateException ex) when (DatabaseSetup.IsUniqueViolation(ex))
        {
            // Another worker stored the same result concurrently (duplicate delivery). Nothing to do.
            db.ChangeTracker.Clear();
            var page = await GetPageAsync(outcome.UrlHash, ct);
            return new SaveResult(ChangeKind.Unchanged, page?.CurrentVersion ?? 0, []);
        }
    }

    private async Task<SaveResult> SaveFetchCoreAsync(FetchOutcome o, CancellationToken ct)
    {
        var page = await db.Pages.FirstOrDefaultAsync(p => p.UrlHash == o.UrlHash, ct);
        if (page is null)
        {
            page = new Page { Id = Guid.CreateVersion7(), SiteKey = o.SiteKey, Url = o.Url, UrlHash = o.UrlHash, FirstSeenAt = o.FetchedAt };
            db.Pages.Add(page);
        }

        var newHash = o.Cleaned is null ? null : ChangeDetector.ComputeHash(o.Cleaned);
        var change = ChangeDetector.Detect(page.ContentHash, newHash, o.NotModified);
        var version = page.CurrentVersion;
        Guid? documentId = null;
        IReadOnlyList<string> errors = [];

        if (change != ChangeKind.Unchanged && o.Cleaned is not null && newHash is not null)
        {
            version = page.CurrentVersion + 1;
            errors = DocumentSchema.Validate(new CleanedDocument(
                o.Url, o.SiteKey, o.Cleaned.Title, o.Cleaned.Blocks, newHash, o.FetchedAt, version, o.Cleaned.Fields));

            if (errors.Count == 0)
            {
                documentId = await AddVersionAsync(page, o, newHash, version, ct);
            }
            else
            {
                version = page.CurrentVersion;
            }
        }
        else if (page.IsRemoved && !o.NotModified)
        {
            // A page that came back with the same content is no longer removed.
            await SetRemovedAsync(page, false, ct);
        }

        // One raw fetch row per page per crawl: a re-run of the same job does not add a second one.
        var alreadyFetched = db.Entry(page).State != EntityState.Added &&
            await db.PageFetches.AnyAsync(f => f.PageId == page.Id && f.CrawlId == o.CrawlId, ct);
        if (!alreadyFetched)
        {
            db.PageFetches.Add(new PageFetch
            {
                PageId = page.Id,
                CrawlId = o.CrawlId,
                Url = o.Url,
                StatusCode = o.StatusCode,
                NotModified = o.NotModified,
                FetchMode = o.FetchMode,
                FetchedAt = o.FetchedAt,
                DurationMs = o.DurationMs,
                HeadersJson = JsonSerializer.Serialize(o.Headers, Json),
                RawHtml = o.RawHtml,
                ContentHash = newHash,
                Error = errors.Count > 0 ? Truncate("Rejected: " + string.Join("; ", errors), 2000) : null,
            });
        }

        page.LastFetchedAt = o.FetchedAt;
        page.LastStatusCode = o.StatusCode;
        page.ETag = o.ETag ?? page.ETag;
        page.LastModified = o.LastModified ?? page.LastModified;

        await db.SaveChangesAsync(ct);

        var status = errors.Count > 0 ? CrawlTaskStatus.Rejected
            : change == ChangeKind.Unchanged ? CrawlTaskStatus.Unchanged
            : CrawlTaskStatus.Succeeded;
        await SetTaskStatusAsync(o.CrawlId, o.UrlHash, status, o.Attempt, errors.Count > 0 ? string.Join("; ", errors) : null, ct);

        return new SaveResult(errors.Count > 0 ? ChangeKind.Unchanged : change, version, errors, documentId);
    }

    private async Task<Guid> AddVersionAsync(Page page, FetchOutcome o, string hash, int version, CancellationToken ct)
    {
        var cleaned = o.Cleaned!;
        var blocksJson = JsonSerializer.Serialize(cleaned.Blocks, Json);
        var fieldsJson = JsonSerializer.Serialize(cleaned.Fields, Json);

        var document = await db.Documents.FirstOrDefaultAsync(d => d.PageId == page.Id, ct);
        if (document is null)
        {
            document = new Document
            {
                Id = Guid.CreateVersion7(),
                PageId = page.Id,
                SiteKey = o.SiteKey,
                Url = o.Url,
                Title = cleaned.Title,
                PlainText = cleaned.PlainText(),
                BlocksJson = blocksJson,
                FieldsJson = fieldsJson,
                ContentHash = hash,
                Version = version,
                CrawledAt = o.FetchedAt,
            };
            db.Documents.Add(document);
        }
        else
        {
            document.Title = cleaned.Title;
            document.PlainText = cleaned.PlainText();
            document.BlocksJson = blocksJson;
            document.FieldsJson = fieldsJson;
            document.ContentHash = hash;
            document.Version = version;
            document.CrawledAt = o.FetchedAt;
            document.IsRemoved = false;
        }

        var snapshot = new DocumentVersion
        {
            DocumentId = document.Id,
            Version = version,
            Title = cleaned.Title,
            BlocksJson = blocksJson,
            FieldsJson = fieldsJson,
            ContentHash = hash,
            CrawlId = o.CrawlId,
            CrawledAt = o.FetchedAt,
        };
        db.DocumentVersions.Add(snapshot);

        // Unique (DocumentId, Version) is the idempotency guard: a duplicate job fails here and rolls back.
        page.ContentHash = hash;
        page.CurrentVersion = version;
        page.IsRemoved = false;
        page.RemovedAt = null;
        await db.SaveChangesAsync(ct);

        var ordinal = 0;
        foreach (var link in cleaned.Links)
        {
            db.Links.Add(new Link
            {
                DocumentVersionId = snapshot.Id,
                SourcePageId = page.Id,
                Ordinal = ordinal++,
                TargetUrl = Truncate(link.TargetUrl, 2048)!,
                TargetUrlHash = Core.Urls.UrlNormalizer.Hash(link.TargetUrl),
                Text = Truncate(link.Text, 500)!,
            });
        }

        return document.Id;
    }

    /// <summary>
    /// A page that now answers 404/410 is marked removed. Nothing is deleted.
    /// Returns the page's document when this call removed it (so its index can be retired), else null.
    /// </summary>
    public async Task<(Guid Id, int Version)?> MarkRemovedAsync(Guid crawlId, string siteKey, string url, string urlHash, int statusCode, CancellationToken ct)
    {
        (Guid, int)? removed = null;
        var page = await db.Pages.FirstOrDefaultAsync(p => p.UrlHash == urlHash, ct);
        if (page is not null && !page.IsRemoved)
        {
            page.LastStatusCode = statusCode;
            page.LastFetchedAt = DateTimeOffset.UtcNow;
            await SetRemovedAsync(page, true, ct);
            await db.SaveChangesAsync(ct);
            var document = await db.Documents.AsNoTracking().Where(d => d.PageId == page.Id)
                .Select(d => new { d.Id, d.Version }).FirstOrDefaultAsync(ct);
            removed = document is null ? null : (document.Id, document.Version);
        }

        await SetTaskStatusAsync(crawlId, urlHash, CrawlTaskStatus.Removed, 0, $"HTTP {statusCode}", ct);
        return removed;
    }

    private async Task SetRemovedAsync(Page page, bool removed, CancellationToken ct)
    {
        page.IsRemoved = removed;
        page.RemovedAt = removed ? DateTimeOffset.UtcNow : null;
        await db.Documents.Where(d => d.PageId == page.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.IsRemoved, removed), ct);
    }

    /// <summary>Adds or refreshes the dead-letter entry for a URL of a crawl, and marks its task dead-lettered.</summary>
    public async Task AddDeadLetterAsync(Guid crawlId, string siteKey, string url, string urlHash, int depth, int attempts, string error, CancellationToken ct)
    {
        await UpsertDeadLetterAsync(JobKind.Crawl, crawlId, siteKey, url, urlHash, depth, attempts, error, payload: null, ct);
        await SetTaskStatusAsync(crawlId, urlHash, CrawlTaskStatus.DeadLettered, attempts, Truncate(error, 2000), ct);
    }

    /// <summary>
    /// Adds or refreshes the dead-letter entry for a failed index job (Phase 2). The crawl and its
    /// tasks are not touched: the page itself was crawled fine. <paramref name="payload"/> is the job
    /// as JSON, so an admin retry can send exactly that job again.
    /// </summary>
    public Task AddIndexDeadLetterAsync(Guid crawlId, string siteKey, string url, string urlHash, int attempts, string error, string payload, CancellationToken ct) =>
        UpsertDeadLetterAsync(JobKind.Index, crawlId, siteKey, url, urlHash, depth: 0, attempts, error, payload, ct);

    /// <summary>The same for a failed extract job (M9): the job is kept as JSON so a retry sends it again.</summary>
    public Task AddExtractDeadLetterAsync(Guid crawlId, string siteKey, string url, string urlHash, int attempts, string error, string payload, CancellationToken ct) =>
        UpsertDeadLetterAsync(JobKind.Extract, crawlId, siteKey, url, urlHash, depth: 0, attempts, error, payload, ct);

    private async Task UpsertDeadLetterAsync(
        JobKind kind, Guid crawlId, string siteKey, string url, string urlHash, int depth, int attempts, string error, string? payload, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        error = Truncate(error, 2000)!;
        var existing = await db.DeadLetters.FirstOrDefaultAsync(d => d.Kind == kind && d.CrawlId == crawlId && d.UrlHash == urlHash, ct);
        if (existing is null)
        {
            db.DeadLetters.Add(new DeadLetter
            {
                Kind = kind,
                CrawlId = crawlId,
                SiteKey = siteKey,
                Url = url,
                UrlHash = urlHash,
                Depth = depth,
                Attempts = attempts,
                LastError = error,
                FirstFailedAt = now,
                LastFailedAt = now,
                Payload = payload,
            });
        }
        else
        {
            existing.Attempts = attempts;
            existing.LastError = error;
            existing.LastFailedAt = now;
            existing.Status = DeadLetterStatus.Pending;
            existing.Payload = payload;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (DatabaseSetup.IsUniqueViolation(ex))
        {
            db.ChangeTracker.Clear(); // a concurrent duplicate already recorded it
        }
    }

    /// <summary>Marks the crawl completed once no task is waiting or retrying.</summary>
    public async Task<bool> TryCompleteCrawlAsync(Guid crawlId, CancellationToken ct)
    {
        var pending = await db.CrawlTasks.AnyAsync(
            t => t.CrawlId == crawlId && (t.Status == CrawlTaskStatus.Queued || t.Status == CrawlTaskStatus.Retrying), ct);
        if (pending)
        {
            return false;
        }

        var updated = await db.Crawls
            .Where(c => c.Id == crawlId && c.Status == CrawlStatus.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, CrawlStatus.Completed).SetProperty(c => c.CompletedAt, DateTimeOffset.UtcNow), ct);
        return updated > 0;
    }

    public async Task<Dictionary<CrawlTaskStatus, int>> GetProgressAsync(Guid crawlId, CancellationToken ct) =>
        await db.CrawlTasks.Where(t => t.CrawlId == crawlId)
            .GroupBy(t => t.Status)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);

    private static string? Truncate(string? value, int max) =>
        value is null || value.Length <= max ? value : value[..max];
}
