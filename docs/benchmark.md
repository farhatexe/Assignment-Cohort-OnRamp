# Scaling benchmark

The same 624-page crawl run with 1, 2, 4 and 8 workers. Three runs per worker count; the
chart and table show the median run.

![Pages per minute by number of workers](benchmark/chart.svg)

| Workers | Median time | Pages / min | Speedup | Busiest second (requests) | Retries / parked | Dead-lettered | Errors |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 84.8 s | 441 | ×1.00 | 9 | 0 | 0 | 0 |
| 2 | 42.9 s | 872 | ×1.98 | 18 | 0 | 0 | 0 |
| 4 | 34.4 s | 1,087 | ×2.46 | 21 | 0 | 0 | 0 |
| 8 | 31.5 s | 1,189 | ×2.70 | 21 | 0 | 0 | 0 |

Every run fetched all 624 URLs, and the test site received exactly 624 requests: no page was
fetched twice. All 12 runs are in [benchmark/results.csv](benchmark/results.csv); the full
data, including the status of every URL, is in [benchmark/results.json](benchmark/results.json).

## Where the speedup stops, and why

**1 → 2 workers: almost linear (×1.98).** One worker handles one job at a time. A page takes
about 136 ms: 100 ms of server latency (the test site adds it on purpose, like a real server)
plus about 36 ms of our own work (rate-limit token, parsing, one database transaction,
publishing the new links). Workers share nothing except the queue, Redis and the database, so a
second worker doubles the throughput.

**4 workers: the speedup flattens (×2.46).** Four workers could send about 29 requests per
second, but the site's limit is **20 requests per second = 1,200 per minute**, and all workers
take tokens from the same Redis bucket. From here on, workers spend part of their time waiting
for a token. The busiest one-second window reaches 21 requests (see below).

**8 workers: at the ceiling (×2.70).** 624 pages at 20 per second need at least 31.2 s; the
median run took 31.5 s. More workers cannot make the crawl faster, only wait longer for tokens.
Waits stay under 10 s, so workers wait in place: no job was parked in a delay queue.

So the speedup stops because of the **per-site rate limit**, which is the intended behaviour:
the crawler must never be faster than the site allows, however many workers run. The limit is
not CPU, the database or RabbitMQ: none of them was saturated, and the crawl time matches the
rate-limit minimum.

4 workers stay a little under the ceiling: 1,087 pages per minute rather than 1,200. Their
three runs took 32.7 s, 34.4 s and 37.4 s; the best one is within 5% of the 31.2 s minimum.
The gap is about the size of the run-to-run variance below. We did not investigate it further.

### Why the busiest second shows 21, not 20

`/_control/stats` on the test site counts the most requests that arrived within any one-second
window. With `burst: 1`, requests are spaced 50 ms apart, so a window can catch 20 of them; a
little network jitter can bring a 21st request into the same second. The average rate over the
whole crawl stays at or below 20 per second: 624 requests never took less than 31.2 s.

These runs were made before the rate-limiter change of 2026-12-07, after which a worker takes a
token only at the moment it sends. A 4-worker crawl after the change peaked at exactly 20.

### Variance

Runs with the same worker count differed by up to 15% (2 workers: 41.2 s to 48.2 s), because
Docker Desktop shares the laptop with everything else running on it. That is why we chart the
median of three runs.

## Environment

| | |
|---|---|
| Date | 2026-12-07 |
| Host | Windows 11 Pro, Intel CPU (Family 6 Model 186), 12 logical CPUs |
| Docker | Docker Desktop 29.10.1, 12 CPUs and 19.4 GB available to containers |
| Database | PostgreSQL 17 (container) |
| Site | `testsite-catalog`: 600 item pages + 24 listing pages, 100 ms latency per response, limit 20 requests/s, `burst: 1` |
| Crawl | Full mode (no conditional requests), `maxDepth` 3 |
| Workers | One job at a time each (`Crawler__Concurrency=1`) |

Before the recorded runs, one warm-up crawl stored the first version of every document. In the
recorded runs, the content was unchanged, so each page stored a raw fetch but no new version.

## Run it yourself

```powershell
docker compose up --build -d
```

```powershell
python scripts/benchmark.py
```

Options: `--workers 1 2 4` to choose the worker counts, `--runs 1` for a quick run,
`--chart-only` to redraw the chart from `results.json`. The script scales the `worker` service,
waits until `/health` reports the right number of workers, runs the crawls through the API, and
reads the request log of the test site. At the end it sets the workers back to 2.
