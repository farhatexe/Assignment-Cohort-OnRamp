# Distributed Web Scraper: Phase 1 report

Hasan Farhat · Repository: https://github.com/farhatexe/Assignment-Cohort-OnRamp

A distributed, fault-tolerant crawler in .NET 10. Separate worker containers share the work through
RabbitMQ. They obey robots.txt and one shared rate limit per site, and they store versioned,
searchable documents in PostgreSQL or SQL Server, chosen by configuration. An authenticated API
and a web UI serve the data. Everything starts with `docker compose up`.

## 1. Theme and sites

> **To complete:** the theme and the three real sites have not been chosen yet. Each one is added
> only after its robots.txt and terms of use are reviewed (checklist in section 7). The rows below
> say what each site must provide, and how that requirement is already met and tested on our local
> test site.

| Site | Requirement | Real site | Tested today on |
|---|---|---|---|
| A | Mostly static HTML | *to choose* | `testsite-catalog`, `testsite-pages`: plain HTTP fetching |
| B | Content rendered by JavaScript | *to choose* | `testsite-js`: headless Chromium (Playwright), waits for `#app[data-ready]` |
| C | Pagination, 500+ pages | *to choose* | `testsite-catalog`: 24 listing pages + 600 items = 624 pages |

Theme: *to choose*. It must let Phase 2 combine facts from all three sites, for example book
catalogs or course catalogs.

The local test site (`src/Scraper.TestSite`) also provides editable pages for versioning and
failures on demand (429, 503, timeouts, always-failing URLs), so failures are never tested on a
real site.

## 2. Architecture

```mermaid
flowchart LR
    user([Browser user]) --> web[web<br/>Razor Pages UI]
    client([API client / Swagger]) --> api
    web -->|JWT| api[api<br/>REST API + migrations]

    api -->|publish start URLs| mq[(RabbitMQ<br/>crawl.jobs + retry queues)]
    api --> db[(PostgreSQL<br/>or SQL Server)]
    api --> redis[(Redis)]

    mq -->|deliver, manual ack| w1[worker 1]
    mq --> w2[worker 2]
    mq --> wn[worker N]

    w1 & w2 & wn -->|versions, fetches, DLQ| db
    w1 & w2 & wn -->|rate limit, seen set,<br/>robots cache, heartbeats| redis
    w1 & w2 & wn -->|new links, retries| mq
    w1 & w2 & wn -->|Browser sites only| browser[browser<br/>Playwright Chromium]
    w1 & w2 & wn -->|HTTP| sites{{Target sites<br/>testsite / real sites}}
    browser --> sites

    secrets[secrets<br/>one-shot] -.->|/secrets/env| api & web & w1 & db & mq & redis
```

Each component runs in its own container. Workers are stateless: everything they share lives
in RabbitMQ (jobs), Redis (rate limits, seen URLs, robots.txt cache, heartbeats) or the database
(results). Any worker can take any job, and any worker can be killed at any time.

### The life of a URL, including retries

```mermaid
flowchart TD
    A[Link found or start URL] --> B{In scope?<br/>include/exclude patterns}
    B -- no --> X1[Ignored]
    B -- yes --> C{Redis seen set:<br/>new for this crawl and<br/>under maxPages?}
    C -- seen / over limit --> X2[Ignored]
    C -- new --> D[CrawlTask row 'Queued'<br/>publish job to crawl.jobs]

    D --> E[Worker receives job]
    E --> F{Task already final?<br/>duplicate delivery}
    F -- yes --> ACK[Ack]
    F -- no --> G{robots.txt allows?<br/>cached in Redis 24 h}
    G -- no --> R1[Task 'SkippedRobots'] --> ACK
    G -- yes --> H{Rate-limit token<br/>within 10 s?}
    H -- no --> P[Park: republish with delay<br/>not counted as an attempt] --> ACK
    H -- yes --> I[Fetch: HTTP or Browser<br/>conditional GET on incremental]

    I --> J{Result}
    J -- 2xx --> K[Clean, validate, hash] --> L{Content changed?}
    L -- new / changed --> M[New document version + links] --> N[Queue links if below maxDepth]
    L -- unchanged --> N
    J -- 304 --> N2[Unchanged: queue stored links] --> N
    N --> ACK
    J -- 3xx --> O[Queue redirect target] --> ACK
    J -- 404 / 410 --> RM[Mark page removed] --> ACK
    J -- "429, 5xx, timeout,<br/>network error" --> Q{Attempts left?<br/>max 4}
    Q -- yes --> RT[Republish to retry queue<br/>backoff + jitter, Retry-After wins] --> ACK
    Q -- no --> DLQ[(Dead-letter table)] --> ACK
    J -- other 4xx --> DLQ
```

Retry delay: `random(0, min(60 s, 1 s × 2^(attempt-1)))` (full jitter); `Retry-After` wins when
it is longer. The job waits in a RabbitMQ delay queue, not in a sleeping worker. After 4 attempts
it goes to the dead-letter table, from which an admin can retry it.

**Shared rate limit.** One token bucket per host in Redis, taken atomically by a Lua script using
Redis' own clock. A token is taken only when one is free, right before the request is sent, so 8
workers on a 1 request/second site still send 1 request per second in total. Browser pages count
every script and XHR request they make.

## 3. A worker crashes mid-job

```mermaid
sequenceDiagram
    autonumber
    participant MQ as RabbitMQ (crawl.jobs)
    participant W1 as worker 1
    participant W2 as worker 2
    participant R as Redis
    participant DB as Database

    MQ->>W1: deliver job (url X), unacked
    W1->>R: take rate-limit token, heartbeat
    W1->>W1: fetch X
    Note over W1: killed here (no ack sent)
    MQ--xW1: connection lost
    Note over R: heartbeat key expires after 15 s,<br/>dashboard drops worker 1
    MQ->>W2: redeliver job X (redelivered = true)
    W2->>DB: task X final? no, process it
    W2->>W2: robots, rate limit, fetch X
    W2->>DB: one transaction: fetch + version + links + task 'Succeeded'
    Note over DB: unique keys make a second write a no-op
    W2->>R: SADD links to seen set
    W2->>MQ: publish new links (confirmed)
    W2->>MQ: republish links already in the seen set but still Queued in the DB
    W2->>MQ: ack job X
```

| Crash point | Why nothing is lost or duplicated |
|---|---|
| Before the database commit | Nothing was written; another worker does the whole job. |
| After the commit, before the ack | The next worker sees the task is already final and skips it. |
| After marking links as seen, before publishing them | The redelivered job publishes again the links still `Queued` in the database. |
| A job that kills every worker | After 10 deliveries RabbitMQ moves it to the poison queue, and it is recorded as a dead letter. |

## 4. Data model and versioning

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

- **Raw data:** `PageFetches` keeps the HTML, status code, headers and fetch time of every fetch.
- **Cleaned documents:** title, ordered blocks (headings, paragraphs, lists, **tables as rows and
  columns**), site fields from CSS selectors (for example price, SKU), links. Each document is
  validated against a schema before it is stored; invalid ones are rejected with the reason logged.
- **Versioning:** a SHA-256 hash of the cleaned content decides whether a page changed. Raw HTML is
  not hashed, so ads and timestamps in the markup don't count as changes. Only a changed page
  creates a new `DocumentVersions` row; old versions are never updated. Incremental crawls send
  `If-None-Match` / `If-Modified-Since`, and a 304 costs no download. Pages that return 404/410 are
  marked removed, not deleted.
- **Idempotency:** unique keys (`CrawlTasks(CrawlId, UrlHash)`, `DocumentVersions(DocumentId, Version)`,
  `PageFetches(PageId, CrawlId)`, ...) make a repeated job a no-op. Everything for one fetch is
  written in one transaction.
- **Search:** PostgreSQL `tsvector` + GIN index, or SQL Server `FULLTEXT` index; ranked results
  with highlighted snippets.

## 5. Technology choices

| Area | Choice | Rejected alternative | Why not |
|---|---|---|---|
| Language | .NET 10 / C# | Python + Scrapy | Two languages in one code base; .NET covers API, UI, workers and tests. |
| Queue | RabbitMQ 4 quorum queue | Redis lists / streams | We would build ack, redelivery and poison handling ourselves. |
| Retry delays | TTL delay queues | Delayed-message plugin | Not in the official image. |
| Shared state | Redis (Lua token bucket) | Database row locks | Every request of every worker would lock one row. |
| Data access | EF Core, two providers | Dapper | Every query written twice, once per database. |
| Search | Database full-text index | Elasticsearch | One more heavy service, and a second store to keep in sync. |
| HTML parsing | AngleSharp (CSS selectors) | HtmlAgilityPack | XPath-first; site config uses CSS selectors. |
| JavaScript sites | Playwright in its own container | Chromium in every worker | About 400 MB more per worker, even for HTTP-only sites. |
| API auth | JWT, roles admin / viewer | Static API keys | No expiry, no roles. |
| UI | Razor Pages calling the API | React SPA | A second toolchain for a small admin UI. |
| Deployment | Docker Compose | Kubernetes | Too heavy for reviewers to run locally. |
| Tests | Testcontainers (real services) | In-memory fakes | Would not test SQL, unique keys or queue behaviour. |

## 6. Fault tolerance and scaling

| Scenario | Behaviour | Proof |
|---|---|---|
| Worker killed mid-task (`docker kill`) | Unacked job is redelivered to another worker; idempotent writes | Integration test; demo dry run: worker-4 logged `Redelivered job …?page=11`, 624/624 pages, the site received exactly 624 requests |
| Network timeout | Retry with backoff, then success or DLQ | `/faults/slow/30000?times=1` succeeds on attempt 2; `/faults/slow/60000` reaches the DLQ after 4 attempts |
| HTTP 429 | Backoff, `Retry-After` honoured | `/faults/fail/429` (Retry-After: 3 s): the site's own log shows retries 4.0 s and 3.2 s apart, then 200 |
| URL that always fails | DLQ after N attempts with the error | `/faults/fail/500`: DLQ, `HTTP 500`, 4 attempts; admin can retry it |
| Database, Redis, browser or RabbitMQ down | Retries with backoff, reconnects, no tight loop | Integration tests (see docs/fault-tolerance.md) |

### Benchmark: the same 624 pages with 1, 2, 4 and 8 workers

![Pages per minute by number of workers](benchmark/chart.svg)

| Workers | Median time | Pages / min | Speedup | Retries | Dead letters |
|---:|---:|---:|---:|---:|---:|
| 1 | 84.8 s | 441 | ×1.00 | 0 | 0 |
| 2 | 42.9 s | 872 | ×1.98 | 0 | 0 |
| 4 | 34.4 s | 1,087 | ×2.46 | 0 | 0 |
| 8 | 31.5 s | 1,189 | ×2.70 | 0 | 0 |

**Where the speedup stops, and why.** One worker spends about 136 ms per page: 100 ms of server
latency plus 36 ms of our own work. So two workers double the throughput. Four workers could send
about 29 requests per second, but the site allows 20 (1,200 per minute). From 4 workers on, the
shared rate limit is the bottleneck: 8 workers needed 31.5 s, against a minimum of 31.2 s. This is
intended. The crawler must never be faster than the site allows, however many workers run.
(Machine: Windows 11, 12 logical CPUs, Docker Desktop with 19.4 GB, PostgreSQL 17; median of 3 runs.)

## 7. Compliance

- **robots.txt** (RFC 9309) is checked before every page, cached 24 h in Redis and shared by all
  workers. If it cannot be read (5xx), nothing on that site is crawled. `Crawl-delay` can only
  lower the rate.
- **Rate limit** per host, shared by all workers. Real sites get 1 request/second or less unless
  they publish a higher limit.
- **User-Agent** names the crawler and a contact address (`CRAWLER_USER_AGENT`).
- **No logins, paywalls, CAPTCHAs or bot-detection bypass.** No personal data is collected on purpose.
- **Failures are tested only on our own test site.**
- **Known limits:** the robots.txt request itself, and scripts/XHR loaded by a browser page, are
  rate-limited but not checked against robots.txt.

> **To complete per real site:** URL and theme, robots.txt review (date, rules), the terms-of-use
> clause allowing automated access, crawl delay or published limit, our rate, excluded paths,
> login/paywall/personal data (must be none), sandbox (at most one of the three), decision.

---

## Appendix A: Requirements checklist

**Done** = implemented and tested · **Partial** = works, but something is missing (noted) ·
**Blocked** = waits on a decision · **Not done**

| # | Requirement | Status | Where / note |
|---|---|---|---|
| | **Ground rules and sites** | | |
| 1 | Three sites sharing a theme (A static, B JavaScript, C 500+ pages with pagination) | Blocked | Sites not chosen yet. The crawler supports all three kinds; each is tested on the local test site |
| 2 | Scraping sandbox used for at most one site | Blocked | Depends on item 1 |
| 3 | Honor robots.txt and terms of service | Partial | robots.txt enforced and tested; terms reviewed per site once sites are chosen |
| 4 | Descriptive User-Agent with contact address | Partial | `CRAWLER_USER_AGENT`; the default address is a placeholder: set a real one in `.env` |
| 5 | No logins, paywalls, CAPTCHAs, bot-detection bypass | Done | Not implemented by design |
| 6 | No LLM / AI extraction | Done | Selectors and rules only (AngleSharp) |
| 7 | No secrets in the repository; `.env.example` | Done | Passwords generated on first start |
| 8 | One-command start from a clean checkout | Done | `docker compose up`; checked by the CI smoke test |
| | **Task 1: environment** | | |
| 9 | Language justified against one alternative | Done | Section 5 |
| 10 | Git with meaningful history | Done | One commit per module, conventional messages |
| 11 | CI on every push: linter, unit tests, container builds | Done | GitHub Actions; also integration tests and a smoke test |
| 12 | Each component in its own container; `--scale worker=4`; settings from environment | Done | `docker-compose.yml` |
| 13 | Unit tests for URL normalization, robots.txt, change detection, HTML cleaning, with saved HTML | Done | `tests/Scraper.UnitTests` (fixtures folder) |
| | **Task 2: scraping** | | |
| 14 | HTTP for static pages, headless browser for JS, chosen per site | Done | `fetchMode` in `config/sites.json` |
| 15 | HTML parser, not regex | Done | AngleSharp |
| 16 | Normalized URLs; seen set shared by all workers | Done | `UrlNormalizer`; Redis set per crawl |
| 17 | Crawl limited by domain, depth, page count | Done | `allowedHosts` / start hosts, `maxDepth`, `maxPages` |
| 18 | robots.txt checked before every URL | Done | `RobotsCache`; test `Robots_disallowed_url_is_never_fetched` |
| 19 | Rate limit per domain shared by all workers | Done | Redis token bucket; test with 8 workers |
| 20 | Exponential backoff with jitter; Retry-After honored | Done | `RetryPolicy`; 429 test |
| 21 | Content hash; only changed pages make a new version | Done | `ChangeDetector`; tests |
| 22 | ETag / Last-Modified on re-crawls | Done | Incremental mode; 304 test |
| | **Task 3: distribution and fault tolerance** | | |
| 23 | Job queue, justified against an alternative | Done | RabbitMQ vs Redis lists |
| 24 | Separate stateless worker containers | Done | `worker` service |
| 25 | Idempotent database writes | Done | Unique keys; test `Same_job_twice_...` |
| 26 | Killed worker: job recovered, nothing lost or duplicated | Done | Integration test; demo dry run |
| 27 | Network timeout: backoff, then success or DLQ | Done | Tests; fault scenarios |
| 28 | 429: backoff, Retry-After honored | Done | Tests; fault scenarios |
| 29 | Always-failing URL: DLQ after N attempts with error | Done | Tests; fault scenarios |
| 30 | DLQ keeps URL, last error, attempts; admin retry | Done | `GET /dlq`, `POST /dlq/{id}/retry`, UI button |
| 31 | Benchmark 500+ pages with 1, 2, 4 workers, chart, explanation | Done | `docs/benchmark.md` (also 8 workers) |
| 32 | Bonus: autoscaling on queue length | Not done | Optional |
| | **Task 4: data** | | |
| 33 | Raw HTML, status code, fetch time | Done | `PageFetches` |
| 34 | Cleaning keeps structure as blocks | Done | `HtmlCleaner` |
| 35 | Schema validation; invalid rejected with logged reason | Done | `DocumentSchema`; test |
| 36 | Document fields: ID, URL, site, title, blocks, hash, crawl time, version | Done | Export format |
| 37 | Site-specific fields from selectors | Done | `fields` in `sites.json` |
| 38 | Extra content type: tables or PDFs | Done | Tables as rows and columns |
| 39 | Versions kept; removed pages marked, not deleted | Done | Tests |
| 40 | Links stored (source, target, text) | Done | `Links` table, `GET /documents/{id}/links` |
| | **Task 5: API** | | |
| 41 | OpenAPI / Swagger | Done | `/swagger` |
| 42 | Auth on every endpoint except health; admin and viewer roles | Done | JWT; tests |
| 43 | Endpoints: crawls, raw pages, documents, versions, search, DLQ, health | Done | README API table |
| 44 | Real full-text index with highlighted snippets | Done | `tsvector`/GIN, SQL Server FULLTEXT |
| | **Task 6: web UI** | | |
| 45 | Login with admin and viewer views | Done | Web tests |
| 46 | Dashboard: progress, queue, workers, errors, live; admin start and retry | Done | Polls every few seconds |
| 47 | Search with snippets and site filter | Done | |
| 48 | Document page: content, source URL, version history | Done | |
| | **Deliverables** | | |
| 49 | README with setup and scaling | Done | |
| 50 | Sample export: 100+ documents per site, one with several versions | Partial | `samples/`: 624 catalog documents, a 3-version document; real sites pending (item 1) |
| 51 | Report | Partial | This document; sections 1 and 7 wait on the sites; PDF made last |
| 52 | Video (≤ 10 min) | Not done | Script ready: `docs/demo.md` |

**Known limitations:** infinite scroll is not supported (pagination is); robots.txt is not checked
for the robots.txt request itself or for scripts/XHR loaded by browser pages; document pages in the
UI show the title twice. Database support: PostgreSQL (default) and SQL Server, both tested.

## Appendix B: More detail

| Topic | Document |
|---|---|
| Setup, configuration, API | README.md |
| Architecture in depth | docs/architecture.md |
| Data model in depth | docs/data-model.md |
| All technology decisions | docs/decisions.md |
| Every failure scenario and its test | docs/fault-tolerance.md |
| Benchmark method and raw data | docs/benchmark.md, docs/benchmark/ |
| Compliance checklist | docs/compliance.md |
| Sample export | samples/README.md |
| Demo script | docs/demo.md |
