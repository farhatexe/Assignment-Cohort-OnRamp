# Distributed Web Scraper

A distributed web crawler built with .NET 10. You start a crawl from the web UI or the API.
Workers running in several containers share the work through RabbitMQ. They obey robots.txt
and one shared rate limit per site, retry failures with backoff, and store versioned, searchable
documents in **PostgreSQL or SQL Server** (you choose by configuration).

```
Web UI ─┐                      ┌─ worker 1 ─┐
        ├─> API ──> RabbitMQ ──┼─ worker 2 ─┼──> PostgreSQL / SQL Server
Swagger ┘     │                └─ worker N ─┘
              └────────── Redis (rate limits, seen URLs, heartbeats) ──────┘
```

| Document | What it covers |
|---|---|
| [docs/architecture.md](docs/architecture.md) | Containers, URL lifecycle, worker crash recovery, rate limiting |
| [docs/data-model.md](docs/data-model.md) | Tables, versioning, idempotency, full-text search |
| [docs/decisions.md](docs/decisions.md) | Technology choices and the alternatives we rejected |
| [docs/fault-tolerance.md](docs/fault-tolerance.md) | What happens when each part fails, and how we tested it |
| [docs/benchmark.md](docs/benchmark.md) | Speed with 1, 2, 4 and 8 workers, and where scaling stops |
| [docs/demo.md](docs/demo.md) | 10-minute demo script covering every required scenario |
| [docs/report.pdf](docs/report.pdf) | **The report**: all required sections and a requirements checklist ([source](docs/report.md)) |
| [docs/autoscaling.md](docs/autoscaling.md) | Optional autoscaler: workers follow the queue length |
| [docs/compliance.md](docs/compliance.md) | robots.txt, rate limits, User-Agent, per-site notes |

**Phase 2: Track 1 — GraphRAG.** Questions in natural language, answered with
citations to the source pages. A knowledge graph of courses and their prerequisites, extracted
by an LLM, answers multi-hop questions; hybrid search (keywords + vectors) is the baseline it is
compared with. All features are built and tested. No paid model run was made (total cost $0), so
the 30 evaluation questions were answered by a free local model: RAG 73% correct, GraphRAG 70%. The
report explains the results and lists what was not measured.
**Report: [docs/phase2/report.pdf](docs/phase2/report.pdf)** ([source](docs/phase2/report.md)) ·
architecture: [docs/phase2/architecture.md](docs/phase2/architecture.md) ·
demo script: [docs/phase2/demo.md](docs/phase2/demo.md) ·
database dump: [docs/phase2/database-dump.md](docs/phase2/database-dump.md) ·
plan and checklist: [docs/phase2/checklist.md](docs/phase2/checklist.md) ·
why both: [docs/phase2/vector-vs-graph-rag.md](docs/phase2/vector-vs-graph-rag.md) ·
evaluation questions: [docs/phase2/evaluation.md](docs/phase2/evaluation.md) ·
graph ontology: [graph/ontology.md](graph/ontology.md) ·
graph extraction: [docs/phase2/extraction.md](docs/phase2/extraction.md) ·
entity resolution: [docs/phase2/entity-resolution.md](docs/phase2/entity-resolution.md) ·
graph tables and traversal: [docs/phase2/graph.md](docs/phase2/graph.md) ·
GraphRAG answers: [docs/phase2/graph-retrieval.md](docs/phase2/graph-retrieval.md) ·
Ask page and graph view: [docs/phase2/ui.md](docs/phase2/ui.md) ·
RAG vs GraphRAG results: [docs/phase2/rag-vs-graphrag.md](docs/phase2/rag-vs-graphrag.md) ·
links as graph edges: [docs/phase2/link-edges.md](docs/phase2/link-edges.md) ·
re-ranking: [docs/phase2/reranking.md](docs/phase2/reranking.md) ·
free local chat model: [docs/phase2/local-model.md](docs/phase2/local-model.md).

---

## 1. Prerequisites

| Tool | Version | Needed for |
|---|---|---|
| Docker Desktop (or Docker Engine + Compose v2) | Compose 2.24 or later | Running everything |
| .NET SDK | 10.0 | Only for building or testing outside Docker |

Give Docker at least **6 GB of memory**. This is needed for SQL Server mode and for the browser container.

## 2. Quick start

```powershell
docker compose up --build -d
```

That is all you need. No `.env` file is required. On first start, a one-shot `secrets` container
generates every password and stores them in a Docker volume.

Read the generated logins:

```powershell
docker compose logs secrets
```

| URL | What |
|---|---|
| http://localhost:8080 | Web UI (dashboard, crawls, documents, search, DLQ) |
| http://localhost:8081/swagger | API with Swagger UI |
| http://localhost:8090/catalog | Local test site |
| http://localhost:15672 | RabbitMQ management UI (user `scraper`) |

There are two users: **admin** (can start crawls and retry failed jobs) and **viewer** (read only).

**Try a crawl:** log in as admin, choose *testsite-catalog* under *Start a crawl* on the dashboard, and press **Start crawl**.
About 624 pages are crawled in about a minute. Then open *Documents* or *Search*.

Stop the stack with `docker compose down`. Add `-v` to also delete all data and the generated passwords.

## 3. Scaling workers

Two workers start by default. To change the number while the stack runs:

```powershell
docker compose up -d --scale worker=4
```

New workers join the queue immediately. Workers that are removed finish their current job first:
they get up to 20 seconds, and any unfinished job goes back to the queue. The dashboard lists
live workers through their Redis heartbeats.

**Autoscaling (optional).** `scripts/autoscale.py` changes the number of workers from the queue
length: one worker per 100 ready jobs, 1 to 8 workers, and it scales down after 60 quiet seconds.

```powershell
python scripts/autoscale.py
```

Details, options and a live test: [docs/autoscaling.md](docs/autoscaling.md).

## 4. SQL Server instead of PostgreSQL

The same images and code are used. Only `Database__Provider` and the connection string change.

```powershell
docker compose -f docker-compose.yml -f docker-compose.sqlserver.yml up --build -d
```

The `docker/sqlserver` image is SQL Server 2022 with Full-Text Search installed. It needs about
2 GB of memory. Each database has its own EF Core migrations
(`src/Scraper.Migrations.PostgreSql`, `src/Scraper.Migrations.SqlServer`), and the API applies
them at startup.

## 5. Configuration

### .env (optional)

Copy `.env.example` to `.env` to override any default. The file is git-ignored.

| Variable | Default | Purpose |
|---|---|---|
| `CRAWLER_USER_AGENT` | `CohortScraper/1.0 (+https://github.com/farhatexe/Assignment-Cohort-OnRamp)` | User-Agent sent to every site: the crawler name and where to reach its owner (the repository page). |
| `ADMIN_PASSWORD`, `VIEWER_PASSWORD` | generated | Web UI and API logins |
| `POSTGRES_PASSWORD`, `SQLSERVER_PASSWORD`, `RABBITMQ_PASSWORD`, `REDIS_PASSWORD` | generated | Infrastructure passwords (letters and digits only) |
| `JWT_KEY` | generated | Key that signs API tokens (32+ characters) |
| `AI_CHAT_PROVIDER` | `Claude` | Phase 2 answers and extraction: `Claude` (needs `ANTHROPIC_API_KEY`), `Local` (free, [local-model.md](docs/phase2/local-model.md)) or `Fake` (free, canned answers) |
| `ANTHROPIC_API_KEY` | none | Claude API key, only for `AI_CHAT_PROVIDER=Claude` |
| `EXTRACTION_ENABLED` | `false` | Graph extraction by the model (paid with Claude) |
| `WEB_PORT`, `API_PORT`, `TESTSITE_PORT`, `RABBITMQ_UI_PORT` | 8080, 8081, 8090, 15672 | Host ports (bound to 127.0.0.1 only) |

A value in `.env` always wins over a generated one. Databases and RabbitMQ read their password only
when their volume is first created. After you change one of those passwords, run `docker compose down -v`.
**This deletes all data**: the crawled pages, the Phase 2 index and the knowledge graph. The web logins
(`ADMIN_PASSWORD`, `VIEWER_PASSWORD`) do not need it: restart the stack.

### Application settings

Every setting in `appsettings.json` can be overridden with an environment variable. Use `__` in
place of `:`, as in `Crawler__MaxAttempts=6`. The ones you are most likely to change:

| Setting | Default | Meaning |
|---|---|---|
| `Database__Provider` | `PostgreSql` | `PostgreSql` or `SqlServer` |
| `Crawler__MaxAttempts` | 4 | Tries per URL before it goes to the dead-letter queue |
| `Crawler__BaseDelaySeconds` / `MaxDelaySeconds` | 1 / 60 | Exponential backoff with full jitter |
| `Crawler__RequestTimeoutSeconds` | 20 | Per-request timeout (HTTP) |
| `Crawler__BrowserTimeoutSeconds` | 120 | Time to load one page in the browser, with the scripts and data requests it makes |
| `Crawler__Concurrency` | 1 | Jobs processed at once by one worker |
| `Crawler__MaxRateLimitWaitSeconds` | 10 | Longer waits park the job in a delay queue instead of blocking the worker |
| `Crawler__RobotsCacheMinutes` | 1440 | How long robots.txt is cached in Redis |
| `Crawler__MaxBodyBytes` | 5 MB | Larger pages are rejected |

### Sites (`config/sites.json`)

All site-specific behaviour lives in this file. The crawler code stays generic. The API and the
workers read the file from the mounted `./config` folder, so editing it needs only a restart:
`docker compose restart api worker`.

```jsonc
{
  "key": "testsite-catalog",            // unique id, used in the API and the UI
  "name": "Test catalog",
  "startUrls": [ "http://testsite-catalog:8080/catalog" ],
  "fetchMode": "Http",                  // "Http" (static HTML) or "Browser" (JavaScript, headless Chromium)
  "waitForSelector": null,              // Browser only: wait for this element before reading the page
  "blockedHosts": [],                   // Browser only: hosts the page may not call (analytics, telemetry)
  "hostRequestsPerSecond": {},          // Browser only: rate for other hosts the page loads from (e.g. a script CDN)
  "maxDepth": 3,                        // link hops from a start URL
  "maxPages": 700,                      // URL budget per crawl
  "requestsPerSecond": 20,              // shared by ALL workers; robots.txt Crawl-delay can only lower it
  "burst": 1,
  "includePatterns": [ "://[^/]+/catalog" ],   // regexes a URL must match to be followed
  "excludePatterns": [],              // regexes that stop a URL from being followed
  "removeSelectors": [],              // elements removed before cleaning (menus, ads)
  "contentSelector": "main",            // the part of the page kept as content
  "fields": { "price": ".price" },      // named values extracted with CSS selectors
  "complianceNotes": "..."
}
```

The file defines three real sites, all university course catalogs. Their robots.txt and terms
of use were reviewed first; see [docs/compliance.md](docs/compliance.md).

| Site | Kind | What is crawled |
|---|---|---|
| `csu-catalog` (A) | Static HTML (HTTP) | Colorado State University, courses A-Z: 143 subject pages |
| `mit-ocw` (B) | Rendered by JavaScript (Browser) | MIT OpenCourseWare: topic searches and the courses they list |
| `uoft-artsci` (C) | Pagination, 500+ pages (HTTP) | University of Toronto, Arts & Science calendar: numbered course-search pages and course pages, capped at 1,200 URLs |

All three are crawled at 1 request per second or less.

It also defines four sites on the local test server (`src/Scraper.TestSite`), used by the tests,
the benchmark and the demo:

| Site | Shows |
|---|---|
| `testsite-catalog` | Benchmark: 600 item pages plus 24 listing pages, ETag and Last-Modified support |
| `testsite-js` | JavaScript-rendered pages (Browser mode) |
| `testsite-pages` | Editable pages, used for the versioning demo |
| `testsite-faults` | 429/503 with Retry-After, timeouts, redirects, 404, always-failing URLs, a robots-disallowed page |

**Versioning demo:** edit one of the HTML files in the test site's `pages` volume, then start an
*Incremental* crawl of `testsite-pages`. The document gets version 2. Its page in the UI lists the version history, and you can open any old version.

```powershell
docker compose exec testsite sh -c "sed -i 's/9:00 to 18:00/9:00 to 19:00/' /app/pages/opening-hours.html"
```

## 6. API

Swagger at http://localhost:8081/swagger documents every endpoint with its request and response shapes.

To use the API: `POST /auth/token` with `{"userName":"admin","password":"..."}` returns
`accessToken`. Send it as `Authorization: Bearer <token>`.

| Method and path | Role | Purpose |
|---|---|---|
| `POST /auth/token` | anyone | Log in and get a JWT |
| `GET /health` | anyone | Database, Redis, queue length, active workers |
| `GET /sites` | viewer | Configured sites |
| `POST /crawls` | admin | Start a crawl: `{"site":"testsite-catalog","mode":"Full"}` (or `"Incremental"`) |
| `GET /crawls`, `GET /crawls/{id}` | viewer | Crawl list; progress per status and recent errors |
| `GET /documents?site=&page=&pageSize=` | viewer | Latest version of each document |
| `GET /documents/{id}` | viewer | Cleaned content: blocks and fields |
| `GET /documents/{id}/versions`, `/versions/{n}` | viewer | Version history and any old version |
| `GET /documents/{id}/links` | viewer | Outgoing links of the latest version |
| `GET /pages/{id}/raw` | viewer | Last raw HTML, status code and headers |
| `GET /export?site=` | viewer | All documents of a site as JSON Lines, with older versions ([format](samples/README.md)) |
| `GET /search?q=&site=` | viewer | Full-text search with ranked, highlighted snippets |
| `GET /search/hybrid?q=&site=&setting=&limit=&rerank=` | viewer | Phase 2: keyword + vector search over chunks, fused, with scores; `rerank=true` re-orders them with the cross-encoder |
| `GET /search/graph?q=&site=&limit=&links=` | viewer | Phase 2: what graph mode retrieves (entities, subgraph, chunks), with no model call; `links=false` leaves out the link edges |
| `POST /ask` | viewer | Phase 2: answer with numbered citations (URL and snippet), or "The sources do not say." ([answers.md](docs/phase2/answers.md)). `mode: "graph"` answers from the knowledge graph and returns the subgraph used ([graph-retrieval.md](docs/phase2/graph-retrieval.md)) |
| `GET /stats` | viewer | Queue, workers, counters, recent crawls |
| `GET /dlq` | admin | Failed jobs with URL, last error and attempt count (`kind=Crawl` or `Index` to filter) |
| `POST /dlq/{id}/retry` | admin | Send a failed job back to the queue |
| `GET /ai/usage` | admin | Phase 2 model calls, tokens and cost in USD, per role and model |
| `GET /index/status` | admin | Phase 2 index progress: documents indexed and current chunks per site and chunking setting |
| `POST /index/rebuild?site=&force=` | admin | Phase 2: queue an index job for every document whose current version is not indexed; `force=true` re-indexes all (after a chunking change) |
| `POST /graph/extract?site=&model=&sample=` | admin | Phase 2: queue graph extraction (paid model calls; off unless `EXTRACTION_ENABLED=true`) |
| `GET /graph/extract/status` · `GET /graph/extract/compare?a=&b=` | admin | Extraction progress and cost; two models compared on the same records |
| `GET /graph/extractions?course=&model=` | viewer | Extracted facts with provenance and rejected items |
| `GET /graph/status` · `POST /graph/build` | viewer · admin | The knowledge graph: last build and counts; rebuild now (no model call) |
| `GET /graph/nodes?q=` · `GET /graph/nodes/{id}/neighbors?depth=` | viewer | Find nodes by code or name; a node's neighborhood with source pages (`WITH RECURSIVE`) |
| `GET /graph/merges?sample=20` | viewer | Entity-resolution merges and the hand-check sample |

## 7. Tests

```powershell
dotnet test tests/Scraper.UnitTests
```

```powershell
dotnet test tests/Scraper.WebTests
```

```powershell
dotnet test tests/Scraper.IntegrationTests
```

| Project | Tests | What |
|---|---|---|
| `Scraper.UnitTests` | 175 | URL normalization, robots.txt, HTML cleaning, change detection, retry policy, validation, browser sub-requests; chunking, models, extraction checks, entity resolution |
| `Scraper.WebTests` | 23 | Web UI pages, Ask page and graph view, login, roles, anti-forgery, behaviour when the API is down |
| `Scraper.IntegrationTests` | 132 | Real PostgreSQL, SQL Server, Redis and RabbitMQ (Testcontainers; Docker must be running): store, queue, rate limiter, API, full crawls of the test site, crash and duplicate delivery; indexing, hybrid search, answers, extraction, graph |
| `eval/` (`python -m unittest discover -s eval`) | 15 | The 30 questions against the crawled pages, and the evaluation runner |

The tests use fake models only: they never call a paid API.

`scripts/smoke-test.sh` starts the stack and checks health, login and the API. It needs Bash (Git Bash on Windows).

**CI** (`.github/workflows/ci.yml`) runs on every push and pull request. It has three jobs:

1. Formatting check, build with warnings treated as errors, unit and web tests.
2. Integration tests.
3. Build every image, validate both compose files, and run the smoke test.

## 8. Project layout

```
src/
  Scraper.Core            pure logic: URLs, robots.txt, HTML cleaning, change detection, retry policy
  Scraper.Data            EF Core model, CrawlStore (idempotent writes), full-text search per provider
  Scraper.Migrations.*    migrations for PostgreSQL and SQL Server
  Scraper.Infrastructure  RabbitMQ, Redis (rate limiter, seen set, robots cache, heartbeats), fetchers
  Scraper.Worker          queue consumer, poison-queue consumer, heartbeat
  Scraper.Api             REST API, JWT auth, Swagger, database setup
  Scraper.Web             Razor Pages UI (talks only to the API)
  Scraper.TestSite        local site with a catalog, JS pages, editable pages and fault scenarios
config/sites.json         site definitions
docker/                   entrypoint, secrets generator, SQL Server image
scripts/                  smoke test (CI), scaling benchmark, export, autoscaler,
                          report-pdf (rebuilds the report PDFs: npm ci, then npm run build and npm run build:phase2)
samples/                  sample export: cleaned documents as JSON Lines
```

## 9. Troubleshooting

| Problem | Fix |
|---|---|
| A database or RabbitMQ login fails after you changed its password in `.env` | It kept the old one. Put the old password back, or run `docker compose down -v` and start again (**this deletes all data**, Phase 2 included). |
| SQL Server container restarts or exits with code 137 | Docker is out of memory. Give Docker at least 6 GB. |
| `testsite-js` jobs fail with "Browser service not reachable" | Check the `browser` container with `docker compose ps browser`. Jobs retry with backoff and recover when it is back. |
| The dashboard shows 0 workers | Check `docker compose logs worker`. Workers wait and retry until RabbitMQ accepts them. |
| A crawl seems stuck at a few URLs | Look at *Recent errors* on the crawl page. 429/503 responses are retried after `Retry-After`; after 4 attempts the URL goes to the DLQ page. |
| Docker Desktop on Windows fails with `initializing Secrets Engine ... engine.sock` | Quit Docker Desktop, rename `%LOCALAPPDATA%\docker-secrets-engine` (for example to `docker-secrets-engine.old`), and start Docker Desktop again. |
| `scripts/smoke-test.sh` fails in Git Bash with odd paths | Run `export MSYS_NO_PATHCONV=1` first. |
| Port already in use | Set `WEB_PORT`, `API_PORT` or the others in `.env`. |
