# Data model

The same EF Core model is used for PostgreSQL and SQL Server. Only the migrations and the
full-text search SQL differ.

```mermaid
erDiagram
    Crawl ||--o{ CrawlTask : "has URLs"
    Crawl ||--o{ DeadLetter : "failed URLs"
    Page ||--o{ PageFetch : "raw fetch per crawl"
    Page ||--o| Document : "latest clean content"
    Document ||--o{ DocumentVersion : "immutable history"
    DocumentVersion ||--o{ Link : "outgoing links"

    Crawl {
        guid Id PK
        string SiteKey
        string Mode "Full | Incremental"
        enum Status "Running | Completed | Cancelled"
        int MaxPages
        int MaxDepth
        string RequestedBy
    }
    CrawlTask {
        long Id PK
        guid CrawlId FK
        string UrlHash "unique with CrawlId"
        string Url
        int Depth
        enum Status "Queued, Retrying, Succeeded, Unchanged, Removed, Redirected, SkippedRobots, Rejected, DeadLettered"
        int Attempts
        string LastError
    }
    Page {
        guid Id PK
        string UrlHash UK
        string Url
        string SiteKey
        string ETag
        string LastModified
        string ContentHash "of the latest version"
        int CurrentVersion
        bool IsRemoved
    }
    PageFetch {
        long Id PK
        guid PageId FK "unique with CrawlId"
        guid CrawlId
        int StatusCode
        bool NotModified
        string FetchMode
        int DurationMs
        string HeadersJson
        string RawHtml
    }
    Document {
        guid Id PK
        guid PageId FK, UK
        string Title
        string PlainText "full-text indexed"
        string BlocksJson
        string FieldsJson
        string ContentHash
        int Version
        bool IsRemoved
    }
    DocumentVersion {
        long Id PK
        guid DocumentId FK "unique with Version"
        int Version
        string Title
        string BlocksJson
        string FieldsJson
        string ContentHash
        guid CrawlId
    }
    Link {
        long Id PK
        long DocumentVersionId FK "unique with Ordinal"
        guid SourcePageId
        string TargetUrl
        string TargetUrlHash
        string Text
    }
    DeadLetter {
        long Id PK
        guid CrawlId "unique with UrlHash"
        string Url
        int Attempts
        string LastError
        enum Status "Pending | Retried"
    }
```

`AppUser` (user name, password hash, role) holds the two logins and is not linked to the rest.

## Tables in one sentence each

| Table | Holds |
|---|---|
| `Crawls` | One row per crawl run: site, mode, limits, who started it, status. |
| `CrawlTasks` | Every URL of a crawl and its status: the crawl's progress and its error list. |
| `Pages` | One row per URL ever seen, across all crawls, with the HTTP validators (ETag, Last-Modified) used by incremental crawls. |
| `PageFetches` | The raw fetch: status code, headers, raw HTML, timing. One per page per crawl. |
| `Documents` | The **latest** cleaned version of a page. Search and listings read this table only. |
| `DocumentVersions` | Every version ever stored. Never updated. |
| `Links` | Outgoing links of each version, in page order. |
| `ModelCalls` | Phase 2, PostgreSQL only: one row per model call with tokens, cost in USD and duration ([models.md](phase2/models.md)). |
| `Chunks` | Phase 2, PostgreSQL only: chunks of each document version per chunking setting, with their vector and `IsCurrent` ([indexing.md](phase2/indexing.md)). |
| `EmbeddingCache` | Phase 2, PostgreSQL only: one vector per (model, content hash), so no text is embedded twice. |
| `DocumentIndexes` | Phase 2, PostgreSQL only: the indexed version of each document per chunking setting. |
| `DeadLetters` | Jobs that failed for good, with the last error and the attempt count. `Kind` says which queue: `Crawl` (a URL) or `Index` (Phase 2 indexing of a document version; the job is kept as JSON in `Payload` so a retry sends it again). |

## Cleaned document

The cleaner keeps the part of the page named by the site's `contentSelector` and removes scripts,
styles, navigation and `removeSelectors`. It then produces:

- **Title.**
- **Blocks:** an ordered list of `heading` / `paragraph` / `list` / `table` blocks with their
  text, kept as JSON.
- **Fields:** named values from the site's CSS selectors (for example `price`), kept as JSON.
- **Links:** absolute, normalized, in page order.

Before a document is stored, it is validated against a schema: it must have a URL, a site, a
title and at least one block, and nothing may be too long. A failing page is stored as *Rejected*
and does not create a version.

## Versioning

A new version is created **only when the cleaned content changes**:

1. The worker computes `ContentHash` = SHA-256 of the cleaned title, blocks and fields. It does
   not hash the raw HTML, so rotating ads, timestamps or tokens in the markup do not create fake versions.
2. On an incremental crawl, the request carries `If-None-Match` / `If-Modified-Since`.
   **304 Not Modified** means unchanged, without even downloading the page.
3. Then:

   | Situation | Result |
   |---|---|
   | First time seen | Version 1 |
   | Hash differs from `Pages.ContentHash` | Version N+1: a new `DocumentVersions` row plus its links; `Documents` updated to the new content |
   | Same hash, or 304 | No new version. Task status `Unchanged`. |
   | 404 / 410 | `IsRemoved = true` on the page and the document. History is kept. |
   | A removed page comes back | `IsRemoved = false`, plus a new version if the content changed |

4. Everything for one fetch (raw fetch, version, links, page update, task status) is written in
   **one transaction**, so a crash never leaves half a version.

The UI and `GET /documents/{id}/versions/{n}` show any old version exactly as it was stored.

## Idempotency

Delivery is at-least-once, so the same job may run twice. The database makes the second run a no-op:

| Unique key | Prevents |
|---|---|
| `CrawlTasks (CrawlId, UrlHash)` | The same URL registered twice in a crawl |
| `Pages (UrlHash)` | Two rows for one URL |
| `PageFetches (PageId, CrawlId)` | Two raw fetches for one page in one crawl |
| `DocumentVersions (DocumentId, Version)` | Two workers both writing "version 3" |
| `Links (DocumentVersionId, Ordinal)` | Duplicate links |
| `DeadLetters (Kind, CrawlId, UrlHash)` | The same failure recorded twice |

A unique-key violation is read as "another worker already did this", not as an error. The worker
also checks the task status first: a task that is already final is skipped.

`UrlHash` is the SHA-256 of the **normalized** URL. Normalizing lower-cases the scheme and host,
removes the default port, the fragment and tracking parameters (`utm_*`, `fbclid`, `gclid`, ...), and sorts
the query. So `HTTP://Site.com:80/a?b=2&a=1#x` and `http://site.com/a?a=1&b=2` are the same page.

More rules:

- A trailing slash is removed (`/a/` → `/a`). If the server redirects `/a` to `/a/`, the worker
  follows that redirect itself (see docs/architecture.md).
- In the query, `+` and `%20` both mean a space, so both are written `%20`; percent-escapes are
  upper-cased (`%2c` → `%2C`). MIT OpenCourseWare links to the same topic both ways.
- The path keeps its case: `/Course/A` and `/course/a` can be different pages.

## Full-text search

| | PostgreSQL | SQL Server |
|---|---|---|
| Index | Generated `tsvector` column (title weight A, body weight B) + GIN index | Full-text catalog + `FULLTEXT INDEX` on `Title`, `PlainText` |
| Query | `websearch_to_tsquery` (supports `"phrases"`, `-exclude`, `or`) | `FREETEXTTABLE` |
| Ranking | `ts_rank` | `RANK` from `FREETEXTTABLE` |
| Snippet | `ts_headline` with `<mark>` | Built in C# (`SnippetHighlighter`) |

Only current, non-removed documents are searched. `GET /search?q=...&site=...` returns pages of
results, each with a ranked score and a highlighted snippet.
