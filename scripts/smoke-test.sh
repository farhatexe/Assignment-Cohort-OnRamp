#!/usr/bin/env bash
# Starts the API, web UI and test site with Docker Compose and checks that they answer:
# health, authentication (401 without a token, then a real login), and the site list.
# Used by CI; you can run it locally too (Git Bash on Windows): ./scripts/smoke-test.sh
set -euo pipefail

API=${API_URL:-http://127.0.0.1:${API_PORT:-8081}}
WEB=${WEB_URL:-http://127.0.0.1:${WEB_PORT:-8080}}
TESTSITE=${TESTSITE_URL:-http://127.0.0.1:${TESTSITE_PORT:-8090}}

fail() { echo "SMOKE TEST FAILED: $*" >&2; exit 1; }
check() { echo "ok - $*"; }

docker compose up -d --build --wait --wait-timeout 300 api web testsite

curl -fsS "$API/health" | grep -q '"status":"healthy"' || fail "API /health is not healthy"
check "API is healthy (database, Redis and queue reachable)"

status=$(curl -s -o /dev/null -w '%{http_code}' "$API/sites")
[ "$status" = 401 ] || fail "GET /sites without a token returned $status, expected 401"
check "API refuses calls without a token (401)"

password=$(docker compose exec -T api sh -c '. /secrets/env && printf %s "$ADMIN_PASSWORD"')
token=$(curl -fsS -X POST "$API/auth/token" -H 'Content-Type: application/json' \
    -d "{\"userName\":\"admin\",\"password\":\"$password\"}" | sed -n 's/.*"accessToken":"\([^"]*\)".*/\1/p')
[ -n "$token" ] || fail "admin login did not return a token"
check "admin can log in"

curl -fsS "$API/sites" -H "Authorization: Bearer $token" | grep -q '"testsite-catalog"' || fail "GET /sites did not list the configured sites"
check "API lists the sites from config/sites.json"

curl -fsS -o /dev/null "$API/swagger/index.html" || fail "Swagger UI not served"
check "Swagger UI is served"

curl -fsS "$WEB/login" | grep -q 'Log in' || fail "web UI login page not served"
check "web UI login page is served"

curl -fsS "$TESTSITE/robots.txt" | grep -q 'Disallow' || fail "test site not serving robots.txt"
check "test site is up"

echo "Smoke test passed."
