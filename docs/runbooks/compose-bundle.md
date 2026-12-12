# Compose-bundle post-processing

`aspire publish -t docker-compose` emits a YAML that is structurally correct but unusable out of the box:

- Every parameter (image refs, ports, secrets) ships as an empty `${VAR}` placeholder.
- Host-port mappings are random.
- `POSTGRES_DB` is missing, so Aspire's `AddDatabase("fleans")` connection string targets a database that never gets created.
- There are no `depends_on` / healthcheck declarations, so on cold start `fleans-core` can race postgres and crash its EF Core migration with `Connection refused` (the .NET process then zombies at 99% CPU because other DI services prevent clean exit, leaving the container "Up" but unresponsive — discovered while smoke-testing v0.1.0).

The release pipeline runs `src/Fleans/scripts/postprocess-compose-bundle.sh out/compose <version>` after `aspire publish` to fix all of this.

## What the script does

1. Fills `.env` with sensible defaults (version-pinned ghcr.io image refs, container ports `8080`, cluster id `fleans`). It does **not** fill `ORLEANS_REDIS_PASSWORD` and `POSTGRES_PASSWORD`: a secret generated at release time sits in a public asset and is the same for every download (#1184). Instead it copies `scripts/compose-bundle/init-env.sh` into the bundle, which generates both on the operator's machine, and marks the two variables required (`${VAR:?…}`) on the `orleans-redis` and `postgres` services so `docker compose up` stops with a pointer to the script while either is empty.
2. Rewrites `ports:` to fixed host bindings (Web on `8080`, API on `8081`, and the API image's h2c gRPC port on `8082`, which Aspire doesn't know about, #1215), bound to `${FLEANS_BIND_ADDRESS:-127.0.0.1}`, and writes `AUTH_ALLOW_ANONYMOUS=true` and `FLEANS_BIND_ADDRESS=127.0.0.1` into `.env`: the bundle starts without authentication, so it says so and stays on loopback.
3. Injects `POSTGRES_DB: fleans` on the postgres service.
4. Adds a `pg_isready -U postgres -d fleans` healthcheck on postgres.
5. Upgrades Aspire's `depends_on { postgres: condition: service_started }` to `condition: service_healthy` so the healthcheck is actually consulted.
6. Adds `restart: on-failure` to every `fleans-*` service so they self-heal on transient failures.
7. Adds `stop_grace_period: 60s` and `shutdownTimeoutSeconds: "50"` to the silos (`fleans-core`, `fleans-worker`), mirroring the Helm chart. Compose's default 10 s stop SIGKILLs a silo before it leaves the membership table, and the stale *Active* row then blocks the next start.

## Idempotency

The script is idempotent:

- Fills lines that match `KEY=$`.
- Skips the postgres healthcheck if one already exists.
- Skips `restart:` injection per-service if already present.
- Skips the §7 stop settings per-service if `stop_grace_period` is already present.
- The §5 rewrite is a no-op once the condition has been upgraded.

## Rule for new Aspire parameters

**Any new Aspire-emitted parameter that ships empty must get a default added here**, otherwise the artifact is broken at first run. A new **secret** never gets a default: add it to `init-env.sh` and mark it required, like the two passwords.

## Checking a bundle

The `compose` job of `release.yml` checks every bundle before zipping it: no password in `.env`, `docker compose config` fails as shipped and passes after `./init-env.sh`. To check by hand, run the same three commands on `out/compose`.
