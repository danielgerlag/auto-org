# The organization map as an MCP App

This builds the map that `show_org` opens inside an AI app. It bundles Mission Control's own code from `src/mission-control` into one file, `src/maf/AutoOrg.Server/Desktop/map-app.html`, which `aorg-server` embeds.

After you change `src/mission-control` or this folder:

```bash
npm ci
npm run build   # writes map-app.html
npm test
```

Commit the new `map-app.html`. `npm run check` fails if it is out of date.

`tests/desktop/map.test.mjs` tests the map against the real server. The other tests in `tests/desktop` drive that server over MCP, with a browser that has a passkey.
