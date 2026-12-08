# Autoscaling workers (bonus)

Docker Compose cannot scale a service by itself. A small Python script,
[`scripts/autoscale.py`](../scripts/autoscale.py), does it from the host.

## How it works

Every 5 seconds the script:

1. reads the queue length from `GET /health` (no login needed);
2. decides how many workers there should be: one per 100 ready jobs, between 1 and 8;
3. runs `docker compose up -d --no-recreate --scale worker=N worker` if the number changed.

- **Scaling up** happens at once.
- **Scaling down** waits for a cooldown (60 s). It then goes down to the most workers the queue
  asked for during the cooldown. So a short pause between two crawls does not stop workers.
- **A stopped worker** finishes its current page first (up to 20 s). Anything unfinished goes
  back to the queue (docs/fault-tolerance.md).
- The script runs on the host, so no container gets access to the Docker socket.

## Run it

The stack must be running. Python 3; no packages to install.

```powershell
python scripts/autoscale.py
```

```powershell
python scripts/autoscale.py --min 2 --max 4 --jobs-per-worker 50 --cooldown 120
```

| Option | Default | Meaning |
|---|---|---|
| `--min`, `--max` | 1, 8 | Worker limits |
| `--jobs-per-worker` | 100 | Ready jobs per worker |
| `--cooldown` | 60 | Seconds before scaling down |
| `--interval` | 5 | Seconds between readings |
| `--api` | `http://127.0.0.1:8081` | Where the API listens |
| `--once` | | Make one decision, then exit |

Stop it with Ctrl+C. The workers keep running at the last count.

## Live test

Settings: `--min 1 --max 4 --jobs-per-worker 50 --cooldown 30 --interval 3`. One full crawl of
*testsite-catalog* (624 pages, 51 s) was started while 2 workers were running.

```text
autoscaler: 2 workers running
11:22:21 ready=0: 2 -> 1 workers      queue empty for 30 s before the crawl
11:22:36 ready=87: 1 -> 2 workers     crawl started
11:22:46 ready=527: 2 -> 4 workers    the catalog pages added their links
11:23:47 ready=0: 4 -> 3 workers      crawl done; 3 was the most needed during the cooldown
11:24:23 ready=0: 3 -> 1 workers
```

All 624 pages were crawled (each *Unchanged*: same content as the previous crawl).

## Limits

- **More workers do not always help.** Each site has one shared rate limit. Once the workers
  together reach it, more workers only wait (docs/benchmark.md: 4 workers already reach the test
  site's 20 requests per second; a real site at 1 request per second needs only 1).
  The script counts jobs, not sites, so a large crawl of one slow site can start workers that
  mostly wait. `--max` keeps this small.
- It scales on one machine with Docker Compose. In Kubernetes, the same rule would be a
  KEDA scaler on the RabbitMQ queue length.

## Tests

The decision logic has no Docker and no clock of its own, so it is tested directly
(`scripts/test_autoscale.py`, 5 tests, also run in CI):

```powershell
python -m unittest discover -s scripts
```
