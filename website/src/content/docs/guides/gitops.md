---
title: "GitOps: deploy BPMN from git"
description: Keep your BPMN files in a git repository and deploy them with the fleans CLI, from a CI job or a Kubernetes CronJob.
---

The `fleans` command-line tool treats a git repository as the source of truth for your
processes. It reads the `.bpmn` files, compares each with the latest version the server runs,
and deploys only the ones that changed. Running it again on the same commit changes nothing, so
you can run it on every push or every few minutes.

```bash
dotnet tool install --global Fleans.Cli --version 1.0.5-beta

fleans validate processes/
fleans plan processes/ --server https://fleans.example.com
fleans apply processes/ --server https://fleans.example.com
```

:::note[Since v1.0.4-beta]
The CLI is released with the engine: install the version that matches your server. The version is
required in the install command until 1.0.0, because without it `dotnet tool install` looks only for stable releases.
:::

## Commands

| Command | What it does | Needs the server |
|---|---|---|
| `fleans validate [paths]` | Checks that each file is valid XML with a `<process>` that has an `id` and at most one executable process, and that no two files deploy the same process. It does **not** check that the engine supports every element: the server does that on `apply`. | No |
| `fleans plan [paths]` | Lists each process as `+` new, `~` changed (a new version) or `=` unchanged. With `--detailed-exitcode` it exits `2` when something would change. | Yes |
| `fleans apply [paths]` | Deploys every new or changed file. Unchanged files are skipped. | Yes |

Paths are files or directories; a directory means every `*.bpmn` under it, except in hidden folders, `bin`, `obj` and `node_modules`. With no path, the
current directory is used. Exit codes: `0` success, `1` a file or a deploy failed, `2` changes
pending (`plan --detailed-exitcode`), `3` approvals pending (`apply --detailed-exitcode`),
`64` wrong arguments.

When the API answers `429` (rate limit) or `503` (overloaded), the CLI waits and sends the call
again, up to 4 times. It waits 1, 2, 4 and 8 seconds, or longer when the `Retry-After` header
asks, but at most a minute per try. A first `apply` of many files therefore gets past a rate
limit whose window is a minute or less; with a longer window, run `apply` again once it resets.

**One process per file.** Fleans deploys one process per BPMN file: the one marked
`isExecutable="true"`, else the first with a start event. A file with two executable processes
is rejected; split it.

**Same text, same version.** A file is unchanged when its SHA-256 matches the
`bpmnSha256` of the server's latest version (UTF-8 text without a byte-order mark). Any edit,
even whitespace, makes a new version. If people on Windows edit the files, add
`*.bpmn text eol=lf` to `.gitattributes` so line endings don't count as changes.

## Markdown reports for pull requests

Use `--output markdown` with `validate`, `plan` or `apply` to generate a review table.

```bash
fleans plan processes/ --server https://fleans.example.com --output markdown > plan.md
```

The CLI writes the report to stdout. Your CI job can publish it as a comment or save it
as an artifact. The plan shows actions and current versions. The apply report also shows
deployment results, versions and request IDs. Exit codes are the same as for text and JSON.

## JSON output for CI

`validate`, `plan` and `apply` accept `--output json`. The default is `--output text`.
After argument parsing succeeds, stdout contains a single JSON document. Diagnostics go to
stderr. The exit codes are the same for both formats.

```bash
fleans plan processes/ --server https://fleans.example.com --output json > plan.json
jq '.workflows[] | select(.action == "update") | {key, path, currentVersion}' plan.json
```

The document includes `command`, `exitCode`, `summary`, `workflows` and `errors`.
Validation and version lookup errors appear in `errors`. A failed validation stops the entire
batch before planning. An empty directory produces an empty workflow list.

Each workflow includes its process key, file path and action (`valid`, `create`, `update` or
`unchanged`). The summary counts planned actions separately from deployment outcomes.
For example, an update awaiting approval counts once under `update` and once under `pending`.
For each attempted deployment, inspect `status` (`deployed`, `unchanged`, `pending` or `failed`),
`deployedVersion`, `requestId`, `warnings` and `error`. A skipped file has a null status.

## Deploy approvals

If the server reports a deployment error on a request, `apply` writes the error to stderr,
continues processing the remaining files and exits with code `1`. Requests waiting for review
count as pending. By default, pending requests alone return `0`. Use `apply --detailed-exitcode`
to return `3` when approvals are pending and no deployment failed.

When the server requires [deploy approvals](/fleans/guides/deployments/), `POST
/Definitions/deploy` answers `409` with the code `approvals-required`, and `apply` submits a
[deployment request](/fleans/reference/api/#deployment-request-endpoints) for each changed file
instead. The request's note names the file and, when the CI system provides them, the commit and
the repository, for example `fleans apply: processes/order.bpmn at 3f2c9e1
(https://github.com/acme/processes)`. Set your own note with `--comment`.

Running `apply` again while the request waits for review does not open a second one: the server
returns the open request, and `apply` says it is already waiting. After the request deploys,
the file plans as unchanged.

`--deploy-disabled` deploys new versions disabled (no new instances until someone enables them).
`apply` sends those through deployment requests too, because only a request carries that flag;
with no approvals required, the request deploys at once.

## Authentication

| Setting | Option | Environment variable |
|---|---|---|
| Server address | `--server` | `FLEANS_SERVER` |
| Bearer token | — | `FLEANS_TOKEN` |
| Client credentials | `--token-url`, `--client-id`, `--scope` | `FLEANS_TOKEN_URL`, `FLEANS_CLIENT_ID`, `FLEANS_SCOPE`, and the secret in `FLEANS_CLIENT_SECRET` |
| Commit and repository named in a deployment request's note | — | `FLEANS_COMMIT`, `FLEANS_REPOSITORY`; by default from the CI system (GitHub Actions, GitLab CI) |
| Requester (API without auth only; with a token, the token's user is the requester) | `--requested-by` | `FLEANS_REQUESTED_BY` (default `fleans-cli`) |

Secrets are read only from environment variables, never from options, so they don't show up in
a process list or a CI log. With [authentication](/fleans/reference/authentication/) on, give the
client the `deployer` role to deploy and `operator` to read the server's versions (or `admin`).
Next release: `viewer` is enough instead of `operator`.
Under JWT auth the token's user is the requester, so with [deploy approvals](/fleans/guides/deployments/)
the service account's token must carry the `Authentication:UserIdClaim` claim (default
`preferred_username`); without it the server answers `403`. If your provider leaves it out of
client-credentials tokens, set `Authentication__UserIdClaim=sub` on the API and the admin UI.

## From a CI pipeline

A GitHub Actions job that deploys on every push to `main`:

```yaml
name: Deploy processes
on:
  push:
    branches: [main]
    paths: ['processes/**']

jobs:
  deploy:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: 11.0.x
      - run: dotnet tool install --global Fleans.Cli --version 1.0.5-beta
      - run: fleans validate processes/
      - run: fleans apply processes/
        env:
          FLEANS_SERVER: https://fleans.example.com
          FLEANS_TOKEN_URL: https://login.example.com/oauth2/token
          FLEANS_CLIENT_ID: fleans-gitops
          FLEANS_CLIENT_SECRET: ${{ secrets.FLEANS_CLIENT_SECRET }}
```

Run `fleans validate` on pull requests too, and `fleans plan` against each environment to show
what a merge would deploy. Neither runs the engine's own BPMN checks; for those, `apply` to a test
environment before you merge.

## From inside the cluster

When CI cannot reach the cluster, pull instead: a Kubernetes CronJob clones the repository and
runs `apply` every few minutes. Unchanged files cost one read, so the schedule can be short.

```yaml
apiVersion: batch/v1
kind: CronJob
metadata:
  name: fleans-gitops
spec:
  schedule: "*/5 * * * *"
  concurrencyPolicy: Forbid
  jobTemplate:
    spec:
      template:
        spec:
          restartPolicy: Never
          containers:
            - name: apply
              image: mcr.microsoft.com/dotnet/sdk:11.0
              command: ["/bin/sh", "-c"]
              args:
                - |
                  set -e
                  git clone --depth 1 --branch "$BRANCH" "$REPOSITORY" /work
                  dotnet tool install --tool-path /tools Fleans.Cli --version 1.0.5-beta
                  cd /work
                  FLEANS_COMMIT=$(git rev-parse HEAD) FLEANS_REPOSITORY="$REPOSITORY" /tools/fleans apply processes/
              env:
                - { name: REPOSITORY, value: "https://github.com/acme/processes.git" }
                - { name: BRANCH, value: main }
                - { name: FLEANS_SERVER, value: "http://fleans-core:8080" }
                - name: FLEANS_TOKEN
                  valueFrom: { secretKeyRef: { name: fleans-gitops, key: token } }
```

Create the CronJob in the namespace of the Fleans release. `FLEANS_SERVER` is the chart's REST Service,
`<fullname>-core` (or `<fullname>-api` with `api.enabled=true`), on port 8080;
[`<fullname>`](/fleans/guides/self-host-helm/#what-the-chart-deploys) is `fleans` for
`helm install fleans`. A fixed `FLEANS_TOKEN` stops working when it expires: with an identity provider,
set `FLEANS_TOKEN_URL`, `FLEANS_CLIENT_ID` and `FLEANS_CLIENT_SECRET` instead, as in the CI example, and
each run gets its own token. `concurrencyPolicy: Forbid` keeps two runs from deploying at the same time. For a private
repository, mount a deploy key or token for `git clone`.
