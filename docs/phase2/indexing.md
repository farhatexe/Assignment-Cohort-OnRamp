# Indexing: chunks and embeddings (Phase 2)

A worker turns each new page version into chunks with vectors, ready for search. Everything
runs on the workers as queued jobs ([index-jobs.md](index-jobs.md)); the API only queues them.
Code: `DocumentIndexer` (the work) and `IndexWorker` (the queue consumer).

## One index job

1. **Chunk** the document's current version with both settings, `small` and `large`
   ([chunking.md](chunking.md)).
2. **Embed** only what is not in the cache. Each chunk has a content hash, the SHA-256 of
   the text it embeds. `EmbeddingCache` keeps one vector per model and hash, so a text
   embedded once is never embedded again: not for a new version, not for the other setting,
   not for a retry.
3. **Swap in one transaction:** mark the document's old chunks as not current, insert the
   new chunks with their vectors, and record the indexed version in `DocumentIndexes`.

Step 2 is the step that can fail, for example when the embedding server is down. At that
point nothing has changed, so the old version stays fully searchable. The job is retried
with backoff (5 attempts by default), then goes to the dead-letter queue like a failed crawl
job. A page is never half indexed.

A job that arrives twice, or for a version that is already indexed, does nothing. Two
workers never write the same document at once (a PostgreSQL advisory lock per document).

| Event | What happens |
|---|---|
| New page | Chunked and embedded, chunks are current |
| New version | Only this page is redone; unchanged chunks come from the cache; old chunks are retired |
| Unchanged page (same hash, or HTTP 304) | No version, no job, nothing to do |
| Page answers 404 or 410 | Its chunks are retired, its index record is removed |
| Embedding server down | Retried with backoff; the old version stays current |

Retired chunks stay in the table with `IsCurrent = false` and `RetiredAt`, as history. Search
only reads current chunks.

## Tables (PostgreSQL only)

| Table | Holds |
|---|---|
| `Chunks` | Document ID, version, site, URL, setting, order, heading path, text, tokens, content hash, model, `vector(768)`, `IsCurrent`, and a keyword search vector ([hybrid-search.md](hybrid-search.md)) |
| `EmbeddingCache` | One vector per (model, content hash) |
| `DocumentIndexes` | The indexed version and chunk count per document and setting |

A vector index (HNSW, cosine distance) covers the current chunks only. Changing to a model
with a different vector size needs a new migration (the column is `vector(768)`).

## Why pgvector (decision D3)

pgvector stores the vectors in the PostgreSQL we already run. The chunks, the keyword index
(Phase 1 full-text search) and, later, the graph live in one database:

- the swap in step 3 is one transaction;
- hybrid search can join vector and keyword results in SQL;
- there is one thing to back up (the database dump is a deliverable).

The alternative was **Qdrant**, a dedicated vector database. It has richer filtering and
scales further, but it is one more service, and its data would have to be kept in sync with
PostgreSQL by hand: a crash between the two writes could leave a page half indexed. About
13,000 chunks are far below the size where a dedicated store pays off.

## Running it

`docker compose up` starts the `embeddings` service. On its first start it downloads the
model (about 0.5 GB) into a volume, which takes a minute or two. Embedding runs on the CPU:
the first full index of everything crawled (about 13,000 chunks, 2.5 million tokens) takes
about an hour and a half. New crawls are indexed as
they store versions. To index what was crawled before, or to catch up after a failure:

| Endpoint (admin) | Does |
|---|---|
| `POST /index/rebuild` (optional `?site=`, `&force=true`) | Queues a job for every document whose current version is not indexed. With `force=true`, every document is re-indexed (after a chunking change); unchanged chunks reuse their cached embeddings |
| `GET /index/status` | Documents, indexed documents and current chunks per site and setting, cache size, queue |

| Setting | Default |
|---|---|
| `Indexing__Enabled` (`INDEXING_ENABLED` in `.env`) | `true` in Docker Compose, `false` in the code |
| `Indexing__Settings` | `small`, `large` |
| `Indexing__Concurrency` | 1 job per worker |
| `Indexing__MaxAttempts`, `__BaseDelaySeconds`, `__MaxDelaySeconds` | 5, 10, 600 |
