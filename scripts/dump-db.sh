#!/usr/bin/env sh
# Phase 2 deliverable R7: a dump of the whole database (pg_dump custom format, compressed).
# The Users rows (password hashes) are left out; their table is kept, empty. Restore: docs/phase2/database-dump.md.
#   sh scripts/dump-db.sh [output file]     (default artifacts/scraper-db-YYYYMMDD.dump; artifacts/ is not in git)
set -eu
out="${1:-artifacts/scraper-db-$(date +%Y%m%d).dump}"
mkdir -p "$(dirname "$out")"
docker compose exec -T postgres pg_dump -U scraper -d scraper --format=custom --compress=6 --exclude-table-data='"Users"' > "$out"
docker compose exec -T postgres pg_restore --list < "$out" > /dev/null # the file is a complete archive
echo "$out: $(du -h "$out" | cut -f1)"
