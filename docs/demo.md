# Demo script (10 minutes)

A narrated walk-through covering everything the video must show: one-command startup, crawls of
all three sites, scaling workers up, each failure scenario, an incremental re-crawl with version
history, and the UI. Timings come from a dry run on a laptop.

> The real sites A, B and C are crawled in step 5, with a small page cap so each finishes in about
> a minute. Scaling, the killed worker, failures and versioning use the local test site: it is
> fast, it can be edited, and we never stress a real site to show failures.

## Before recording (not part of the 10 minutes)

1. Put your own passwords in `.env`, so no generated password appears on screen:
   `ADMIN_PASSWORD=...` and `VIEWER_PASSWORD=...` (see `.env.example`).
2. Start from empty data and build the images, so that startup on camera takes seconds.
   **This deletes all crawled data, the DLQ and the generated passwords of this stack.**

   ```powershell
   docker compose down -v
   ```

   ```powershell
   docker compose build
   ```

3. Crawl the three real sites in full once, so *Documents* and *Search* have real data:

   ```powershell
   docker compose up -d
   ```

   Log in at http://localhost:8080 as admin and start one crawl of each (mode Full); they run side
   by side: **csu-catalog** about 9 minutes (144 pages), **mit-ocw** about 4 minutes (200 pages),
   **uoft-artsci** about 20 minutes (1,200 URLs). When all three show *Completed*, stop the stack.
   `stop` keeps the data (unlike `down -v`):

   ```powershell
   docker compose stop
   ```

4. Open these tabs: http://localhost:8080 (UI), http://localhost:8081/swagger,
   http://localhost:8090/faults/ (fault scenarios), and a PowerShell terminal in the repository folder.

## Timeline

| Time | Step | Shows |
|---|---|---|
| 0:00 | 1. Start everything with one command | One-command startup |
| 1:00 | 2. Log in, tour the dashboard, start the fault crawl | UI, failure scenarios begin |
| 2:00 | 3. Scale to 4 workers, crawl the test catalog, kill a worker | Scaling (624 pages), worker killed mid-task |
| 4:00 | 4. Read the fault crawl results | Timeout, 429 + Retry-After, always-failing URL → DLQ, retry from DLQ |
| 5:30 | 5. Crawl the three real sites (capped) | Sites A, B (browser rendering) and C |
| 6:30 | 6. Crawl, edit a page, re-crawl incrementally | ETag / 304, version history |
| 8:00 | 7. Search, viewer role, Swagger | UI, full-text search, roles, API |
| 9:15 | 8. Wrap up | CI, benchmark, docs |

## 1. Start (0:00 – 1:00)

```powershell
docker compose up -d --wait
```

```powershell
docker compose ps
```

Say: *one command starts nine containers: PostgreSQL, RabbitMQ, Redis, a headless browser, the
API, the web UI, two workers and our test site. Every password is generated on first start or
read from `.env`; nothing secret is in git. SQL Server works the same way with one extra
compose file.*

## 2. Dashboard and the fault crawl (1:00 – 2:00)

1. Open http://localhost:8080 and log in as **admin**.
2. Point at the dashboard: *Start a crawl*, *Crawls*, *Workers* (2 live, with heartbeats),
   *Dead-letter queue* (empty).
3. Start a crawl of **testsite-faults** (mode Full). It runs for about 90 seconds while we do the next step.
4. Show http://localhost:8090/faults/: *each link is one failure scenario: 429 twice with
   Retry-After 3 s, 503 twice, a timeout once, a URL that always returns 500, a URL that always
   times out, a redirect, a 404, and a page robots.txt forbids.*

## 3. Scaling and a killed worker (2:00 – 4:00)

```powershell
docker compose up -d --scale worker=4
```

1. The *Workers* table shows 4 workers within a few seconds.
2. Start a crawl of **testsite-catalog** (Full). It takes about 45 seconds for 624 pages at 20 requests/second.
3. About 10 seconds in, kill a worker:

   ```powershell
   docker kill scraper-worker-3
   ```

4. Within about 15 seconds the killed worker drops off the *Workers* table (its heartbeat expired).
5. Show that its job was picked up by another worker:

   ```powershell
   docker compose logs worker | Select-String Redelivered
   ```

   Expected: `Redelivered job http://testsite-catalog:8080/catalog?...: the worker that had it did not finish, processing it again`.
6. When the crawl row says *Completed*: 624 URLs, no errors. Open
   http://localhost:8090/_control/stats: `"total": 624`, so every page was requested exactly once
   and nothing was lost or duplicated. `maxRequestsInOneSecond` stays at the 20/s limit even with 4
   workers, because they share one Redis rate limit.

Say: *a job is acknowledged only after its result is committed, so the killed worker's job went
back to RabbitMQ. Writes are idempotent (unique keys), so a job that runs twice stores one result.*

## 4. Failure scenarios: results (4:00 – 5:30)

1. On the dashboard, the fault crawl is *Completed* with 2 dead-lettered URLs. *Recent errors*
   lists them with their attempts. While a crawl runs, it also lists the URLs being retried.
2. The **Dead-letter queue** has 2 entries:
   - `/faults/fail/500`: last error `HTTP 500`, 4 attempts
   - `/faults/slow/60000`: last error `TimeoutException`, 4 attempts
3. Show the retries with backoff:

   ```powershell
   docker compose logs worker | Select-String "faults/(fail|slow)"
   ```

   Point at `failed (HTTP 429), attempt 1/4; retrying in 3.1s` (Retry-After honoured),
   `TimeoutException ... retrying in 0.8s` followed by success for `/faults/slow/30000`, and
   `moved to the dead-letter queue after 4 attempt(s)`.
4. Optional proof that Retry-After was honoured, from the site's own log:
   http://localhost:8090/_control/requests?host=testsite-faults. The two 429 responses and the
   final 200 for `/faults/fail/429` are at least 3 seconds apart.
5. Press **Retry** on one DLQ entry: it goes back to the queue (it fails again, as designed).

## 5. Crawl the three real sites (5:30 – 6:30)

1. Start three crawls at once: **csu-catalog** (A, static) and **mit-ocw** (B, JavaScript) with
   **Max pages** 20, **uoft-artsci** (C, pagination) with **Max pages** 60. They take about one
   to one and a half minutes: every real site is limited to 1 request per second.
2. Say: *the theme is university course catalogs. Colorado State is plain HTML. MIT
   OpenCourseWare builds its course lists with JavaScript, so its pages go to the headless
   Chromium container; analytics hosts are blocked and every script and data request takes a
   token from the rate limit. Toronto's course search has 179 numbered pages.*
3. The crawl rows show *Unchanged* for pages already stored by the full crawls: same content, so
   no new version. Toronto also shows *Redirected* and *Removed*: its course links use upper-case
   codes that redirect to the lower-case page, and retired courses answer 404.
4. Open *Documents*, filter **mit-ocw**, and open a course: its content and the `courseNumber`
   field. Then a **uoft-artsci** search page: about 20 courses on one numbered page.

## 6. Versioning with an incremental re-crawl (6:30 – 8:00)

1. Start a crawl of **testsite-pages** (Full): 2 seconds, 4 pages, all version 1.
2. Edit a page on the test site:

   ```powershell
   docker compose exec testsite sh -c "sed -i 's/9:00 to 18:00/9:00 to 19:00/' /app/pages/opening-hours.html"
   ```

3. Start an **Incremental** crawl of **testsite-pages**. The crawl row shows 1 *Succeeded*
   (changed) and 3 *Unchanged*.
4. Show http://localhost:8090/_control/requests?host=testsite-pages: the unchanged pages
   answered **304 Not Modified** (ETag sent by the crawler).
5. Open *Documents* → *Opening hours*: **version 2 of 2**. The *Version history* table lists v1
   and v2 with different content hashes. Click **v1** to show the old text (18:00).

## 7. Search, roles and API (8:00 – 9:15)

1. *Search* for `machine learning`: ranked results with highlighted snippets from all three
   universities, from the database's full-text index. Filter by site to show one catalog.
2. Log out and log in as **viewer**: there is no *Start a crawl* form and no DLQ. The viewer can read only.
3. Swagger at http://localhost:8081/swagger: every endpoint, JWT login, roles. `GET /export` gives
   the documents of a site as JSON Lines.

## 8. Wrap up (9:15 – 10:00)

- CI on GitHub: lint, build, 172 tests (unit, web, integration with real databases and queue),
  container build and smoke test.
- Benchmark ([docs/benchmark.md](benchmark.md)): 1 → 2 workers doubles the speed; at 4 workers the
  site's 20 requests/second limit is the ceiling, as intended.
- Compliance ([docs/compliance.md](compliance.md)): robots.txt and terms reviewed per site;
  two catalogs were dropped when they pushed back (a login redirect, HTTP 405).
- Everything else is in the README and `docs/`.

## If something goes wrong

| Problem | Fix |
|---|---|
| `docker kill scraper-worker-3` says no such container | Run `docker compose ps worker` and kill any worker listed. |
| No `Redelivered` line | The killed worker was between jobs. Kill another one while the crawl runs. |
| The fault crawl is still running at 4:00 | Show the logs first (step 4.3). It finishes about 90 seconds after it starts. |
| The catalog crawl finishes before you kill a worker | Start another Full crawl of testsite-catalog; every crawl fetches all 624 pages again. |
| The edited page shows no new version | The `sed` pattern did not match (the page was already edited). Run `docker compose down -v` before recording, or change other text. |
