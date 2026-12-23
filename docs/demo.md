# Demo script (10 minutes)

A narrated walk-through covering everything the video must show: one-command startup, crawls of
all three sites, scaling workers up, each failure scenario, an incremental re-crawl with version
history, and the UI. Every step was tested on 2026-12-23
on a laptop, on the existing data. Cut the waiting times out of the video.

> The real sites A, B and C are crawled in step 5, with a small page cap so each finishes in about
> a minute. Scaling, the killed worker, failures and versioning use the local test site: it is
> fast, it can be edited, and we never stress a real site to show failures.

## Before recording (not part of the 10 minutes)

> **Never run `docker compose down -v`.** It deletes every volume: the crawled pages **and the Phase 2
> index and knowledge graph**, which the second video needs. Nothing below needs it.

1. Put your own passwords in `.env`, so no generated password appears on screen:
   `ADMIN_PASSWORD=...` and `VIEWER_PASSWORD=...` (see `.env.example`). They apply at the next start.
2. Use one PowerShell window for everything, and start with this line. Phase 1 needs no answer model:

   ```powershell
   $env:AI_CHAT_PROVIDER='Fake'
   ```

3. Build the images, then stop the stack. `stop` keeps the data:

   ```powershell
   docker compose build
   ```

   ```powershell
   docker compose --profile local-chat stop
   ```

   The three real sites are already crawled, so *Documents* and *Search* have real data. (On a new
   PC: start the stack and run one Full crawl of each. **csu-catalog** takes about 9 minutes,
   **mit-ocw** about 4, **uoft-artsci** about 20.)
4. Open these tabs: http://localhost:8080 (UI), http://localhost:8081/swagger,
   http://localhost:8090/faults/ (fault scenarios), and a PowerShell terminal in the repository folder.

5. The test page must say `9:00 to 18:00` before step 6. With the stack running, this sets it back
   after an earlier try:

   ```powershell
   docker compose exec testsite sh -c "sed -i 's/9:00 to 19:00/9:00 to 18:00/' /app/pages/opening-hours.html"
   ```

   If it had to be changed, also run one Incremental crawl of **testsite-pages**.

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

It takes about a minute and a half, mostly loading the embedding model.

Say: *one command starts ten containers: PostgreSQL, RabbitMQ, Redis, a headless browser, the
API, the web UI, two workers, our test site, and the embeddings server that Phase 2 uses. Every password is generated on first start or
read from `.env`; nothing secret is in git. SQL Server works the same way with one extra
compose file.*

## 2. Dashboard and the fault crawl (1:00 – 2:00)

1. Open http://localhost:8080 and log in as **admin**.
2. Point at the dashboard: *Start a crawl*, *Crawls*, *Workers* (2 live, with heartbeats),
   *Dead-letter queue* (only entries of earlier test crawls).
3. Start a crawl of **testsite-faults** (mode Full). It runs for about 2 minutes while we do the next step.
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
6. When the crawl row says *Completed*: 624 URLs, no errors (*Unchanged*, because an earlier crawl
   stored the same content). Open http://localhost:8090/_control/stats?host=testsite-catalog:
   `"total": 626` is the 624 pages, `robots.txt`, and the killed worker's page, requested a second
   time by the worker that took over. Nothing was lost. `maxRequestsInOneSecond` stays at the 20/s limit
   even with 4 workers, because they share one Redis rate limit. (The counter starts at zero when
   the test site starts, so a second catalog crawl adds to it.)

Say: *a job is acknowledged only after its result is committed, so the killed worker's job went
back to RabbitMQ. Writes are idempotent (unique keys), so a job that runs twice stores one result.*

## 4. Failure scenarios: results (4:00 – 5:30)

1. On the dashboard, the fault crawl is *Completed* with 2 dead-lettered URLs. *Recent errors*
   lists them with their attempts. While a crawl runs, it also lists the URLs being retried.
2. The **Dead-letter queue** has 2 new entries at the top:
   - `/faults/fail/500`: last error `HTTP 500`, 4 attempts
   - `/faults/slow/60000`: last error `TimeoutException`, 4 attempts
3. Show the retries with backoff:

   ```powershell
   docker compose logs worker | Select-String "faults/(fail|slow)"
   ```

   Point at `failed (HTTP 429), attempt 1/4; retrying in 3.2s` (Retry-After honoured),
   `TimeoutException ... retrying in 0.8s` followed by success for `/faults/slow/30000`, and
   `moved to the dead-letter queue after 4 attempt(s)`.
4. Optional proof that Retry-After was honoured, from the site's own log:
   http://localhost:8090/_control/requests?host=testsite-faults. The two 429 responses and the
   final 200 for `/faults/fail/429` are at least 3 seconds apart.
5. Press **Retry** on one DLQ entry: it goes back to the queue (it fails again, as designed).

## 5. Crawl the three real sites (5:30 – 6:30)

1. Start three crawls at once: **csu-catalog** (A, static) and **mit-ocw** (B, JavaScript) with
   **Max pages** 20, **uoft-artsci** (C, pagination) with **Max pages** 60. They take about
   two minutes: every real site is limited to 1 request per second.
2. Say: *the theme is university course catalogs. Colorado State is plain HTML. MIT
   OpenCourseWare builds its course lists with JavaScript, so its pages go to the headless
   Chromium container; analytics hosts are blocked and every script and data request takes a
   token from the rate limit. Toronto's course search has 179 numbered pages.*
3. The crawl rows show *Unchanged* for pages already stored by the full crawls: same content, so
   no new version. A few MIT pages can show as stored: the live site changed them. Toronto also shows *Redirected* and *Removed*: its course links use upper-case
   codes that redirect to the lower-case page, and retired courses answer 404.
4. Open *Documents*, filter **mit-ocw**, and open a course: its content and the `courseNumber`
   field. Then a **uoft-artsci** search page: about 20 courses on one numbered page.

## 6. Versioning with an incremental re-crawl (6:30 – 8:00)

1. Start a crawl of **testsite-pages** (Full): 2 seconds, 4 pages, all *Unchanged*.
2. Edit a page on the test site:

   ```powershell
   docker compose exec testsite sh -c "sed -i 's/9:00 to 18:00/9:00 to 19:00/' /app/pages/opening-hours.html"
   ```

3. Start an **Incremental** crawl of **testsite-pages**. The crawl row shows 1 *Succeeded*
   (changed) and 3 *Unchanged*.
4. Show http://localhost:8090/_control/requests?host=testsite-pages: the unchanged pages
   answered **304 Not Modified** (ETag sent by the crawler).
5. Open *Documents* → *Opening hours*: there is one more version than before (9 of 9 in the test). The
   *Version history* table lists the newest first, with different content hashes. Click the one
   below it to show the old text (18:00).

## 7. Search, roles and API (8:00 – 9:15)

1. *Search* for `machine learning`: ranked results with highlighted snippets from all three
   universities, from the database's full-text index. Filter by site to show one catalog.
2. Log out and log in as **viewer**: there is no *Start a crawl* form and no DLQ. The viewer can read only.
3. Swagger at http://localhost:8081/swagger: every endpoint, JWT login, roles. `GET /export` gives
   the documents of a site as JSON Lines.

## 8. Wrap up (9:15 – 10:00)

- CI on GitHub: lint, build, 330 tests (unit, web, integration with real databases and queue),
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
| The fault crawl is still running at 4:00 | Show the logs first (step 4.3). It finishes about 2 minutes after it starts. |
| The catalog crawl finishes before you kill a worker | Start another Full crawl of testsite-catalog; every crawl fetches all 624 pages again. |
| The edited page shows no new version | The `sed` pattern did not match (the page was already edited). Set it back to 18:00 (step 5 of the preparation), crawl once, and try again. |
