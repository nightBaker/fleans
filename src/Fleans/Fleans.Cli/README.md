# Fleans.Cli

GitOps for [Fleans](https://github.com/nightBaker/fleans): keep your BPMN files in git and let
`fleans apply` deploy them. A process gets a new version only when its file changed, so running
apply on every commit, or every few minutes, is safe.

```bash
dotnet tool install --global Fleans.Cli

fleans validate processes/                                  # local check, no server
fleans plan processes/ --server https://fleans.example.com  # what would change
fleans apply processes/ --server https://fleans.example.com # deploy what changed
```

If the server reports a deployment error on a request, `apply` writes the error to stderr,
continues processing the remaining files and exits with code `1`. Requests waiting for review
count as pending. By default, pending requests alone return `0`. Use `apply --detailed-exitcode`
to return `3` when approvals are pending and no deployment failed.

When the server requires deploy approvals, `apply` submits deployment requests instead; the same
file is never submitted twice while its request is open. Calls the API answers with `429` or
`503` are retried up to 4 times, after 1, 2, 4 and 8 seconds or as long as `Retry-After` asks
(at most a minute).

Authentication: a bearer token in `FLEANS_TOKEN`, or OAuth2 client credentials with
`--token-url`, `--client-id` and the secret in `FLEANS_CLIENT_SECRET`.

Full guide: https://nightbaker.github.io/fleans/guides/gitops/

## Markdown reports for pull requests

Use `--output markdown` with `validate`, `plan` or `apply` to generate a review table.

```bash
fleans plan processes/ --server https://fleans.example.com --output markdown > plan.md
```

The CLI writes the report to stdout. Your CI job can publish it as a comment or save it
as an artifact. The plan shows actions and current versions. The apply report also shows
deployment results, versions and request IDs. Exit codes are the same as for text and JSON.

## JSON output

Pass `--output json` to `validate`, `plan` or `apply` to write one JSON document to stdout.
Diagnostics go to stderr. The default format is `text`. Both formats use the same exit codes.

```bash
fleans plan processes/ --server https://fleans.example.com --output json > plan.json
jq '.workflows[] | select(.action == "update")' plan.json
```
