# Fault tolerance

The rules that make the system safe:

1. **At-least-once delivery.** A job is acked only after its result is committed to the database
   and its follow-up messages are confirmed by RabbitMQ.
2. **Idempotent writes.** Running a job twice stores the same thing as running it once
   (unique keys, plus a "task already final" check). See [data-model.md](data-model.md#idempotency).
3. **Nothing waits inside a worker for long.** Backoff and rate-limit waits longer than 10 s are
   spent in RabbitMQ delay queues, not in a sleeping worker.
4. **Every failure ends somewhere visible.** A URL ends as succeeded, unchanged, removed,
   redirected, skipped by robots.txt, rejected, or in the dead-letter table with its last error.

## Failures of a target site

| Failure | Behaviour | Ends as |
|---|---|---|
| 429 Too Many Requests | Retry after `Retry-After` (or backoff if absent), up to 4 attempts | Succeeded, or DLQ |
| 500 / 502 / 503 / 504 / 408 | Exponential backoff with full jitter: `random(0, min(60 s, 1 s × 2^(n-1)))` | Succeeded, or DLQ |
| Timeout (20 s), connection refused, DNS failure | Same as 5xx | Succeeded, or DLQ |
| Other 4xx (401, 403, ...) | Not retried: retrying would not help | DLQ at once |
| 404 / 410 | Page and document marked removed; history kept | Removed |
| 301 / 302 / 303 / 307 / 308 | Target queued as its own URL, so it gets its own robots.txt check and rate-limit token | Redirected |
| Page larger than 5 MB | Not retried | DLQ |
| Page fails schema validation (no title, no content) | Raw fetch kept, no version created | Rejected |
| robots.txt answers 5xx or cannot be fetched | Nothing on that origin is crawled; robots.txt is fetched again after 5 minutes (RFC 9309) | Skipped (robots) |

## Failures of our own components

| Failure | Behaviour |
|---|---|
| **Worker killed mid-job** | The unacked message returns to the queue and another worker processes it. Its heartbeat expires after 15 s and it leaves the dashboard. See the sequence diagram in [architecture.md](architecture.md#worker-crash-and-job-recovery). |
| **Worker stopped or scaled down** | Stops taking jobs and finishes the current one (up to 20 s). Anything unfinished is redelivered. |
| **A job that crashes every worker** (poison message) | After 10 deliveries the quorum queue moves it to `crawl.poison`. A consumer stores it in the dead-letter table with the error "Delivery limit exceeded". |
| **Database unavailable** | EF Core retries transient errors. If the job still fails, the worker republishes it with a delay of at least 5 s and the next attempt number. After the last attempt it goes to the poison queue and then to the DLQ. No tight retry loop. |
| **RabbitMQ unavailable** | Clients reconnect automatically and declare the topology again. At startup, workers wait and retry until the broker accepts them. Messages are persistent and survive a broker restart. |
| **RabbitMQ and the database both down** | The job cannot be acked or republished. It stays unacked; the worker pauses 2 s and nacks it, so it remains in the queue. |
| **Redis unavailable** | Jobs fail and are retried with backoff. When Redis returns, work continues. If Redis was flushed, see [architecture.md](architecture.md#redis-is-not-the-source-of-truth). |
| **Browser container down** | Connecting is time-limited (30 s), so it never hangs a worker. The job is retried with backoff and continues once the browser is back. |
| **API or web UI down** | Crawls keep running: they only need workers, RabbitMQ, Redis and the database. The UI shows "The API is not reachable" instead of an error page. |
| **Container exits** | Every long-running service has `restart: unless-stopped` and a healthcheck. |

## Evidence

Each behaviour above is covered by an automated test against real PostgreSQL, SQL Server,
Redis and RabbitMQ (`tests/Scraper.IntegrationTests`). All of them pass in CI.

| Scenario | Test |
|---|---|
| Killed worker's job goes to another worker | `QueueTests.Job_of_a_killed_worker_is_redelivered_to_another_worker` |
| Children lost by a crashed worker are published again | `CrawlJobProcessorTests.Redelivered_job_republishes_children_a_crashed_worker_may_have_lost` |
| Same job twice stores one version, one fetch, one set of links (PostgreSQL and SQL Server) | `CrawlStoreTests.Same_job_twice_stores_one_version_one_fetch_and_one_set_of_links` |
| Duplicate delivery of a finished job is skipped | `CrawlJobProcessorTests.Duplicate_delivery_of_a_finished_job_is_skipped` |
| 429 waits for Retry-After | `CrawlJobProcessorTests.Throttled_429_is_retried_after_retry_after` |
| Timeout is retried, then succeeds | `CrawlJobProcessorTests.Network_timeout_is_retried_with_backoff`, `Timeout_then_success_stores_the_page` |
| Always failing URL ends in the DLQ after N attempts | `CrawlJobProcessorTests.Url_that_always_fails_goes_to_the_dead_letter_queue_after_N_attempts` |
| Fetcher itself failing is retried, then dead-lettered | `CrawlJobProcessorTests.Fetcher_failure_is_retried_with_backoff_then_dead_lettered` |
| Retry waits in a delay queue, then returns | `QueueTests.Delayed_job_waits_in_a_retry_band_then_returns_to_the_main_queue` |
| Rate limit holds across 8 workers | `RedisTests.Rate_limit_is_global_across_eight_workers` |
| robots.txt disallowed URL is never fetched | `CrawlJobProcessorTests.Robots_disallowed_url_is_never_fetched` |
| Heartbeats expire | `RedisTests.Worker_heartbeats_expire` |
| All fault scenarios of the test site end as expected | `TestSiteCrawlTests.Fault_scenarios_end_as_expected` |

`Fault_scenarios_end_as_expected` crawls the test site's `/faults/` page, which links to:

| URL | Expected result |
|---|---|
| `/faults/fail/429?times=2&retryAfter=3` | 429 twice, then OK: **Succeeded** on attempt 3, after waiting for Retry-After |
| `/faults/fail/503?times=2` | **Succeeded** after two retries |
| `/faults/slow/30000?times=1` | Times out once: **Succeeded** |
| `/faults/fail/500` | **DLQ**, last error `HTTP 500`, after all attempts |
| `/faults/slow/60000` | **DLQ**, last error is a timeout |
| `/faults/moved` | **Redirected**, target queued |
| `/faults/missing` | **Removed** (404) |
| `/private/hidden` | **Skipped (robots)**, never requested |

## Try it yourself

Start a crawl of `testsite-catalog`, then kill a worker while it runs:

```powershell
docker compose up -d --scale worker=3
```

```powershell
docker kill scraper-worker-1
```

The crawl still finishes with every page stored once. The dashboard shows 2 workers within 15 s.
Bring the worker back with `docker start scraper-worker-1`.

Start a crawl of `testsite-faults` and open the crawl page, then the *DLQ* page. The two
always-failing URLs are there with their errors. **Retry** sends one back to the queue.
