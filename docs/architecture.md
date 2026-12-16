# Architecture

## Containers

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

| Container | Role | State |
|---|---|---|
| `api` | REST API, JWT login, Swagger. Creates the database and runs migrations at startup. Publishes the start URLs of a crawl. | stateless |
| `web` | Razor Pages UI. Calls only the API, never the database. | stateless |
| `worker` (×N) | Consumes jobs: robots.txt → rate limit → fetch → clean → store → queue links. Phase 2: also consumes index jobs (chunk → embed → store, [indexing.md](phase2/indexing.md)). Scaled with `--scale worker=N`. | stateless |
| `rabbitmq` | Work queue (quorum queue `crawl.jobs`), delay queues for retries, poison queue. Phase 2 adds the same set for indexing (`index.jobs`, `index.retry.*`, `index.poison`). | durable volume |
| `postgres` / `sqlserver` | Pages, raw fetches, documents and their versions, links, crawl tasks, dead letters, users. PostgreSQL runs our image `docker/postgres` (PostgreSQL 17 + pgvector). | durable volume |
| `redis` | Shared rate-limit buckets, per-crawl seen set, robots.txt cache, worker heartbeats, counters. | volume (can be lost safely, see below) |
| `embeddings` | Phase 2: Text Embeddings Inference serving `nomic-embed-text` on the CPU. PostgreSQL mode only. | model volume |
| `browser` | Headless Chromium (Playwright run-server). Workers connect over WebSocket for `fetchMode: Browser` sites. | stateless |
| `testsite` | Local site used for tests, the benchmark and the demo. | page volume |
| `secrets` | Runs once, generates passwords into a shared volume, then exits. | volume |

Everything a worker needs to share with the others lives in RabbitMQ, Redis or the database.
So any worker can process any job, and any worker can be killed at any time.

## The life of one URL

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

Notes:

- **Retry delays** are `random(0, min(60 s, 1 s × 2^(attempt-1)))` ("full jitter"), so workers do not
  retry in step. A server's `Retry-After` wins when it asks for longer. The delay is not spent in the
  worker: the job waits in a RabbitMQ delay queue (`crawl.retry.5s/30s/2m/10m`, per-message TTL) and
  then flows back to `crawl.jobs`.
- **Ack comes last.** The worker acknowledges the message only after the database commit and after the
  follow-up messages are confirmed by the broker.
- **Redirects** are queued as their own URL, so the target gets its own robots.txt check and
  rate-limit token. One exception: when the target is only another spelling of the same URL
  (`/courses/cs` → `/courses/cs/`), both normalize to the same URL and the target would be
  dropped as already seen. The worker then follows it itself, once, with its own token.
- **Dead letters** can be retried from the UI (*DLQ* page) or with `POST /dlq/{id}/retry`.

## Worker crash and job recovery

The case that matters most: a worker is killed (`docker kill`, out of memory, power loss) in the middle of a job.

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

Why nothing is lost or stored twice:

| Crash point | What happens |
|---|---|
| Before the database commit | Nothing was written. Worker 2 does the whole job again. |
| After the commit, before the ack | Worker 2 sees the task is already final and skips it (step 5 returns early). |
| After adding links to the seen set, before publishing them | The redelivered job is flagged `redelivered`. Worker 2 publishes again the links that are still `Queued` in the database. Duplicate jobs are harmless because of the check above. |
| A job that kills every worker it reaches | After 10 deliveries the quorum queue's `x-delivery-limit` moves it to `crawl.poison`. A consumer stores it in the dead-letter table. |
| Graceful stop (`docker stop`, scale down) | The worker stops taking new jobs and finishes the current one (up to 20 s). Anything unfinished is not acked and is redelivered. |

## Shared rate limiting

Every site has one token bucket in Redis, keyed by host. **All workers take tokens from the same
bucket**, so adding workers never makes a site receive more requests.

- A Lua script does the take-a-token step atomically and uses Redis' clock, so worker clocks do not matter.
- A token is taken only when one is free **now**, right before the request is sent. If none is
  free, Redis answers with the time until the next one; the worker sleeps that long and asks
  again. A worker that wakes up late (busy machine, GC pause) just takes its token late, so late
  workers can never send a burst together.
- If the next free slot is within 10 s (`MaxRateLimitWaitSeconds`), the worker waits for it. If not,
  the job is parked in a delay queue. This does not count as an attempt.
- `robots.txt` `Crawl-delay` can only lower the site's rate, never raise it.
- **Browser sites:** the page itself and every script or XHR request it makes take a token from
  their host's bucket when they leave the browser. To keep that number small:
  - images, fonts, media and stylesheets are blocked;
  - hosts in the site's `blockedHosts` (analytics, telemetry) are never contacted;
  - each worker keeps the script files it downloaded in memory and serves them to later pages
    without a request. A JavaScript app that loads 80 script files per page costs 80 requests on
    the worker's first page, then only the page and its data requests.
  A host that serves only scripts (a CDN) can get its own rate in `hostRequestsPerSecond`.
- `burst` is 1 for every site, so requests are spread evenly.

Measured on the test site:

- At 20 req/s with 4 workers, the busiest one-second window saw 20 requests.
- Before the 2026-12-07 change (tokens reserved in advance), it saw 21 at 20 req/s and 3 at 2 req/s.
- A crawl of the 31 JavaScript test pages with 2 workers downloaded `app.js` twice (once per
  worker), not 31 times, and sent nothing to the blocked `testsite-tracker` host.

A window can catch one request more than the limit when timing jitter moves a request across its
edge. The long-run rate never exceeds the limit.

## Redis is not the source of truth

If Redis is flushed, nothing breaks for good:

| Redis key | If lost |
|---|---|
| Rate-limit buckets | They start full again. At most one burst (1 request) per site. |
| Seen set | A URL may be published twice. The database's unique `(CrawlId, UrlHash)` key and the "task already final" check absorb it. The page counter restarts, so a running crawl can go past its `maxPages` budget. |
| robots.txt cache | Downloaded again. |
| Heartbeats and counters | Rebuilt within 5 s. Counters restart from zero. |
