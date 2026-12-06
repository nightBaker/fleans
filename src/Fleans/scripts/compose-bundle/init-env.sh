#!/usr/bin/env bash
# Generates this installation's own Redis and Postgres passwords in .env.
#
# The bundle ships without them: a password inside a public release asset would be the same
# for everyone who downloads it. Run this once, before the first `docker compose up`.
# Compose refuses to start until both passwords are set.
#
# Safe to run again: a password that is already set is kept. Postgres stores its password
# when it first creates its volume, so changing POSTGRES_PASSWORD in .env later does not
# change the database's password.
set -euo pipefail

env_file="$(cd "$(dirname "$0")" && pwd)/.env"
[ -f "$env_file" ] || { echo "No .env next to this script ($env_file)." >&2; exit 1; }

# 48 hexadecimal characters (192 bits): safe unquoted in .env, a connection string and a URL.
gen_secret() {
  if command -v openssl >/dev/null 2>&1; then
    openssl rand -hex 24
  else
    head -c 24 /dev/urandom | od -An -tx1 | tr -d ' \n'
  fi
}

for key in ORLEANS_REDIS_PASSWORD POSTGRES_PASSWORD; do
  if grep -qE "^${key}=.+" "$env_file"; then
    echo "$key is already set: kept."
    continue
  fi
  secret="$(gen_secret)"
  [ "${#secret}" -eq 48 ] || { echo "Could not generate a password for $key." >&2; exit 1; }
  if grep -qE "^${key}=$" "$env_file"; then
    awk -v k="$key" -v v="$secret" '$0 == k"=" { print k"="v; next } { print }' "$env_file" > "$env_file.tmp"
    mv "$env_file.tmp" "$env_file"
  else
    printf '%s=%s\n' "$key" "$secret" >> "$env_file"
  fi
  echo "$key generated."
done

chmod 600 "$env_file" 2>/dev/null || true
echo "Done. Start the stack with: docker compose up -d"
