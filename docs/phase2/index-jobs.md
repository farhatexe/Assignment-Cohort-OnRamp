# Index jobs (Phase 2 groundwork)

Phase 2 work (chunking, embeddings, entity extraction) runs on the workers as queued jobs,
never inside an API request. Module M1 laid the groundwork in Phase 1's code.

## The index queue

The index queue has the same layout as the crawl queue, so model jobs get Phase 1's
retries, backoff and dead-letter handling.

| Crawl (Phase 1) | Index (Phase 2) | Role |
|---|---|---|
| `crawl.jobs` | `index.jobs` | Quorum queue, delivery limit 10 |
| `crawl.retry.5s/30s/2m/10m` | `index.retry.5s/30s/2m/10m` | Delay queues for backoff |
| `crawl.poison` | `index.poison` | A job that crashed workers 10 times |

A separate queue means slow model calls never delay crawling, and each side can be scaled
on its own. Code: `QueueTopology` declares both; `JobQueue` and `IndexQueue` publish and consume.

## When a job is published

When a crawl stores a **new version** of a document, the worker publishes
`IndexJob(DocumentId, Version, CrawlId, SiteKey, Url)`. An unchanged page (same content
hash, or HTTP 304) publishes nothing, so unchanged content is never indexed twice.

A page that now answers 404 or 410 also publishes a job, so its chunks stop being retrieved.

`Indexing__Enabled` is off in the code and on in Docker Compose (`INDEXING_ENABLED` in `.env`).
On SQL Server it is always off: Phase 2 needs PostgreSQL (decision D4). The workers consume
the jobs: see [indexing.md](indexing.md).

The publish happens after the version is saved. If a worker dies between the two, the job
is lost: the redelivered crawl job sees the task as done and skips it. `POST /index/rebuild`
queues every document whose current version is not indexed yet, so it covers this case.

## Failed index jobs

A failed index job goes to the same `DeadLetters` table as a failed crawl job, with
`Kind = Index` and the job kept as JSON. The crawl and its tasks are not changed: the page
itself was crawled fine. `GET /dlq?kind=Index` lists them; `POST /dlq/{id}/retry` sends
the same job back to `index.jobs` with a fresh attempt counter.

## pgvector

`docker/postgres/Dockerfile` builds pgvector 0.8.7 into the same `postgres:17-alpine` image
that Phase 1 used. The ready-made `pgvector/pgvector` image is based on Debian. Debian sorts
text differently from Alpine, so the existing data volume would need its text indexes
rebuilt. The integration tests use the same image.
