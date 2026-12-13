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

When the server requires deploy approvals, `apply` submits deployment requests instead; the same
file is never submitted twice while its request is open. Calls the API answers with `429` or
`503` are retried up to 4 times, after 1, 2, 4 and 8 seconds or as long as `Retry-After` asks
(at most a minute).

Authentication: a bearer token in `FLEANS_TOKEN`, or OAuth2 client credentials with
`--token-url`, `--client-id` and the secret in `FLEANS_CLIENT_SECRET`.

Full guide: https://nightbaker.github.io/fleans/guides/gitops/
