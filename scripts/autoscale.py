#!/usr/bin/env python3
"""Autoscaler for the worker service, driven by the length of the job queue.

Docker Compose cannot scale a service by itself, so this small loop does it from the host:

    every few seconds:  read the queue from GET /health (no login needed)
                        decide how many workers there should be
                        docker compose up -d --no-recreate --scale worker=N worker

Scaling up happens at once. Scaling down waits until fewer workers have been enough for a
whole cooldown period, so a short pause between crawls does not stop workers. A stopped worker
finishes its current page first (stop_grace_period); anything unfinished is redelivered.

Usage (the stack must be running):
    python scripts/autoscale.py                       # 1 to 8 workers, 100 ready jobs per worker
    python scripts/autoscale.py --min 2 --max 4 --jobs-per-worker 50 --cooldown 120
    python scripts/autoscale.py --once                # one decision, then exit

More workers do not always help: every site has one shared rate limit, so the speed of a crawl
of one site stops growing once the workers together reach that limit (docs/benchmark.md).
"""
from __future__ import annotations

import argparse
import json
import math
import subprocess
import sys
import time
import urllib.error
import urllib.request
from dataclasses import dataclass
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent


@dataclass(frozen=True)
class Policy:
    min_workers: int = 1
    max_workers: int = 8
    jobs_per_worker: int = 100
    cooldown_seconds: float = 60


def wanted_workers(ready_jobs: int, policy: Policy) -> int:
    """How many workers the queue asks for: one per `jobs_per_worker` ready jobs, within the limits."""
    wanted = math.ceil(ready_jobs / policy.jobs_per_worker) if ready_jobs > 0 else 0
    return max(policy.min_workers, min(policy.max_workers, wanted))


@dataclass
class Autoscaler:
    """Turns queue readings into a worker count. Pure logic: no Docker, no clock of its own."""

    policy: Policy
    current: int
    _low_since: float | None = None   # when the queue first asked for fewer workers
    _low_peak: int = 0                # the most workers asked for since then

    def decide(self, ready_jobs: int, now: float) -> int:
        wanted = wanted_workers(ready_jobs, self.policy)
        if wanted >= self.current:
            self._low_since = None
            self.current = wanted        # scale up (or stay) at once
            return self.current

        if self._low_since is None:      # start the cooldown
            self._low_since, self._low_peak = now, wanted
            return self.current

        self._low_peak = max(self._low_peak, wanted)
        if now - self._low_since >= self.policy.cooldown_seconds:
            self.current = self._low_peak  # the most the queue needed during the cooldown
            self._low_since = None
        return self.current


def health(api: str) -> dict:
    with urllib.request.urlopen(f"{api}/health", timeout=10) as response:
        return json.loads(response.read().decode())


def running_workers() -> int:
    result = subprocess.run(["docker", "compose", "ps", "--quiet", "--status", "running", "worker"],
                            cwd=ROOT, capture_output=True, text=True, check=True)
    return len(result.stdout.split())


def scale_to(count: int) -> None:
    subprocess.run(["docker", "compose", "up", "-d", "--no-recreate", "--scale", f"worker={count}", "worker"],
                   cwd=ROOT, capture_output=True, text=True, check=True)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--api", default="http://127.0.0.1:8081")
    parser.add_argument("--min", type=int, default=Policy.min_workers, dest="min_workers")
    parser.add_argument("--max", type=int, default=Policy.max_workers, dest="max_workers")
    parser.add_argument("--jobs-per-worker", type=int, default=Policy.jobs_per_worker)
    parser.add_argument("--cooldown", type=float, default=Policy.cooldown_seconds, help="seconds before scaling down")
    parser.add_argument("--interval", type=float, default=5, help="seconds between readings")
    parser.add_argument("--once", action="store_true", help="make one decision and exit")
    args = parser.parse_args()
    if not 1 <= args.min_workers <= args.max_workers or args.jobs_per_worker < 1:
        parser.error("need 1 <= --min <= --max and --jobs-per-worker >= 1")

    policy = Policy(args.min_workers, args.max_workers, args.jobs_per_worker, args.cooldown)
    scaler = Autoscaler(policy, current=running_workers())
    print(f"autoscaler: {scaler.current} workers running; policy {policy}", flush=True)
    try:
        while True:
            queue = health(args.api)["queueLength"]
            before = scaler.current
            after = scaler.decide(queue["ready"], time.monotonic())
            stamp = time.strftime("%H:%M:%S")
            if after != before:
                print(f"{stamp} ready={queue['ready']} retrying={queue['retrying']}: {before} -> {after} workers", flush=True)
                scale_to(after)
            if args.once:
                return 0
            time.sleep(args.interval)
    except KeyboardInterrupt:
        return 0
    except (urllib.error.URLError, subprocess.CalledProcessError, KeyError) as error:
        print(f"autoscaler stopped: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
