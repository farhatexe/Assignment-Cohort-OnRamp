#!/usr/bin/env python3
"""Scaling benchmark: crawl the same 624-page test catalog with 1, 2, 4 (and 8) workers.

For each worker count it scales the worker service, waits until exactly that many
workers report a heartbeat, then runs the crawl several times and records:
elapsed time, pages per minute, retries / dead letters / errors, the requests the
test site actually received and the busiest one-second window (rate-limit check).

Needs only Python 3 (standard library) and a running stack:
    docker compose up --build -d
    python scripts/benchmark.py                      # 1 2 4 8 workers, 3 runs each
    python scripts/benchmark.py --workers 1 2 4 --runs 1

Writes docs/benchmark/results.json, results.csv and chart.svg.
"""

from __future__ import annotations

import argparse
import csv
import datetime as dt
import json
import os
import platform
import statistics
import subprocess
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent


# ---------------------------------------------------------------- HTTP helpers

def call(method: str, url: str, body: dict | None = None, token: str | None = None) -> dict | list | None:
    data = None if body is None else json.dumps(body).encode()
    request = urllib.request.Request(url, data=data, method=method)
    request.add_header("Accept", "application/json")
    if data is not None:
        request.add_header("Content-Type", "application/json")
    if token:
        request.add_header("Authorization", f"Bearer {token}")
    with urllib.request.urlopen(request, timeout=30) as response:
        text = response.read().decode()
        return json.loads(text) if text else None


def compose(*args: str) -> str:
    result = subprocess.run(["docker", "compose", *args], cwd=ROOT, capture_output=True, text=True, check=True)
    return result.stdout


def admin_password() -> str:
    if os.environ.get("ADMIN_PASSWORD"):
        return os.environ["ADMIN_PASSWORD"]
    # The generated password lives in the stack's secrets volume.
    return compose("exec", "-T", "api", "sh", "-c", '. /secrets/env && printf %s "$ADMIN_PASSWORD"')


def log(message: str) -> None:
    print(f"[{dt.datetime.now():%H:%M:%S}] {message}", flush=True)


# ---------------------------------------------------------------- benchmark steps

def scale_workers(count: int, api: str) -> None:
    log(f"scaling to {count} worker(s)")
    compose("up", "-d", "--wait", "--scale", f"worker={count}", "worker")
    # Removed workers drop off when their heartbeat expires (15 s); new ones appear within 5 s.
    deadline = time.time() + 90
    while time.time() < deadline:
        active = call("GET", f"{api}/health")["activeWorkers"]
        if active == count:
            return
        time.sleep(2)
    raise RuntimeError(f"expected {count} active workers, /health still reports {active}")


def wait_until_queue_empty(api: str, token: str) -> None:
    for _ in range(120):
        if call("GET", f"{api}/stats", token=token)["queue"]["total"] == 0:
            return
        time.sleep(1)
    raise RuntimeError("queue did not drain")


def run_crawl(api: str, testsite: str, token: str, site: str) -> dict:
    wait_until_queue_empty(api, token)
    call("POST", f"{testsite}/_control/reset")
    before = call("GET", f"{api}/stats", token=token)["counters"]

    crawl = call("POST", f"{api}/crawls", {"site": site, "mode": "Full"}, token=token)
    crawl_id = crawl["id"]
    while True:
        time.sleep(1)
        progress = call("GET", f"{api}/crawls/{crawl_id}", token=token)
        if progress["crawl"]["status"] != "Running":
            break

    after = call("GET", f"{api}/stats", token=token)["counters"]
    served = call("GET", f"{testsite}/_control/stats")
    info = progress["crawl"]
    elapsed = (parse_time(info["completedAt"]) - parse_time(info["startedAt"])).total_seconds()
    delta = {k: after.get(k, 0) - before.get(k, 0) for k in after}
    return {
        "crawlId": crawl_id,
        "status": info["status"],
        "elapsedSeconds": round(elapsed, 1),
        "urls": progress["done"],
        "pagesPerMinute": round(progress["done"] / elapsed * 60, 1),
        "taskStatus": progress["counts"],
        # "retried" counts every re-publish: real retries (429/5xx/timeouts) AND jobs parked by the rate limiter.
        "retriedOrParked": delta.get("retried", 0),
        "deadLettered": delta.get("deadlettered", 0),
        "unexpectedErrors": delta.get("errors", 0),
        "requestsReceivedBySite": served["total"],
        "responsesByStatus": served["byStatus"],
        "busiestOneSecondWindow": served["maxRequestsInOneSecond"],
    }


def parse_time(value: str) -> dt.datetime:
    return dt.datetime.fromisoformat(value.replace("Z", "+00:00"))


def environment(site_info: dict) -> dict:
    docker = json.loads(subprocess.run(["docker", "info", "--format", "{{json .}}"],
                                       capture_output=True, text=True, check=True).stdout)
    return {
        "date": dt.date.today().isoformat(),
        "host": f"{platform.system()} {platform.release()}",
        "hostCpu": platform.processor() or "unknown",
        "hostLogicalCpus": os.cpu_count(),
        "dockerVersion": docker.get("ServerVersion"),
        "dockerOs": docker.get("OperatingSystem"),
        "dockerCpus": docker.get("NCPU"),
        "dockerMemoryGb": round(docker.get("MemTotal", 0) / 1024 ** 3, 1),
        "database": "PostgreSQL 17",
        "site": site_info["key"],
        "siteRequestsPerSecond": site_info["requestsPerSecond"],
        "simulatedServerLatencyMs": 100,
        "workerConcurrency": 1,
    }


# ---------------------------------------------------------------- output

def summarize(runs: list[dict]) -> list[dict]:
    rows = []
    for workers in sorted({r["workers"] for r in runs}):
        mine = [r for r in runs if r["workers"] == workers]
        rows.append({
            "workers": workers,
            "runs": len(mine),
            "medianElapsedSeconds": statistics.median(r["elapsedSeconds"] for r in mine),
            "medianPagesPerMinute": statistics.median(r["pagesPerMinute"] for r in mine),
            "urls": mine[0]["urls"],
            "retriedOrParked": sum(r["retriedOrParked"] for r in mine),
            "deadLettered": sum(r["deadLettered"] for r in mine),
            "unexpectedErrors": sum(r["unexpectedErrors"] for r in mine),
            "maxBusiestOneSecondWindow": max(r["busiestOneSecondWindow"] for r in mine),
        })
    base = rows[0]["medianPagesPerMinute"]
    for row in rows:
        row["speedup"] = round(row["medianPagesPerMinute"] / base, 2)
    return rows


def write_csv(path: Path, runs: list[dict]) -> None:
    fields = ["workers", "run", "elapsedSeconds", "urls", "pagesPerMinute", "retriedOrParked",
              "deadLettered", "unexpectedErrors", "requestsReceivedBySite", "busiestOneSecondWindow"]
    with path.open("w", newline="", encoding="utf-8") as f:
        writer = csv.DictWriter(f, fieldnames=fields, extrasaction="ignore", lineterminator="\n")
        writer.writeheader()
        writer.writerows(runs)


def write_chart(path: Path, summary: list[dict], rate_limit_per_minute: float) -> None:
    """Column chart: median pages per minute per worker count, with the site's rate limit as a reference line."""
    width, height = 640, 360
    left, right, top, bottom = 64, 24, 48, 56
    plot_w, plot_h = width - left - right, height - top - bottom
    peak = max([r["medianPagesPerMinute"] for r in summary] + [rate_limit_per_minute])
    y_max = ((int(peak * 1.15) // 200) + 1) * 200

    def y(value: float) -> float:
        return top + plot_h - value / y_max * plot_h

    band = plot_w / len(summary)
    bar = 24
    parts = [
        f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {width} {height}" width="{width}" height="{height}" '
        'role="img" aria-labelledby="t d" font-family="system-ui, -apple-system, Segoe UI, sans-serif">',
        '<title id="t">Pages per minute by number of workers</title>',
        '<desc id="d">' + "; ".join(f'{r["workers"]} workers: {r["medianPagesPerMinute"]:.0f} pages per minute'
                                     for r in summary) + f'; site rate limit {rate_limit_per_minute:.0f} pages per minute</desc>',
        '<style>.surface{fill:#ffffff}.grid{stroke:#e6e6e6}.ref{stroke:#666666}.bar{fill:#257de0}'
        '.text{fill:#191919}.muted{fill:#666666}'
        '@media (prefers-color-scheme: dark){.surface{fill:#191919}.grid{stroke:#333333}.ref{stroke:#9c9c9c}'
        '.bar{fill:#338ced}.text{fill:#efefef}.muted{fill:#9c9c9c}}</style>',
        f'<rect class="surface" width="{width}" height="{height}" rx="8"/>',
        f'<text class="text" x="{left}" y="28" font-size="15" font-weight="600">Pages per minute (median of runs)</text>',
    ]
    for tick in range(0, y_max + 1, 200):
        parts.append(f'<line class="grid" x1="{left}" x2="{width - right}" y1="{y(tick):.1f}" y2="{y(tick):.1f}" stroke-width="1"/>')
        parts.append(f'<text class="muted" x="{left - 8}" y="{y(tick) + 4:.1f}" font-size="12" text-anchor="end">{tick}</text>')

    for i, row in enumerate(summary):
        cx = left + band * i + band / 2
        value = row["medianPagesPerMinute"]
        top_y, base_y = y(value), y(0)
        r = 4
        # 4px rounded data end, square at the baseline.
        parts.append(
            f'<path class="bar" d="M{cx - bar / 2:.1f},{base_y:.1f} V{top_y + r:.1f} Q{cx - bar / 2:.1f},{top_y:.1f} {cx - bar / 2 + r:.1f},{top_y:.1f} '
            f'H{cx + bar / 2 - r:.1f} Q{cx + bar / 2:.1f},{top_y:.1f} {cx + bar / 2:.1f},{top_y + r:.1f} V{base_y:.1f} Z"/>')
        parts.append(f'<text class="text" x="{cx:.1f}" y="{top_y - 8:.1f}" font-size="12" text-anchor="middle">'
                     f'{value:.0f} (×{row["speedup"]:.2f})</text>')
        parts.append(f'<text class="muted" x="{cx:.1f}" y="{height - bottom + 20:.1f}" font-size="12" text-anchor="middle">'
                     f'{row["workers"]} worker{"s" if row["workers"] > 1 else ""}</text>')

    ry = y(rate_limit_per_minute)
    parts.append(f'<line class="ref" x1="{left}" x2="{width - right}" y1="{ry:.1f}" y2="{ry:.1f}" stroke-width="1.5"/>')
    # Label on the left, above the line: the tallest columns (and their values) are on the right.
    parts.append(f'<text class="muted" x="{left + 8}" y="{ry - 6:.1f}" font-size="12" text-anchor="start">'
                 f'site rate limit: {rate_limit_per_minute:.0f} requests/min</text>')
    parts.append(f'<text class="muted" x="{left + plot_w / 2:.1f}" y="{height - 12}" font-size="12" text-anchor="middle">'
                 'Worker containers (1 job at a time each)</text>')
    parts.append('</svg>')
    path.write_text("\n".join(parts) + "\n", encoding="utf-8", newline="\n")


# ---------------------------------------------------------------- main

def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--workers", type=int, nargs="+", default=[1, 2, 4, 8])
    parser.add_argument("--runs", type=int, default=3, help="crawls per worker count (the median is charted)")
    parser.add_argument("--site", default="testsite-catalog")
    parser.add_argument("--api", default=f"http://127.0.0.1:{os.environ.get('API_PORT', '8081')}")
    parser.add_argument("--testsite", default=f"http://127.0.0.1:{os.environ.get('TESTSITE_PORT', '8090')}")
    parser.add_argument("--out", default=str(ROOT / "docs" / "benchmark"))
    parser.add_argument("--chart-only", action="store_true", help="redraw the chart from an existing results.json")
    args = parser.parse_args()
    out = Path(args.out)

    if args.chart_only:
        data = json.loads((out / "results.json").read_text(encoding="utf-8"))
        write_chart(out / "chart.svg", data["summary"], data["environment"]["siteRequestsPerSecond"] * 60)
        return 0

    token = call("POST", f"{args.api}/auth/token", {"userName": "admin", "password": admin_password()})["accessToken"]
    site = next(s for s in call("GET", f"{args.api}/sites", token=token) if s["key"] == args.site)
    env = environment(site)
    log(f"environment: {env}")

    runs: list[dict] = []
    for index, workers in enumerate(args.workers):
        scale_workers(workers, args.api)
        if index == 0:
            log("warm-up crawl (not recorded): first crawl creates the documents, later ones find them unchanged")
            run_crawl(args.api, args.testsite, token, args.site)
        for run in range(1, args.runs + 1):
            result = {"workers": workers, "run": run, **run_crawl(args.api, args.testsite, token, args.site)}
            runs.append(result)
            log(f"{workers} worker(s), run {run}: {result['urls']} URLs in {result['elapsedSeconds']} s = "
                f"{result['pagesPerMinute']} pages/min, busiest second {result['busiestOneSecondWindow']} requests, "
                f"retried/parked {result['retriedOrParked']}, dead-lettered {result['deadLettered']}")

    scale_workers(2, args.api)  # back to the default
    summary = summarize(runs)
    out.mkdir(parents=True, exist_ok=True)
    (out / "results.json").write_text(json.dumps({"environment": env, "summary": summary, "runs": runs}, indent=2) + "\n",
                                      encoding="utf-8", newline="\n")
    write_csv(out / "results.csv", runs)
    write_chart(out / "chart.svg", summary, site["requestsPerSecond"] * 60)
    log(f"results written to {out}")
    for row in summary:
        log(f"  {row}")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (urllib.error.URLError, subprocess.CalledProcessError, RuntimeError) as error:
        print(f"benchmark failed: {error}", file=sys.stderr)
        sys.exit(1)
