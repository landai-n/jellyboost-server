# Jellyboost e2e harness

Runs any Jellyfin-compatible server image against synthetic media and checks API, web UI, playback and plugin compatibility.

    ./e2e/run.sh [--image IMAGE] [--keep]     # default image: $JB_IMAGE or jellyfin/jellyfin:10.11.11

Steps: `media/generate.sh` (ffmpeg, local or `linuxserver/ffmpeg`; output in gitignored `.cache/media`) ->
`docker compose up` -> `scripts/bootstrap.mjs` (startup wizard via API, random admin password in
`.cache/creds.json`, libraries, scan) -> Playwright smoke suite (`tests/`, chromium) ->
`scripts/plugin-compat.mjs` (installs Open Subtitles from the default catalog and InfuseSync from
Firecore's repo `files.firecore.com`, restarts the container, asserts both `Active`) -> teardown.

Env: `JB_FORK=1` (also run the Jellyboost-only checks: splashscreen bytes, default theme, and the Jellyboost Discover suite `discover.spec.ts`, which runs against the TMDB and jellyboost-grab stub in `stub/server.mjs` (compose service `stub`, host port `JB_STUB_PORT`, default 8097; its grab answers are built from the contract examples in `jellyboost/grab-contract`, mounted into it; `scripts/discover-setup.mjs` saves the `jellyboost-discover` and `jellyboost-grab` settings and creates a non-admin user; `JB_STUB_FROM_SERVER`, default `http://stub:8080`, is the stub's address as the server sees it)), `JB_TIMEOUT_SCALE` (default 1; multiplies server/scan/plugin/test timeouts, e.g. 4 for amd64 under emulation), `JB_IMAGE`, `JB_PORT` (8096), `JB_EXPECT_VERSION` (derived from the image tag, else 10.11.11).

Archive suite (`JB_FORK=1`, `tests/specs/archive.spec.ts`, Playwright project `archive`, runs after smoke and discover): the built-in
archive (tiered storage) against the real image and real ffmpeg. Compose gives the server a writable library volume (`media-init` seeds it
from `.cache/media`; the archive moves files off it) and an LTS volume at `/archives` (`JELLYBOOST_LTS_ROOT=/archives`, set by `run.sh`).
The `lts-watch` sidecar (compose profile `fork`) runs `inotifywait -m -r` on that volume and appends every event to a log that the stub serves on
`GET :JB_STUB_PORT/__lts?from=N`, so each scenario asserts exactly how often the archive disk was opened or read. `scripts/archive-setup.mjs`
saves the mover options (1 MB/s while a reader streams, no STS free-space margin; they are read at startup) and restarts the container once.
Extra media (`media/generate.sh`, fork only): `ArchiveMovies/` A (45 s, embedded + external subtitle, poster), B, D (30 s), C and E (45 s, 4 Mbit/s, about 22 MB each, for
the swap scenarios) and `ArchiveShows/Arch Show` (2 seasons x 3 episodes, 30 s each); the spec adds them as two libraries. Scenarios: archive movie and season,
browse with zero LTS events, details prewarm (one read, debounced), library scan unchanged, direct play with ranges, HLS transcode, external and embedded subtitles,
episode play -> season prefetch, favorite -> restore, manual archive waits for a reader, archive and restore swaps while streaming and seeking (206 + byte-exact).
Policy-origin jobs (play cancels a policy archive) cannot be created through the API yet and are not covered.
Evidence (event counts, timings) is printed by the list reporter as `[archive-evidence]` lines and written to `e2e/artifacts/archive-evidence.json`.

Smoke screenshots of the home and series detail pages are written to `e2e/artifacts/screenshots/` on every run.
On failure, container logs and the Playwright report/traces land in `e2e/artifacts/`.
Requires Docker, Node 22 (and ffmpeg, or Docker as fallback). Pass `--keep` to leave the stack up for debugging.
CI: `.github/workflows/jb-e2e.yml` (`workflow_call` / `workflow_dispatch`, input `image`).
