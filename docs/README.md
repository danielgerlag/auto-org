# auto-org Documentation Site

This directory contains the [VitePress](https://vitepress.dev/) documentation site for `auto-org`.

## Prerequisites

- [Node.js](https://nodejs.org/) (v18+) and `npm`

## Start the local dev server

```bash
cd docs
npm install          # first time only (or after package.json changes)
npm run docs:dev
```

VitePress starts with hot reload at `http://localhost:5173`.

## Build & preview the production site

```bash
cd docs
npm run docs:build     # outputs static site to docs/.vitepress/dist
npm run docs:preview   # serves the built site locally at http://localhost:4173
```

## Notes

- Site navigation, sidebar, and custom `.aorg` syntax highlighting are configured in `docs/.vitepress/config.mts` (loading the TextMate grammar from `editors/vscode-aorg/syntaxes/aorg.tmLanguage.json`).
- Static assets (logos, demo GIFs) live in `docs/public/`. Canonical Cobalt brand icons live in `assets/icons/`.
- This `README.md` is excluded from the published site via `srcExclude` in `docs/.vitepress/config.mts`.
