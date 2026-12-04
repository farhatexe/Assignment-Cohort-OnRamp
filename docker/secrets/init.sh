#!/bin/sh
# Runs once before the other containers start (the "secrets" service).
# The repository holds no passwords. On the first start, a random value is generated for
# every secret and kept in the "secrets" volume, so later starts reuse it.
# A value set in .env always wins (it overrides the stored one).
# Values are letters and digits only, so they are safe in URLs and connection strings.
set -eu

FILE=/secrets/env
touch "$FILE"

stored() { sed -n "s/^export $1='\(.*\)'\$/\1/p" "$FILE" | head -n 1; }
random() { tr -dc 'A-Za-z0-9' < /dev/urandom | head -c "$1"; }

NEW=$(mktemp)
for spec in POSTGRES_PASSWORD:24 SQLSERVER_PASSWORD:24 RABBITMQ_PASSWORD:24 REDIS_PASSWORD:24 \
            JWT_KEY:48 ADMIN_PASSWORD:16 VIEWER_PASSWORD:16; do
    name=${spec%%:*}
    length=${spec##*:}
    value=$(eval "printf '%s' \"\${$name:-}\"")
    [ -n "$value" ] || value=$(stored "$name")
    # SQL Server wants upper case, lower case and digits: the "Aa1" prefix guarantees them.
    [ -n "$value" ] || value=$([ "$name" = SQLSERVER_PASSWORD ] && printf 'Aa1')$(random "$length")
    printf "export %s='%s'\n" "$name" "$value" >> "$NEW"
done

mv "$NEW" "$FILE"
chmod 644 "$FILE"   # read by the other containers, which run as non-root users
. "$FILE"

echo "Secrets ready (stored in the 'secrets' volume)."
echo "Web UI login:  admin / ${ADMIN_PASSWORD}   viewer / ${VIEWER_PASSWORD}"
echo "Set ADMIN_PASSWORD / VIEWER_PASSWORD in .env to choose your own."
