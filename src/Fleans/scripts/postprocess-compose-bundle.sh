#!/usr/bin/env bash
# Post-process the output of `aspire publish -t docker-compose` so the resulting bundle is
# usable out of the box: fill .env defaults, rewrite host port bindings to fixed mappings.
#
# Aspire's compose publisher leaves every parameter empty in .env, expecting the operator
# to fill them in before `docker compose up`. That's a poor first-run experience for a
# release-asset bundle, so this script bakes in sensible defaults (version-pinned image refs,
# host:container port mappings). The two passwords are the exception: they are left empty and
# generated on the operator's machine by the bundled init-env.sh.
#
# Usage:
#   ./postprocess-compose-bundle.sh <bundle-dir> <version>
#
# Arguments:
#   bundle-dir : Directory containing docker-compose.yaml + .env produced by aspire publish.
#   version    : Release version (e.g. 0.1.0-beta) — used to tag the GHCR image refs.
#
# Idempotent: only overwrites placeholder lines (`KEY=$`); pre-filled values are preserved
# so operators can re-run aspire publish + this script without losing local edits.
set -euo pipefail

bundle_dir="${1:?bundle-dir required}"
version="${2:?version required}"
env_file="$bundle_dir/.env"
yaml_file="$bundle_dir/docker-compose.yaml"

[ -f "$env_file" ]  || { echo "::error::no .env at $env_file"; exit 1; }
[ -f "$yaml_file" ] || { echo "::error::no docker-compose.yaml at $yaml_file"; exit 1; }

# 1) Image refs — derived from release version. Container repo names track the
#    <ContainerRepository> values in the project csproj files.
fill_default() {
  local key="$1" value="$2"
  if grep -qE "^${key}=$" "$env_file"; then
    # Use a delimiter unlikely to appear in image refs / passwords
    awk -v k="$key" -v v="$value" '
      $0 == k"=" { print k"="v; next }
      { print }
    ' "$env_file" > "$env_file.tmp" && mv "$env_file.tmp" "$env_file"
  fi
}

fill_default FLEANS_CORE_IMAGE       "ghcr.io/nightbaker/fleans-api:${version}"
fill_default FLEANS_MANAGEMENT_IMAGE "ghcr.io/nightbaker/fleans-web:${version}"
fill_default FLEANS_MCP_IMAGE        "ghcr.io/nightbaker/fleans-mcp:${version}"
fill_default FLEANS_WORKER_IMAGE     "ghcr.io/nightbaker/fleans-worker:${version}"
fill_default FLEANS_CORE_PORT        "8080"
fill_default FLEANS_MANAGEMENT_PORT  "8080"
fill_default FLEANS_MCP_PORT         "8080"
fill_default CLUSTER_CLUSTER_ID      "fleans"
fill_default CLUSTER_SERVICE_ID      "fleans"
# No passwords: a secret generated here would sit in a public release asset, the same for
# everyone who downloads the release (#1184). ORLEANS_REDIS_PASSWORD and POSTGRES_PASSWORD
# stay empty, the bundle carries init-env.sh, which generates them on the operator's machine,
# and §2b makes Compose refuse to start while either is missing.
cp "$(dirname "$0")/compose-bundle/init-env.sh" "$bundle_dir/init-env.sh"
chmod +x "$bundle_dir/init-env.sh"
# The bundle starts without authentication so it works as downloaded. The hosts refuse to do
# that silently: the opt-out is spelled out here, next to the AUTH_* settings that replace it.
fill_default AUTH_ALLOW_ANONYMOUS    "true"
# Host interface the published ports bind to. Loopback by default: an unauthenticated admin UI
# and API must not be reachable from the network unless the operator decides so.
grep -q '^FLEANS_BIND_ADDRESS=' "$env_file" || printf 'FLEANS_BIND_ADDRESS=127.0.0.1\n' >> "$env_file"

# 2) Host-port mappings — Aspire emits `ports: ["${FLEANS_CORE_PORT}"]` which Compose treats
#    as "random host port → container port". Rewrite to fixed host bindings so the documented
#    `localhost:8080` (Web admin UI) and `localhost:8081` (API) URLs work out of the box.
#    Web is the primary user-facing service and gets 8080; API exposes the REST surface for
#    automation/CI on 8081. MCP stays internal-only by default. Container-side stays
#    parameterised via .env; only the host side is fixed. Both bind to FLEANS_BIND_ADDRESS
#    (.env, default 127.0.0.1); 0.0.0.0 publishes them on every interface.
sed -i.bak \
  -e 's|^      - "${FLEANS_MANAGEMENT_PORT}"$|      - "${FLEANS_BIND_ADDRESS:-127.0.0.1}:8080:${FLEANS_MANAGEMENT_PORT}"|' \
  -e 's|^      - "${FLEANS_CORE_PORT}"$|      - "${FLEANS_BIND_ADDRESS:-127.0.0.1}:8081:${FLEANS_CORE_PORT}"|' \
  "$yaml_file"
rm -f "$yaml_file.bak"
#    The API image also serves cleartext HTTP/2 (h2c) on 8082 for native gRPC clients (#1215,
#    Fleans__Grpc__H2cPort in the image). Aspire doesn't know that port, so publish it here on
#    host 8082, next to the API's 8081.
h2c_line='      - "${FLEANS_BIND_ADDRESS:-127.0.0.1}:8082:8082"'
if ! grep -qF "$h2c_line" "$yaml_file"; then
  awk -v add="$h2c_line" '
    { print }
    $0 == "      - \"${FLEANS_BIND_ADDRESS:-127.0.0.1}:8081:${FLEANS_CORE_PORT}\"" { print add }
  ' "$yaml_file" > "$yaml_file.tmp" && mv "$yaml_file.tmp" "$yaml_file"
fi
grep -qF "$h2c_line" "$yaml_file" || { echo "::error::fleans-core h2c port 8082 not published in $yaml_file"; exit 1; }

# 2b) Required passwords: on the two services that own a password, `${VAR}` becomes
#     `${VAR:?message}`, so `docker compose up` stops with the message instead of starting
#     Redis and Postgres with an empty password. Only those two lines: Compose prints one
#     error per reference, and the connection strings would add 28 more.
msg='is not set. Run ./init-env.sh once before the first docker compose up'
sed -i.bak \
  -e "s|^      REDIS_PASSWORD: \"\${ORLEANS_REDIS_PASSWORD}\"$|      REDIS_PASSWORD: \"\${ORLEANS_REDIS_PASSWORD:?${msg}}\"|" \
  -e "s|^      POSTGRES_PASSWORD: \"\${POSTGRES_PASSWORD}\"$|      POSTGRES_PASSWORD: \"\${POSTGRES_PASSWORD:?${msg}}\"|" \
  "$yaml_file"
rm -f "$yaml_file.bak"
for key in ORLEANS_REDIS_PASSWORD POSTGRES_PASSWORD; do
  grep -q "\${${key}:?" "$yaml_file" || { echo "::error::$key is not marked required in $yaml_file"; exit 1; }
done

# 3) POSTGRES_DB — Aspire's `.AddDatabase("fleans")` produces a connection string that
#    references the "fleans" database, but the compose publisher does NOT emit a
#    POSTGRES_DB environment variable on the postgres service. The official postgres image
#    only creates a database matching POSTGRES_DB on first init, so without this the silos
#    would crash with `database "fleans" does not exist`.
if grep -q '^  postgres:' "$yaml_file" && ! grep -q '^      POSTGRES_DB:' "$yaml_file"; then
  awk '
    /^  postgres:$/ { in_pg = 1 }
    in_pg && /^      POSTGRES_USER:/ {
      print "      POSTGRES_DB: \"fleans\""
      in_pg = 0
    }
    { print }
  ' "$yaml_file" > "$yaml_file.tmp" && mv "$yaml_file.tmp" "$yaml_file"
fi

# Helper: does the named service block already contain a given top-level key?
# Used for idempotency on §4 and §5 so re-running the script (or operators who
# hand-edited the bundle) doesn't get their config clobbered.
service_has_key() {
  local file="$1" svc="$2" key="$3"
  awk -v svc_line="  $svc:" -v key_pat="^    $key:" '
    $0 == svc_line { in_svc = 1; next }
    in_svc && /^  [A-Za-z]/ { in_svc = 0 }
    in_svc && $0 ~ key_pat { found = 1 }
    END { exit found ? 0 : 1 }
  ' "$file"
}

# 4) postgres healthcheck — required so the `depends_on { condition: service_healthy }`
#    we add in §5 has a source of truth. Without this, fleans-* services boot in parallel
#    with postgres and crash their EF Core migration at startup with `Connection refused`
#    when postgres hasn't opened TCP yet. The crash zombies the .NET process at 99% CPU
#    (other DI services prevent clean exit), leaving the container "Up" but unresponsive.
if grep -q '^  postgres:' "$yaml_file" && ! service_has_key "$yaml_file" postgres healthcheck; then
  awk '
    /^  postgres:$/ { in_pg = 1 }
    in_pg && /^    image:/ {
      print
      print "    healthcheck:"
      print "      test: [\"CMD-SHELL\", \"pg_isready -U postgres -d fleans\"]"
      print "      interval: 5s"
      print "      timeout: 3s"
      print "      retries: 30"
      print "      start_period: 5s"
      in_pg = 0
      next
    }
    { print }
  ' "$yaml_file" > "$yaml_file.tmp" && mv "$yaml_file.tmp" "$yaml_file"
fi

# 5) Upgrade `depends_on { postgres: condition: service_started }` (Aspire's default)
#    to `condition: service_healthy` so the §4 healthcheck is actually consulted. Without
#    this, the existing depends_on only waits for postgres's CONTAINER to launch, not for
#    postgres to be accepting connections — the race window is ~10-15s on first-init.
#    Targets a 2-line YAML pattern: "      postgres:\n        condition: \"service_started\"".
awk '
  /^      postgres:$/ { saw_pg = 1; print; next }
  saw_pg && /^        condition: "service_started"$/ {
    print "        condition: \"service_healthy\""
    saw_pg = 0
    next
  }
  { saw_pg = 0; print }
' "$yaml_file" > "$yaml_file.tmp" && mv "$yaml_file.tmp" "$yaml_file"

# 6) restart: on-failure on every fleans-* service — self-heals on transient failures
#    (e.g., postgres restart mid-run). Aspire does NOT emit any restart policy by default,
#    so a crash anywhere downstream of startup is permanent until the operator intervenes.
for svc in fleans-core fleans-management fleans-mcp fleans-worker; do
  if grep -q "^  ${svc}:" "$yaml_file" && ! service_has_key "$yaml_file" "$svc" restart; then
    awk -v svc="$svc" '
      $0 == "  " svc ":" { in_svc = 1 }
      in_svc && /^    image:/ {
        print
        print "    restart: on-failure"
        in_svc = 0
        next
      }
      { print }
    ' "$yaml_file" > "$yaml_file.tmp" && mv "$yaml_file.tmp" "$yaml_file"
  fi
done

# 7) Graceful stop on every silo (fleans-core, fleans-worker): Compose's default 10 s stop
#    timeout SIGKILLs a silo before it leaves the membership table, which leaves a stale
#    Active row that blocks the next start. Mirror the Helm chart: 60 s to stop, .NET host
#    shutdown timeout 10 s shorter.
for svc in fleans-core fleans-worker; do
  if grep -q "^  ${svc}:" "$yaml_file" && ! service_has_key "$yaml_file" "$svc" stop_grace_period; then
    awk -v svc="$svc" '
      $0 == "  " svc ":" { in_svc = 1 }
      in_svc && /^    image:/ { print; print "    stop_grace_period: 60s"; next }
      in_svc && /^    environment:$/ { print; print "      shutdownTimeoutSeconds: \"50\""; in_svc = 0; next }
      in_svc && /^  [A-Za-z]/ && $0 != "  " svc ":" { in_svc = 0 }
      { print }
    ' "$yaml_file" > "$yaml_file.tmp" && mv "$yaml_file.tmp" "$yaml_file"
  fi
done

echo "Compose bundle post-processed at $bundle_dir (version=$version)."
