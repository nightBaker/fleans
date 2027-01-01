# Fleans Website

Astro + Starlight site for Fleans. Landing page + documentation.

## Local development

Requires Node.js 20+:

```bash
brew install node   # macOS, if not installed
cd website
npm install
npm run dev
```

Open the URL printed by Astro (usually `http://localhost:4321/fleans/`).

## Build

```bash
npm run build
npm run preview
```

## Deployment

Pushes to `main` that touch `website/**` trigger `.github/workflows/deploy-website.yml`,
which builds the site and deploys it to GitHub Pages.

Before the first deploy:

1. In GitHub repo Settings → Pages, set **Source** to **GitHub Actions**.
2. Update `astro.config.mjs`:
   - Set `site` to your actual `https://<github-user>.github.io`
   - Set `base` to `/<repo-name>` (likely `/fleans`)
   - Update the GitHub social link
3. Update `<github-user>` placeholders in `src/content/docs/` markdown files.

## Structure

```
website/
├── astro.config.mjs          # Starlight config (sidebar, branding, deploy base)
├── src/
│   ├── assets/hero.svg       # Landing page hero illustration
│   ├── content/docs/         # All docs pages
│   │   ├── index.mdx         # Landing page (splash template)
│   │   ├── guides/           # How-to pages
│   │   ├── concepts/         # Architecture, BPMN support, BPMN elements
│   │   ├── reference/        # REST API, settings, operations
│   │   └── roadmap/          # Road to 1.0
│   ├── content.config.ts     # Starlight content collection
│   └── styles/custom.css     # Brand color overrides
└── public/favicon.svg
```

## Architecture Diagrams (Archify)

The landing-page hero and the architecture / sequence / lifecycle / workflow / data-flow diagrams across the docs are generated with [Archify](https://github.com/tt-a1i/archify) from typed JSON specs.

- **Source of truth:** `website/diagrams/<name>.<type>.json` (`<type>` is `architecture`, `sequence`, `workflow`, `dataflow`, or `lifecycle`).
- **Output:** `website/public/diagrams/<name>.html` — a self-contained interactive page (pan/zoom, search, theme toggle, PNG/SVG export).
- **Regenerate** after editing a spec: `node <archify>/bin/archify.mjs deliver <type> website/diagrams/<name>.<type>.json website/public/diagrams/<name>.html --quality showcase --json`. Only commit when it exits 0 with all 9 artifact checks and 0 composition errors/warnings.
- **Embedding:** pages use a plain-HTML block (works in `.md` and `.mdx`):

  ```html
  <figure class="arch-diagram" style="--arch-ratio: 1120 / 566">
    <iframe data-arch-src="/fleans/diagrams/<name>.html" src="/fleans/diagrams/<name>.html?embed=1" title="…" loading="lazy"></iframe>
    <figcaption>… <a href="/fleans/diagrams/<name>.html" target="_blank" rel="noopener">Open interactive diagram ↗</a></figcaption>
  </figure>
  ```

  Set `--arch-ratio` to the SVG `viewBox` width / (height + 18) so the iframe has no inner scroll. The inline script in `astro.config.mjs` (`head`) rewrites every `iframe[data-arch-src]` to `?embed=1&theme=light|dark` and follows Starlight's theme toggle.
- **Facts must come from the docs/code** — a diagram is documentation; update its spec in the same PR as the behaviour change.

## BPMN Activity Illustrations

The per-activity BPMN illustrations on `concepts/activities/*` pages are pre-rendered from `tests/manual/` fixtures using bpmn-js in a headless Playwright browser.

- **Prerequisites:** `npx playwright install chromium` (one-time setup)
- **Trigger:** re-run when a source fixture changes or `bpmn-js` version is bumped
- **Command:** `cd website && npm run render-bpmn`
- **Output:** `website/public/activities/{slug}-{light,dark}.svg`
- **Rule:** visually inspect the SVGs in a browser before committing, AND open each file directly (not embedded in a page) to confirm the browser's XML viewer accepts it without a parse-error banner. The output must begin with `<?xml …?>` + `<!-- created with bpmn-js -->` + `<!DOCTYPE svg …>`.
- **Structural cleanup happens in the DOM, not via regex.** `render-bpmn.mjs` calls `viewer.saveSVG()`, round-trips the result through `DOMParser` + `querySelectorAll('.djs-hit, .djs-outline, .djs-dragger').remove()`, then re-serializes via `XMLSerializer` with the prolog/DOCTYPE re-prepended. Do not re-introduce regex-based element stripping — `<[^>]+>` absorbs the `/` of self-closing `<rect class="djs-hit" .../>` tags, causing a non-greedy `[\s\S]*?</[^>]+>` trailer to consume unrelated `</g>` closers (that is the root cause of #366 — 21 missing `</g>` per file, SVG rejected by strict XML parsers).
- **Known limitation:** interior type-markers (script/user/service icons) are stripped from the SVG — only shapes (rectangles, diamonds, circles, arrows) are rendered. The admin UI (Fleans.Web) shows full markers because it loads the bpmn-font.

## Visual design

The landing page and docs share one theme ("Saddle" direction): tokens in `src/styles/custom.css`, component overrides (`Header`, `Hero`, `ThemeSelect`, `Footer`) in `src/components/`, rationale and the contrast matrix in [`DESIGN.md`](DESIGN.md).

- **Changing a color token:** update `custom.css`, the hex values in `scripts/check-contrast.mjs`, and the tables in `DESIGN.md`; then run `node scripts/check-contrast.mjs`.
- **Contrast guardrail for the hero:** `npm run check:contrast` starts a dev server and checks the rendered hero text in both themes with Playwright (needs `npx playwright install chromium`). It is *not* wired into `npm run build`, so run it after any hero or token change.

## Documentation rules

**Documentation is part of "done", not a follow-up task.** Any new feature, BPMN element, API endpoint, or user-facing behavior MUST be reflected in the docs site in the same PR. Update the relevant page under `website/src/content/docs/` (e.g. new BPMN activity → `concepts/bpmn-support.md`; new endpoint → `reference/api.md`; new workflow → add a guide). If no suitable page exists, create one and add it to the Starlight sidebar in `astro.config.mjs`. How pages are grouped and written: [`docs/conventions/documentation.md`](../docs/conventions/documentation.md#structure-run-configure-use).

**Load-test results publishing:** `src/content/docs/reference/load-testing.md` publishes load-test results **only for the current public release version** of Fleans. Each result section MUST be headed with `### Fleans vX.Y.Z — YYYY-MM-DD — <stack description>` so readers can scope numbers to a release + run date. When a new release ships, REMOVE prior-version sections from the website page in the same release PR — do not let stale numbers accumulate publicly. The full historical reports stay in [fleans-load-results](https://github.com/nightBaker/fleans-load-results) at `<run-id>/report.md`; only the website page is curated.
