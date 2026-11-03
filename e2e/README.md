# Jellyboost e2e harness

Runs any Jellyfin-compatible server image against synthetic media and checks API, web UI, playback and plugin compatibility.

    ./e2e/run.sh [--image IMAGE] [--keep]     # default image: $JB_IMAGE or jellyfin/jellyfin:10.11.11

Steps: `media/generate.sh` (ffmpeg, local or `linuxserver/ffmpeg`; output in gitignored `.cache/media`) ->
`docker compose up` -> `scripts/bootstrap.mjs` (startup wizard via API, random admin password in
`.cache/creds.json`, libraries, scan) -> Playwright smoke suite (`tests/`, chromium) ->
`scripts/plugin-compat.mjs` (installs Open Subtitles from the default catalog and InfuseSync from
Firecore's repo `files.firecore.com`, restarts the container, asserts both `Active`) -> teardown.

Env: `JB_FORK=1` (also run the Jellyboost-only checks: splashscreen bytes, default theme, and the Jellyboost Discover suite `discover.spec.ts`, which runs against the TMDB/Radarr/Sonarr stub in `stub/server.mjs` (compose service `stub`, host port `JB_STUB_PORT`, default 8097; `scripts/discover-setup.mjs` saves the `jellyboost-discover` config and creates a non-admin user)), `JB_TIMEOUT_SCALE` (default 1; multiplies server/scan/plugin/test timeouts, e.g. 4 for amd64 under emulation), `JB_IMAGE`, `JB_PORT` (8096), `JB_EXPECT_VERSION` (derived from the image tag, else 10.11.11).
Smoke screenshots of the home and series detail pages are written to `e2e/artifacts/screenshots/` on every run.
On failure, container logs and the Playwright report/traces land in `e2e/artifacts/`.
Requires Docker, Node 22 (and ffmpeg, or Docker as fallback). Pass `--keep` to leave the stack up for debugging.
CI: `.github/workflows/jb-e2e.yml` (`workflow_call` / `workflow_dispatch`, input `image`).
