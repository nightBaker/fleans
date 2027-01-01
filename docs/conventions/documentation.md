# Documentation conventions

## Two doc surfaces, two audiences

The two surfaces have non-overlapping audiences and MUST stay separated:

- **`README.md` + `CLAUDE.md` + `docs/` (this repo)** — for contributors working with the Fleans **source tree**. Covers cloning, building, running tests, internal architecture, design docs (`docs/plans/`), source-level conventions (`docs/conventions/`), maintainer runbooks (`docs/runbooks/`), manual test plans. Anything that assumes the reader has `git clone`d this repo belongs here.
- **`website/src/content/docs/` (the public docs site)** — for users consuming a **released** Fleans artifact: pulling container images, running the Helm chart or compose bundle, calling the REST API, and extending the engine with workers built on published NuGet packages. Anything that should still make sense to a reader who has never seen the source tree belongs here. "Writing custom tasks" lives here because worker authors consume `Fleans.ExternalTasks.Sdk` from nuget.org, not from source.

When deciding where a new doc belongs, ask: *does it require working in the source checkout, or does it only require a released artifact?* Source-checkout docs → repo. Released-artifact docs → website. Quick Start on the website MUST use a released artifact (container pull, Helm install) — not `git clone && dotnet run`, which is a source-tree workflow.

The CI guard at `.github/workflows/website-pin-guard.yml` enforces that website docs don't introduce source-code line pins or `src/Fleans/` paths.

## Structure: run, configure, use

The reader is a practitioner with a task, not someone reading front to back. The website's sidebar (`website/astro.config.mjs`) and the README follow the reader's three questions: **Run** (how do I start it), **Configure** (how do I change it), **Use** (how do I work with it). Operations, reference and background come after them.

- **A new page goes into the group whose question it answers.** Add a row for it to the matching table in `guides/introduction.mdx` only when most readers need it.
- **Steps and commands first, reasons after.** A page opens with what it is for in one or two sentences, then what to do. Optional steps (signature checks, tuning) go to the end, with a link from where they apply.
- **Short sentences, lists over paragraphs, one fact per list item.** A paragraph that documents three settings is three list items.
- **Say what the reader sees.** Name the container, page or button, not the source project or class.
- **No history** ("was removed in…", PR links) unless a reader of the current release still acts on it.

## Documentation website mechanics

The public docs site lives in `website/` — an Astro + Starlight project deployed to GitHub Pages via `.github/workflows/deploy-website.yml` (Node 22, deploy job gated to `main`).

- Content: `website/src/content/docs/` (`guides/`, `concepts/`, `reference/`, `index.mdx`)
- Theme: `website/src/styles/custom.css` — palettes scoped to `:root[data-theme='light']` and `:root[data-theme='dark']`
- Local dev: `cd website && npm install && npm run dev`
- Build check: `npm run build` (must pass before merging)
- Markdown lint: `npm run lint:docs` — broken tables and cut-off commands, which the build accepts silently; runs on every PR in `website-pin-guard.yml`

### Behaviour that is not released yet

The site deploys from `main`, but its readers run the latest release, and every install command is pinned to it. So a website change describing behaviour that has not shipped in a tag yet (a new config key, a changed default, a new recovery step) MUST say so, or an operator on the current release follows advice their version doesn't support:

- Put the behaviour under `:::note[Next release]` (an inline `Next release.` in a table cell) and keep the current release's behaviour or workaround next to it.
- The release PR greps `Next release` in `website/src/content/docs/` and rewrites each hit to `Since vX.Y.Z` (see [`docs/runbooks/release.md`](../runbooks/release.md#documentation-rule-reminder)).
- Keep a `Since vX.Y.Z` note while the previous release still behaves differently, so readers who haven't upgraded find their path.

*Why:* #1108. The stale-silo sweeper and the timer delivery bound were documented as current while the site pinned v0.14.0, and following the "wait" advice on v0.14.0 ended in a restart loop.

For website-build infrastructure (Archify architecture diagrams, BPMN activity illustrations, 3D landing background, load-test publishing rule), see [`website/README.md`](../../website/README.md).

## Tabs for interchangeable approaches

When a page documents two or more **interchangeable** tools or commands that produce the same outcome (e.g. `gh release download` vs `curl -LO`, `docker compose up` vs `helm install`, `apt` vs `brew`), use Starlight's [`<Tabs>`](https://starlight.astro.build/components/tabs/) component instead of stacking *"Or, without X:"* sections — keeps the page compact and lets the reader focus on the path they actually use.

Conventions:

- Pages that import components must use the `.mdx` extension. Add `import { Tabs, TabItem } from '@astrojs/starlight/components';` after the frontmatter.
- Set a `syncKey` so the tool choice persists across pages (e.g. `<Tabs syncKey="release-download-tool">` on every gh-vs-curl block, `syncKey="package-manager"` on every npm-vs-yarn block).
- **Don't use tabs for non-interchangeable content** — dev vs prod configs, SQLite vs PostgreSQL, compose vs Helm are *different workflows* the reader needs to see both of, not a one-of-two choice.

## Maintaining `CLAUDE.md`

`CLAUDE.md` is loaded into every agent turn, so every line costs on every turn.

- **Add a rule** only after burning >1h on something the rule would have prevented. State the rule, then a short *Why* and *How to apply*.
- **Prune as you add.** Each new line should displace or shorten another. Long-form patterns go to `docs/conventions/`, operational procedures to `docs/runbooks/`; `CLAUDE.md` keeps a one-line summary plus a pointer whose wording says *when* to read the target.
- **Leave lookups to the environment** — file paths, route tables, BPMN element lists, EventId ranges live in `README.md`, the code, or design docs.
- **Keep headings other tooling greps for**: `## Regression tests` (read by the `manual-regression-testing` skill) and the "Documentation scope split" phrase (cited by `.github/workflows/website-pin-guard.yml`).
