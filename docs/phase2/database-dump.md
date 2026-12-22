# Database dump (R7)

The whole PostgreSQL database in one file. It holds Phase 1's pages, versions, links and crawl
history, and Phase 2's chunks with their vectors, extracted facts, graph tables and model-call log.

## Make it

```
sh scripts/dump-db.sh
```

- **What you get:** `artifacts/scraper-db-YYYYMMDD.dump`, in pg_dump's custom format, compressed.
- **Size and time:** 152 MB for the 400 MB database, in about 20 seconds (2026-12-22).
- **The `Users` rows are left out.** They hold password hashes. The table stays, empty. When the
  API starts on a restored database, it creates the admin and viewer accounts again from the
  passwords in the `secrets` volume.
- **Not in git.** `artifacts/` is ignored, and GitHub refuses files over 100 MB.

## Restore it

Into a new database next to the live one:

```
docker compose exec -T postgres createdb -U scraper scraper_restored
docker compose exec -T postgres pg_restore -U scraper -d scraper_restored --no-owner < artifacts/scraper-db-YYYYMMDD.dump
```

The dump creates the `vector` extension itself; our PostgreSQL image has pgvector.

**Checked on 2026-12-22.** The restored copy had the same row counts as the live database:
- 21,732 chunks, all with vectors;
- 11,102 graph edges;
- 80,371 links;
- 10,049 logged model calls.

`Users` was empty, as intended. The check database was then dropped.

## What it holds

The dump of 2026-12-22 is the one to hand in: the crawled pages, chunks, vectors, and the graph of
facts read by rules plus Phase 1's links. It has no facts from the model, because the paid
extraction was not run. After any later run, make a new dump the same way.
