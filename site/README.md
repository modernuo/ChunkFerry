# chunkferry.dev

The website: a landing page (`.vitepress/theme/Landing.vue`) plus the guides from [`docs/`](../docs/README.md) and the
changelog. The guides are copied in at build time, so edit them in `docs/`, never in `site/content/`.

```bash
cd site
npm ci
npm run dev      # local preview; restart it after editing docs/
npm run build    # what CI runs; fails on a broken link or heading
```

A new file in `docs/` or `docs/contributing/` is published automatically (except the release checklist); add it to the sidebar in `.vitepress/config.mts`.

`.github/workflows/site.yml` builds the site on pull requests, and on `main` commits the result to the `gh-pages` branch that
GitHub Pages serves. `public/CNAME` holds the domain.
