#!/usr/bin/env python3
"""Export cleaned documents through the API (GET /export) into one JSON Lines file per site.

Each line is one document: id, url, site, title, blocks, fields, contentHash, crawledAt,
version, isRemoved and previousVersions (older versions, oldest first).

    python scripts/export.py                         # every configured site -> samples/
    python scripts/export.py --site testsite-pages --out exports

Needs only Python 3 and a running stack (docker compose up -d).
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent


def request(method: str, url: str, token: str | None = None, body: dict | None = None) -> urllib.request.Request:
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(url, data=data, method=method)
    if data is not None:
        req.add_header("Content-Type", "application/json")
    if token:
        req.add_header("Authorization", f"Bearer {token}")
    return req


def get_json(req: urllib.request.Request):
    with urllib.request.urlopen(req, timeout=30) as response:
        return json.loads(response.read().decode())


REQUIRED = ("id", "url", "site", "title", "blocks", "contentHash", "crawledAt", "version")


def problems(document: dict) -> list[str]:
    """The spec's minimum fields for a cleaned document, checked again on the exported file."""
    found = [f"missing {name}" for name in REQUIRED if document.get(name) in (None, "", [])]
    if not re.fullmatch(r"[0-9a-f]{64}", document.get("contentHash", "")):
        found.append("contentHash is not a SHA-256 hex string")
    if [v["version"] for v in document.get("previousVersions", [])] != list(range(1, document.get("version", 1))):
        found.append("previousVersions are not versions 1..version-1")
    return found


def password(user: str) -> str:
    variable = f"{user.upper()}_PASSWORD"
    if os.environ.get(variable):
        return os.environ[variable]
    # The generated password lives in the stack's secrets volume.
    return subprocess.run(["docker", "compose", "exec", "-T", "api", "sh", "-c", f'. /secrets/env && printf %s "${variable}"'],
                          cwd=ROOT, capture_output=True, text=True, check=True).stdout


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--site", action="append", help="site key (repeatable); default: every configured site")
    parser.add_argument("--out", default=str(ROOT / "samples"))
    parser.add_argument("--api", default=f"http://127.0.0.1:{os.environ.get('API_PORT', '8081')}")
    parser.add_argument("--user", default="viewer", help="export needs only the viewer role")
    args = parser.parse_args()

    token = get_json(request("POST", f"{args.api}/auth/token", body={"userName": args.user, "password": password(args.user)}))["accessToken"]
    sites = args.site or [s["key"] for s in get_json(request("GET", f"{args.api}/sites", token))]
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)

    failed = False
    print(f"{'site':<20} {'documents':>9} {'with history':>12} {'max version':>11}  file")
    for site in sites:
        target = out / f"{site}.jsonl"
        documents = with_history = max_version = 0
        invalid: list[str] = []
        with urllib.request.urlopen(request("GET", f"{args.api}/export?site={site}", token), timeout=300) as response, \
                target.open("wb") as file:
            for line in response:
                file.write(line)
                document = json.loads(line)
                documents += 1
                with_history += bool(document["previousVersions"])
                max_version = max(max_version, document["version"])
                invalid += [f"{document.get('url')}: {p}" for p in problems(document)]
        print(f"{site:<20} {documents:>9} {with_history:>12} {max_version:>11}  {target.relative_to(ROOT) if target.is_relative_to(ROOT) else target}")
        for line in invalid:
            print(f"  INVALID {line}")
        failed = failed or bool(invalid)
    print("some documents are invalid" if failed else "every exported document has the required fields")
    return 1 if failed else 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (urllib.error.URLError, subprocess.CalledProcessError) as error:
        print(f"export failed: {error}", file=sys.stderr)
        sys.exit(1)
