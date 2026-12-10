# Client Compatibility Scoreboard

This is the baseline implementation for `honua-devops#6`.

## Source Of Truth

The scoreboard consumes the existing `Honua.Server` client-pack shape:

- `evidence/session.json`
- `compatibility-results.json` with protocol-level verdicts

The checked-in scoreboard is generated from the honua-server Real-Client Interop Matrix nightly: each
client's protocols take the verdict of the Docker client lane that exercises them. A failed case is
`fail`, a skipped case is `warn`, and a protocol no lane has reported yet is `pending`.

## Generator

Generate the static scoreboard assets with:

```bash
python3 scripts/generate-client-compat-scoreboard.py \
  --packs-root compatibility/releases \
  --catalog compatibility/clients.catalog.json \
  --output-dir compatibility/scoreboard
```

Generated outputs:

- `compatibility/scoreboard/compatibility-matrix.json`
- `compatibility/scoreboard/compatibility-matrix.md`
- `compatibility/scoreboard/index.html`
- `compatibility/scoreboard/compatibility-changes.xml`
- `compatibility/scoreboard/badge.json`

## Current Matrix Coverage

The catalog lists only clients with an automated lane in honua-server:

| Client |
| --- |
| QGIS |
| GDAL/OGR |
| MapLibre GL JS |
| OpenLayers |
| Leaflet |
| CesiumJS |
| Python (GeoPandas) |
| Python (OWSLib) |
| Python (PySTAC) |
| R (sf) |
| DuckDB |

Each client maps to the protocol subset that matters for that client rather than pretending all clients consume all surfaces.

## Release Blocking

Use `--hard-fail` to block a release when the latest generated release contains any failing client/protocol verdict:

```bash
python3 scripts/generate-client-compat-scoreboard.py \
  --packs-root compatibility/releases \
  --catalog compatibility/clients.catalog.json \
  --output-dir compatibility/scoreboard \
  --hard-fail
```

Exit code `2` means the scoreboard found a release-blocking compatibility failure.

## Publishing

`.github/workflows/client-compatibility-scoreboard.yml` runs on pull requests and pushes to `trunk`. It generates the scoreboard only when `compatibility/releases` contains packs; otherwise it publishes the checked-in scoreboard, and it refuses to upload a matrix with no releases. It deploys the HTML scoreboard to GitHub Pages when `HONUA_DEPLOY_PAGES` is true.

That gives the repo a public scoreboard page, JSON feed, RSS feed, and badge artifact without needing a separate publishing service for the initial baseline.
