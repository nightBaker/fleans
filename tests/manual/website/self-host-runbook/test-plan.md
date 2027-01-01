# Manual Test Plan — Self-host docs + Release runbook

> Verifies the docs shipped by #409: two new self-host guides
> (`guides/self-host-docker-compose.md`, `guides/self-host-helm.md`),
> the new "Self-host" sidebar group, and the `## Cutting a Release`
> CLAUDE.md runbook. Most steps are programmatic (build + grep);
> sidebar / theme rendering needs a browser.

## Scenario

The release pipeline at `.github/workflows/release.yml` produces two
consumer-facing artifacts on every `v<SemVer>` tag — `docker-compose-v<VER>.zip`
and `fleans-<VER>.tgz`. Until #409 ships, no docs tell users how to consume
these artifacts, and no runbook tells maintainers how to cut a release.

After #409 ships:
- Two new task-oriented guides under a new "Self-host" sidebar group walk users
  through release-asset download → install → upgrade → troubleshoot.
- The existing `reference/self-hosting.md` (Helm chart internals) and
  `reference/deployment.md` (non-Helm topology) remain canonical and are
  cross-linked from the new guides without content duplication.
- A new `## Cutting a Release` section in `src/Fleans/CLAUDE.md` documents
  the maintainer runbook with both pre-release dry-run sentinels and a
  correct `gh api`-based ghcr.io rollback path.

## Prerequisites

- `cd website && npm install` has been run at least once.
- Dev server NOT already running on port 4321.
- Branch `docs/409-self-host-runbook` (or main, post-merge) checked out.

## Steps

### 1. Build passes

```bash
cd website
npm run build
```

**Expected:** Build succeeds. Total page count grows by exactly 2 (the two
new guides) — on the current `main` baseline that's 29 → 31 pages. No
remark/rehype parse errors. No build-time warnings about missing slugs in
the new sidebar group.

### 2. Sidebar

```bash
cd website
npm run dev
```

Open `http://localhost:4321/fleans/guides/introduction/`. The "Run" group has **Docker Compose** and **Kubernetes (Helm)**.

Click each entry — both URLs land successfully:
- `/fleans/guides/self-host-docker-compose/`
- `/fleans/guides/self-host-helm/`

### 3. Compose guide structure

Visit `/fleans/guides/self-host-docker-compose/`. Verify:
- Page title: "Self-host with Docker Compose"
- 7 numbered sections in body: Prerequisites, 1. Download, 2. Run, 3. `.env`,
  4. Persistence, 5. External Postgres, 6. Upgrade, 7. Troubleshooting,
  See also.
- The `.env` reference table has at least **10 rows** including
  `FLEANS_PERSISTENCE_PROVIDER`, `FLEANS_STREAMING_PROVIDER`,
  `Fleans__Streaming__Kafka__Brokers`, `ConnectionStrings__fleans`,
  `Authentication__Authority`, `ASPNETCORE_ENVIRONMENT`, `Fleans__Role`.
- "Verify the images (optional)" comes after Troubleshooting and is linked from step 1.
- "See also" cross-links navigate to `reference/{deployment,configuration,persistence,authentication}/`.

### 4. Helm guide structure

Visit `/fleans/guides/self-host-helm/`. Verify:
- Page title: "Self-host with the Helm chart"
- Sections: Prerequisites, 1. Download, 2. Quick install, 3. `values.yaml`
  reference, 4. Production checklist (with sub-headings for external
  Postgres, OIDC, Ingress + cert-manager, dedicated worker silos, resource
  limits, image-pull secrets), 5. Upgrade, 6. Troubleshooting, See also.
- Prerequisites bullet 1 reads exactly **"Kubernetes 1.27+"** and
  **"Helm 3.12+"** — matching `reference/self-hosting.md:36`.
- The values-table has at least **20 rows** including all top-level keys
  from `charts/fleans/values.yaml` (`image.api.repository`, `core.replicas`,
  `worker.enabled`, `web.enabled`, `mcp.enabled`, `ingress.enabled`,
  `persistence.provider`, `postgres.enabled`, `redis.enabled`,
  `auth.authority`, `streaming.provider`, `extraEnv`).
- "Verify the chart and images" comes after Troubleshooting and is linked from step 1.
- "See also" cross-links navigate to `reference/{self-hosting,configuration,persistence,authentication,streaming}/`.

### 5. Both themes render

Toggle the Starlight theme switcher. Both guides remain readable in light
AND dark themes. No text drops below WCAG-AA contrast against either
admonition body.

### 6. `docs/runbooks/release.md` runbook

```bash
cd D:/Projects/fleans
test -f docs/runbooks/release.md && echo OK
```

**Expected:** `OK` (the runbook file exists; the maintainer-facing release
content moved out of `CLAUDE.md` into `docs/runbooks/` during the
CLAUDE.md size refactor).

```bash
awk '/^# Cutting a release$/,0' docs/runbooks/release.md | head -120
```

**Expected:** the file contains these sub-sections in order:
- `## Pre-tag checklist` (4 numbered items, item 4 documents BOTH
  `0.0.0-rc-test` and `0.0.0-ci-test` dry-run sentinels with the explicit
  asymmetry callout)
- `## Tag command`
- `## Post-tag verification` (5 numbered items + cosign smoke test)
- `## Rollback` (contains `gh api -X DELETE /user/packages/container/`
  AND `| head -1` AND does NOT contain `docker buildx imagetools remove`)
- `## Documentation rule reminder` (cross-links the two self-host guide
  paths)

```bash
grep -cE 'docker buildx imagetools remove' docs/runbooks/release.md
```

**Expected:** `0` (zero — the non-existent subcommand is mentioned only as a
warning comment inside a code fence, not as an actual command). The only
allowed mention is the `# (\`docker buildx imagetools\` has no \`remove\` subcommand …)` comment.

### 7. Internal cross-link integrity (build-time)

```bash
cd website
npm run build 2>&1 | tee /tmp/build.log
grep -iE 'broken|404|invalid' /tmp/build.log | grep -v 'No issues\|0 problems'
```

**Expected:** No broken-link warnings emitted by Astro at build time.

**Scope:** the project's `package.json` does not include `starlight-link-validator`
or any third-party link-checker (`grep -E 'link\|validator' website/package.json`
returns 0 matches). Astro's default build catches **internal markdown anchors only** —
external GitHub URLs in the runbook examples (e.g.
`https://github.com/nightBaker/fleans/releases/download/v0.1.0-beta/...`) are
**NOT** validated. If a future PR adds a link checker, expand this step
accordingly.

### 8. CLAUDE.md website-regression entry inserted at correct location

```bash
cd D:/Projects/fleans
grep -nE '^15\. \*\*Self-host runbook' CLAUDE.md
grep -nE '> When adding a new website test folder, append a numbered entry here\.' CLAUDE.md
```

**Expected:** the `15.` entry is followed by the `> When adding a new website test
folder…` instruction line. (If PR #493 transaction-callout merges first, this
entry will renumber to `16.` during merge — same insert pattern.)

## Pass criteria

- [ ] Step 1: `npm run build` exits 0, page count grows by exactly 2 (29 → 31 on current main).
- [ ] Steps 2-5: the "Run" group links both guides; they render in light + dark
      with all required sections; values-table ≥20 rows; `.env`-table ≥10 rows.
- [ ] Step 6: `## Cutting a Release` H2 exists with the 5 sub-sections;
      Pre-tag step 4 documents BOTH dry-run sentinels; Rollback uses
      `gh api -X DELETE … | head -1`, NOT `docker buildx imagetools remove`.
- [ ] Step 7: no broken-link warnings at build time.
- [ ] Step 8: CLAUDE.md website-regression entry inserted just before the
      `> When adding a new website test folder…` line.
