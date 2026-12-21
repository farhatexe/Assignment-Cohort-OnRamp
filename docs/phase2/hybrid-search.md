# Hybrid search (Phase 2)

`GET /search/hybrid?q=` finds the chunks that best match a question by combining two searches.
Code: `HybridSearch` (`Scraper.Infrastructure/Retrieval`) and `RankFusion` (`Scraper.Core/Search`).

## How it works

1. **Keyword search.** Phase 1's full-text search, applied to chunks: PostgreSQL `english`
   text search, Google-like query syntax (`websearch_to_tsquery`), ranked with `ts_rank`. Each
   chunk's search vector holds the page title (weight A), then its heading path and text
   (weight B). A database trigger fills it. The title matters: a Toronto course code such as
   `CSC311H1` appears only in the page title, not in the chunk text.
   Chunks that contain every word of the question come first, then chunks with only some of them.
   A question has words its answer does not repeat ("what are the prerequisites for organic
   chemistry"), so requiring every word, as Phase 1's search box does, would find almost nothing.
2. **Vector search.** The question is embedded once (with nomic's `search_query:` prefix), then
   pgvector returns the nearest chunks by cosine distance.
3. **Fusion.** Each search returns its best 50 chunks. Reciprocal rank fusion scores each chunk
   as the sum of `1 / (60 + rank)` over the lists it appears in. A chunk found by both searches
   beats a chunk found high by only one. It uses positions only, so the two kinds of score
   (`ts_rank` and cosine distance) never have to be put on one scale.
4. **Duplicates.** Chunks with the same text (a page under two URLs, a menu on every page) are
   shown once.

Both searches read only **current** chunks (retired versions never come back) of one chunking
setting, with the same site filter.

Equal scores are ordered by the chunk's best single rank, then by its ID, so the same question
always gives the same order.

## The request

| Parameter | Default | |
|---|---|---|
| `q` | required | 1–500 characters |
| `site` | all sites | for example `csu-catalog` |
| `setting` | `small` | `small` or `large` ([chunking.md](chunking.md)) |
| `limit` | 10 | 1–50 |

Each result has its source (URL, document ID and version, site, page title, heading path,
order) and the chunk text. It also has every score: the fused `score`, `keywordRank` and
`keywordScore`, and `vectorRank` and `vectorSimilarity`. A rank is empty when that search did not
find the chunk. The response also says how many candidates each search found.

If the embedding server is down, or does not answer within 10 seconds, the answer is the keyword
results only, with a warning in `warnings`, instead of an error. The server is slow only while it
embeds pages in bulk: during the first full index, a question waited 20–55 seconds behind the
indexing batches. Once indexing is done, a question embeds in milliseconds.

Viewer or admin login, as for `/search`. PostgreSQL only (501 on SQL Server).

## Embedding in the request

The spec runs all embedding as queued jobs. The one exception is the question itself: the
question endpoints "may perform retrieval and answer generation" but must not trigger bulk
embedding. Embedding one short question takes milliseconds; the pages are only ever embedded
by the workers.

## Fast at any filter

The vector index (HNSW) covers current chunks. With the setting and site filters on top, an
approximate index could return fewer than 50 matching rows. pgvector's iterative scan
(`hnsw.iterative_scan = relaxed_order`) keeps scanning until it has enough, and the results are
sorted again by exact distance.
