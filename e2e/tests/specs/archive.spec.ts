import { test, expect } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import http from 'node:http';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { homeLibraryTile, token, uiLogin } from './helpers';

// Jellyboost built-in archive (fork only). The server runs with JELLYBOOST_LTS_ROOT=/archives; that volume is also
// mounted in the lts-watch sidecar, which logs every inotify event on it (open, access, modify, create, delete, ...).
// The stub serves that log on GET /__lts, so every scenario can state exactly how often the archive disk was touched.
// The real server image and the real ffmpeg do all the work (direct play, HLS transcode, subtitle extraction, moves).
const fork = process.env.JB_FORK === '1';
const scale = Number(process.env.JB_TIMEOUT_SCALE || 1) || 1;
const stubUrl = `http://localhost:${process.env.JB_STUB_PORT || 8097}`;
const container = process.env.JB_CONTAINER || 'jb-e2e-server';
const here = dirname(fileURLToPath(import.meta.url));
const mediaDir = resolve(here, '../../.cache/media');
const A = '/Jellyboost/Archive';

test.describe.configure({ mode: 'serial' });
test.skip(!fork, 'JB_FORK != 1');

// ---- plumbing ---------------------------------------------------------------------------------------------------------

let base = '';
let tok = '';
let uid = '';
const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

async function call(path: string, opts: { method?: string; body?: unknown; t?: string } = {}) {
  const r = await fetch(`${base}${path}`, {
    method: opts.method ?? 'GET',
    headers: { Authorization: `MediaBrowser Token="${opts.t ?? tok}"`, ...(opts.body !== undefined ? { 'Content-Type': 'application/json' } : {}) },
    body: opts.body === undefined ? undefined : JSON.stringify(opts.body),
  });
  const text = await r.text();
  let json: any = null;
  try { json = text ? JSON.parse(text) : null; } catch { /* not json */ }
  return { status: r.status, json, text, headers: r.headers };
}
async function ok(path: string, opts: { method?: string; body?: unknown } = {}) {
  const r = await call(path, opts);
  if (r.status >= 300) throw new Error(`${opts.method ?? 'GET'} ${path} -> ${r.status} ${r.text.slice(0, 300)}`);
  return r.json;
}

async function waitFor<T>(what: string, fn: () => Promise<T | false | undefined | null>, timeoutMs = 60_000 * scale, everyMs = 500): Promise<T> {
  const end = Date.now() + timeoutMs;
  let last: unknown;
  for (;;) {
    try {
      const v = await fn();
      if (v) return v;
    } catch (e) { last = e; }
    if (Date.now() > end) throw new Error(`timeout waiting for ${what}${last ? ': ' + String(last) : ''}`);
    await sleep(everyMs);
  }
}

const sh = (cmd: string): string => execFileSync('docker', ['exec', container, 'sh', '-c', cmd], { encoding: 'utf8' });
const exists = (p: string): boolean => { try { sh(`test -e '${p}'`); return true; } catch { return false; } };
const serverLog = (): string => execFileSync('docker', ['logs', container], { encoding: 'utf8', maxBuffer: 256 * 1024 * 1024, stdio: ['ignore', 'pipe', 'pipe'] });

// ---- the inotify log of the LTS volume -----------------------------------------------------------------------------------

interface Ev { ev: string[]; path: string; raw: string }
async function ltsMark(): Promise<number> { return (await (await fetch(`${stubUrl}/__lts?from=999999999`)).json()).total; }
async function ltsSince(mark: number): Promise<Ev[]> {
  const j = await (await fetch(`${stubUrl}/__lts?from=${mark}`)).json();
  return (j.lines as string[]).filter((l) => !l.startsWith('#')).map((raw) => {
    const m = raw.match(/^\d+ (\S+) (.*)$/)!;
    return { ev: m[1].split(','), path: m[2], raw };
  });
}
const ofFile = (evs: Ev[]) => evs.filter((e) => !e.ev.includes('ISDIR'));
const opens = (evs: Ev[], sub?: string) => ofFile(evs).filter((e) => e.ev.includes('OPEN') && (!sub || e.path.includes(sub)));
const accesses = (evs: Ev[], sub?: string) => ofFile(evs).filter((e) => e.ev.includes('ACCESS') && (!sub || e.path.includes(sub)));
/**
 * "Zero LTS opens": no file event at all. Directory events (opendir/readdir of the volume) are only counted, not asserted, unless
 * JB_STRICT_LTS_DIRS=1: Docker Desktop on macOS walks every named volume in the background (observed with the server container
 * stopped: the same 20-event burst of directory opens every few seconds), which no test can tell from a server-side listing.
 */
const strictDirs = process.env.JB_STRICT_LTS_DIRS === '1';
function expectNoLtsTouch(evs: Ev[]) {
  const relevant = strictDirs ? evs : ofFile(evs);
  expect(relevant, relevant.map((e) => e.raw).join('\n')).toHaveLength(0);
}
const counts = (evs: Ev[]) => {
  const c: Record<string, number> = {};
  for (const e of evs) for (const k of e.ev) c[k] = (c[k] ?? 0) + 1;
  return c;
};

// ---- evidence (written to e2e/artifacts/archive-evidence.json and printed in the list reporter) ----------------------------

const evidence: Record<string, unknown> = {};
function note(scenario: string, data: Record<string, unknown>) {
  evidence[scenario] = { ...(evidence[scenario] as object), ...data };
  console.log(`[archive-evidence] ${scenario}: ${JSON.stringify(data)}`);
}

// ---- archive helpers ----------------------------------------------------------------------------------------------------

const tierOf = async (id: string) => ok(`${A}/Items/${id}/Tier`);
const fileTier = async (id: string) => (await tierOf(id)).Files[0];
async function waitSummary(id: string, summary: string, timeoutMs = 90_000 * scale) {
  return waitFor(`${id} tier ${summary}`, async () => { const t = await tierOf(id); return t.Summary === summary ? t : false; }, timeoutMs, 400);
}
async function jobsOf(itemId: string, filter: Partial<{ Origin: string; Kind: string }> = {}) {
  const page = await ok(`${A}/Jobs?limit=500`);
  return (page.Items as any[]).filter((j) => j.ItemId === itemId && Object.entries(filter).every(([k, v]) => j[k] === v));
}
async function waitJobsDone(ids: string[], timeoutMs = 120_000 * scale) {
  return waitFor(`jobs ${ids.length} done`, async () => {
    const page = await ok(`${A}/Jobs?limit=500`);
    const mine = (page.Items as any[]).filter((j) => ids.includes(j.Id));
    const bad = mine.find((j) => ['failed', 'cancelled'].includes(j.State));
    if (bad) throw Object.assign(new Error(`job ${bad.Title} ${bad.State}: ${bad.LastError}`), { fatal: true });
    return mine.length === ids.length && mine.every((j) => j.State === 'done') ? mine : false;
  }, timeoutMs, 400);
}
async function archive(id: string) { return ok(`${A}/Items/${id}/Archive`, { method: 'POST' }); }
async function restore(id: string) { return ok(`${A}/Items/${id}/Restore`, { method: 'POST' }); }
async function archiveAndWait(id: string) {
  const r = await archive(id);
  if (r.Jobs.length) await waitJobsDone(r.Jobs.map((j: any) => j.Id));
  await waitSummary(id, 'LTS');
  return r;
}
async function restoreAndWait(id: string) {
  const r = await restore(id);
  if (r.Jobs.length) await waitJobsDone(r.Jobs.map((j: any) => j.Id));
  await waitSummary(id, 'STS');
  return r;
}
const status = () => ok(`${A}/Status`);
/** Readers (streams, transcodes, extractions) must all be released once their client is gone: a leaked one blocks drains and throttles the mover. */
async function readersGone(label: string, timeoutMs = 60_000 * scale) {
  const t0 = Date.now();
  let last = -1;
  try {
    await waitFor(`no active readers after ${label}`, async () => { last = (await status()).ActiveReaders; return last === 0; }, timeoutMs, 500);
  } finally {
    note('readers-released', { [label]: { msUntilZero: Date.now() - t0, lastCount: last } });
  }
}

// ---- streaming helpers --------------------------------------------------------------------------------------------------

const streamUrl = (id: string) => `${base}/Videos/${id}/stream?static=true&mediaSourceId=${id}`;
async function rangeGet(url: string, start: number, end: number) {
  const r = await fetch(url, { headers: { Authorization: `MediaBrowser Token="${tok}"`, Range: `bytes=${start}-${end}` } });
  const buf = Buffer.from(await r.arrayBuffer());
  return { status: r.status, contentRange: r.headers.get('content-range'), buf };
}
const sha = (b: Buffer) => createHash('sha256').update(b).digest('hex');
const hostFile = (rel: string) => readFileSync(resolve(mediaDir, rel));

/** A client that keeps a stream open and reads it slowly (16 KB / 500 ms): a reader that lasts. */
function holdStream(url: string) {
  let bytes = 0;
  let status = 0;
  let closed = false;
  const req = http.get(url, { headers: { Authorization: `MediaBrowser Token="${tok}"` } }, (res) => {
    status = res.statusCode ?? 0;
    res.on('readable', () => { /* read() below */ });
    const timer = setInterval(() => {
      const c = res.read(16 * 1024);
      if (c) bytes += c.length;
    }, 500);
    res.on('close', () => clearInterval(timer));
    res.on('error', () => clearInterval(timer));
  });
  req.on('error', () => { /* destroyed on purpose */ });
  return {
    get status() { return status; },
    get bytes() { return bytes; },
    get closed() { return closed; },
    stop() { closed = true; req.destroy(); },
  };
}

async function playStart(itemId: string, playSessionId = randomUUID()) {
  await ok('/Sessions/Playing', { method: 'POST', body: { ItemId: itemId, MediaSourceId: itemId, PlaySessionId: playSessionId, PositionTicks: 0, CanSeek: true, IsPaused: false, PlayMethod: 'DirectPlay' } });
  return playSessionId;
}
async function playStop(itemId: string, playSessionId: string) {
  await ok('/Sessions/Playing/Stopped', { method: 'POST', body: { ItemId: itemId, MediaSourceId: itemId, PlaySessionId: playSessionId, PositionTicks: 100_000_000 } });
}

// ---- fixtures ---------------------------------------------------------------------------------------------------------------

const M: Record<'A' | 'B' | 'C' | 'D' | 'E', string> = { A: '', B: '', C: '', D: '', E: '' };
let seriesId = '';
const season: Record<number, string> = {};
const ep: Record<number, Record<number, string>> = { 1: {}, 2: {} };
const SRC = {
  C: 'ArchiveMovies/Arch Movie C (2022)/Arch Movie C (2022).mkv',
  E: 'ArchiveMovies/Arch Movie E (2024)/Arch Movie E (2024).mkv',
  A: 'ArchiveMovies/Arch Movie A (2020)/Arch Movie A (2020).mkv',
};
// the LTS path mirrors the path below the PARENT of the library root: /media/ArchiveMovies/X -> /archives/ArchiveMovies/X
const LTS_OF = (name: string, file = name) => `/archives/ArchiveMovies/${name}/${file}`;

test.beforeAll(async ({ baseURL }) => {
  test.setTimeout(600_000 * scale);
  base = baseURL!;
  tok = await token(base);
  uid = (await ok('/Users/Me')).Id;

  // marker written by the sidecar once its inotify watches exist
  await waitFor('lts-watch ready', async () => {
    const j = await (await fetch(`${stubUrl}/__lts`)).json();
    return (j.lines as string[]).includes('# ready');
  }, 120_000 * scale, 1000);

  const st = await status();
  expect(st.Enabled, 'archive must be enabled by JELLYBOOST_LTS_ROOT').toBe(true);

  // libraries (idempotent)
  const have = (await ok('/Library/VirtualFolders')).map((v: any) => v.Name);
  const opts = (path: string) => ({ EnableRealtimeMonitor: false, EnableInternetProviders: false, AutomaticRefreshIntervalDays: 0, SaveLocalMetadata: false, MetadataSavers: [], PathInfos: [{ Path: path }] });
  for (const [name, type, path] of [['Archive Movies', 'movies', '/media/ArchiveMovies'], ['Archive Shows', 'tvshows', '/media/ArchiveShows']]) {
    if (!have.includes(name)) await ok(`/Library/VirtualFolders?name=${encodeURIComponent(name)}&collectionType=${type}&refreshLibrary=false`, { method: 'POST', body: { LibraryOptions: opts(path) } });
  }
  await ok('/Library/Refresh', { method: 'POST' });

  const lookup = async () => {
    const r = await ok('/Items?Recursive=true&IncludeItemTypes=Movie,Series,Season,Episode&Fields=Path');
    return (r.Items as any[]).filter((i) => (i.Path ?? '').startsWith('/media/Archive'));
  };
  let seen = 'nothing yet';
  const all = await waitFor('archive libraries scanned (want 5 movies, 1 series, 2 seasons, 6 episodes)', async () => {
    const items = await lookup();
    const n = (t: string) => items.filter((i) => i.Type === t).length;
    seen = `${n('Movie')} movies, ${n('Series')} series, ${n('Season')} seasons, ${n('Episode')} episodes`;
    if (n('Movie') === 5 && n('Series') === 1 && n('Season') === 2 && n('Episode') === 6) return items;
    throw new Error(`last seen: ${seen}`);
  }, 240_000 * scale, 2000);
  for (const l of 'ABCDE') M[l as keyof typeof M] = all.find((i) => i.Type === 'Movie' && i.Name.startsWith(`Arch Movie ${l}`)).Id;
  seriesId = all.find((i) => i.Type === 'Series').Id;
  for (const s of all.filter((i) => i.Type === 'Season')) season[s.IndexNumber] = s.Id;
  for (const e of all.filter((i) => i.Type === 'Episode')) ep[e.ParentIndexNumber][e.IndexNumber] = e.Id;
  expect(Object.keys(season).length).toBe(2);
  await sleep(5000 * Math.min(scale, 2)); // let the metadata refresh of the new items settle before measuring anything
});

test.afterAll(() => {
  try {
    const dir = resolve(here, '../../artifacts');
    mkdirSync(dir, { recursive: true });
    writeFileSync(resolve(dir, 'archive-evidence.json'), JSON.stringify(evidence, null, 2));
  } catch { /* best effort */ }
});

// ---- scenarios --------------------------------------------------------------------------------------------------------------

test('archive a movie and a season: jobs finish, tier is LTS, files really moved', async () => {
  const mark = await ltsMark();
  const t0 = Date.now();
  const movie = await archiveAndWait(M.A);
  const sea = await archiveAndWait(season[1]);
  const ms = Date.now() - t0;
  expect(movie.Queued).toBe(1);
  expect(sea.Queued).toBe(3);

  const mt = await fileTier(M.A);
  expect(mt).toMatchObject({ Tier: 'LTS', ServedFromLts: true, LtsPath: LTS_OF('Arch Movie A (2020)', 'Arch Movie A (2020).mkv') });
  expect(await tierOf(season[1])).toMatchObject({ Summary: 'LTS' });
  expect((await tierOf(season[1])).Files.every((f: any) => f.Tier === 'LTS')).toBe(true);
  expect((await tierOf(season[2])).Summary).toBe('STS');
  expect((await tierOf(seriesId)).Summary).toBe('MIXED');

  // the bytes really moved: the video and its external subtitle are on LTS, no longer on STS; the artwork stays on STS
  expect(exists(mt.LtsPath)).toBe(true);
  expect(exists(mt.LtsPath.replace(/\.mkv$/, '.en.srt'))).toBe(true);
  expect(exists('/media/ArchiveMovies/Arch Movie A (2020)/Arch Movie A (2020).mkv')).toBe(false);
  expect(exists('/media/ArchiveMovies/Arch Movie A (2020)/Arch Movie A (2020).en.srt')).toBe(false);
  expect(exists('/media/ArchiveMovies/Arch Movie A (2020)/poster.jpg')).toBe(true);
  expect(exists('/media/ArchiveShows/Arch Show (2015)/Season 01/Arch Show S01E01.mkv')).toBe(false);
  expect(exists('/archives/ArchiveShows/Arch Show (2015)/Season 01/Arch Show S01E01.mkv')).toBe(true);
  expect(exists('/media/ArchiveShows/Arch Show (2015)/Season 02/Arch Show S02E01.mkv')).toBe(true);

  const evs = await ltsSince(mark);
  note('archive-movie-and-season', { jobs: movie.Jobs.length + sea.Jobs.length, ms, ltsEvents: counts(evs), ltsOpensByMover: opens(evs).length });
  // sanity of the watcher itself: the copy was seen
  expect(opens(evs).length).toBeGreaterThan(0);
  expect((await status()).FileStates.LTS).toBe(4);
});

test('browsing home and library lists opens nothing on LTS; a prewarm is the only LTS read until details are opened', async ({ page }) => {
  test.setTimeout(240_000 * scale);
  await sleep(3000); // trailing events of the previous move
  const mark = await ltsMark();

  // API: every list an app builds its home and library screens from
  const lists = [
    '/UserViews',
    `/Items/Latest?userId=${uid}&Limit=20&Fields=PrimaryImageAspectRatio,Path,MediaSources`,
    `/Shows/NextUp?userId=${uid}&Fields=Path,MediaSources`,
    `/UserItems/Resume?userId=${uid}&MediaTypes=Video&Fields=Path,MediaSources`,
    `/Items?userId=${uid}&Recursive=true&IncludeItemTypes=Movie,Series&Fields=PrimaryImageAspectRatio,MediaSourceCount,Path,MediaStreams,DateCreated&SortBy=SortName`,
    `/Items?userId=${uid}&Recursive=true&IncludeItemTypes=Episode&Fields=Path,MediaSources&SortBy=ParentIndexNumber,IndexNumber`,
    `/Shows/${seriesId}/Seasons?userId=${uid}&Fields=ItemCounts`,
    `/Shows/${seriesId}/Episodes?userId=${uid}&seasonId=${season[1]}&Fields=Overview,MediaSources`,
    `/Items?userId=${uid}&ParentId=${season[1]}&Fields=Path`,
    `/Search/Hints?userId=${uid}&searchTerm=Arch`,
    `/Items/Filters?userId=${uid}&IncludeItemTypes=Movie`,
    `/Items/${M.A}/Images/Primary`,
  ];
  for (const q of lists) {
    const r = await call(q);
    expect(r.status, q).toBeLessThan(300);
  }
  const pri = await call(`/Items/${M.A}/Images/Primary`);
  expect(pri.status).toBe(200); // the local poster was copied to the internal metadata folder before the move

  // UI: sign in, home, the movie and series library pages
  await uiLogin(page);
  await expect(homeLibraryTile(page, 'Archive Movies')).toBeVisible({ timeout: 30_000 });
  const views = await ok('/UserViews');
  const mv = views.Items.find((v: any) => v.Name === 'Archive Movies');
  const sv = views.Items.find((v: any) => v.Name === 'Archive Shows');
  await page.goto(`/web/index.html#/movies?topParentId=${mv.Id}&collectionType=movies`);
  await expect(page.locator('.card[data-type="Movie"]:visible')).toHaveCount(5, { timeout: 30_000 });
  await page.goto(`/web/index.html#/tv?topParentId=${sv.Id}&collectionType=tvshows`);
  await expect(page.locator('.card[data-type="Series"]:visible')).toHaveCount(1, { timeout: 30_000 });
  await page.waitForLoadState('networkidle').catch(() => {});
  await sleep(4000);

  const evs = await ltsSince(mark);
  note('browse-zero-lts', { apiCalls: lists.length, uiPages: 3, ltsFileEvents: ofFile(evs).length, ltsDirEvents: evs.length - ofFile(evs).length, detail: counts(evs) });
  expectNoLtsTouch(evs);
  expect((await tierOf(M.A)).Summary).toBe('LTS');
});

test('opening details of an archived movie prewarms it: exactly one LTS read, debounced', async ({ page }) => {
  test.setTimeout(240_000 * scale);
  const movieLts = 'Arch Movie A (2020).mkv';
  const mark = await ltsMark();

  expect((await call(`/Items/${M.A}?userId=${uid}`)).status).toBe(200);
  await waitFor('prewarm read of the archived movie', async () => opens(await ltsSince(mark), movieLts).length >= 1, 60_000 * scale);
  await sleep(2500);
  const first = await ltsSince(mark);
  // open it again: twice by API, once in the web UI
  expect((await call(`/Items/${M.A}?userId=${uid}`)).status).toBe(200);
  expect((await call(`/Items/${M.A}?userId=${uid}`)).status).toBe(200);
  await uiLogin(page);
  await page.goto(`/web/index.html#/details?id=${M.A}`);
  await expect(page.locator('h1, .itemName').filter({ hasText: 'Arch Movie A' }).first()).toBeVisible({ timeout: 30_000 });
  await page.waitForLoadState('networkidle').catch(() => {});
  await sleep(4000);
  const all = await ltsSince(mark);

  note('details-prewarm-movie', {
    afterFirstOpen: counts(first), afterThreeMoreOpens: counts(all),
    opensOfMovie: opens(all, movieLts).length, accessesOfMovie: accesses(all, movieLts).length, otherFileEvents: ofFile(all).filter((e) => !e.path.includes(movieLts)).length,
  });
  expect(opens(first, movieLts), first.map((e) => e.raw).join('\n')).toHaveLength(1);
  expect(accesses(first, movieLts).length).toBeGreaterThan(0);
  expect(opens(all, movieLts), all.map((e) => e.raw).join('\n')).toHaveLength(1);
  expect(ofFile(all).filter((e) => !e.path.includes(movieLts)), 'nothing but the prewarm read happened').toHaveLength(0);
  expect(ofFile(all).filter((e) => e.ev.some((k) => ['MODIFY', 'CREATE', 'DELETE', 'MOVED_TO', 'MOVED_FROM'].includes(k)))).toHaveLength(0);
  expect((await fileTier(M.A)).Tier).toBe('LTS'); // a prewarm is a read, not a restore

  // series and season details wake the file of the next episode to watch (Season 1 is archived, Season 2 is not)
  const sMark = await ltsMark();
  expect((await call(`/Items/${seriesId}?userId=${uid}`)).status).toBe(200);
  await waitFor('prewarm of the first episode', async () => opens(await ltsSince(sMark), 'S01E01').length >= 1, 60_000 * scale);
  expect((await call(`/Items/${seriesId}?userId=${uid}`)).status).toBe(200);
  expect((await call(`/Items/${season[1]}?userId=${uid}`)).status).toBe(200);
  expect((await call(`/Items/${season[2]}?userId=${uid}`)).status).toBe(200); // on STS: nothing to wake
  await sleep(3000);
  const se = await ltsSince(sMark);
  note('details-prewarm-series', { opensS01E01: opens(se, 'S01E01').length, otherOpens: opens(se).filter((e) => !e.path.includes('S01E01')).length, counts: counts(se) });
  expect(opens(se, 'S01E01'), se.map((e) => e.raw).join('\n')).toHaveLength(1);
  expect(opens(se).filter((e) => !e.path.includes('S01E01'))).toHaveLength(0);
});

test('library scan leaves items, user data and images unchanged and touches nothing on LTS', async () => {
  test.setTimeout(240_000 * scale);
  // some user data to preserve
  await ok(`/UserItems/${M.A}/UserData?userId=${uid}`, { method: 'POST', body: { PlaybackPositionTicks: 123_000_000, Likes: true } });
  await ok(`/UserPlayedItems/${ep[1][1]}?userId=${uid}`, { method: 'POST' });
  await sleep(1500);

  const ids = [M.A, M.B, M.C, M.D, M.E, seriesId, season[1], season[2], ...Object.values(ep[1]), ...Object.values(ep[2])];
  const snapshot = async () => {
    const r = await ok(`/Items?userId=${uid}&Ids=${ids.join(',')}&Fields=Path,DateCreated,MediaSources,MediaStreams,ProviderIds,ParentId`);
    const out = (r.Items as any[]).map((i) => ({
      Id: i.Id, Name: i.Name, Type: i.Type, Path: i.Path, ParentId: i.ParentId, RunTimeTicks: i.RunTimeTicks, DateCreated: i.DateCreated,
      ImageTags: i.ImageTags, IdxP: i.ParentIndexNumber, Idx: i.IndexNumber,
      UserData: { Played: i.UserData?.Played, Pos: i.UserData?.PlaybackPositionTicks, Fav: i.UserData?.IsFavorite, Likes: i.UserData?.Likes, PlayCount: i.UserData?.PlayCount },
      Sources: (i.MediaSources ?? []).map((s: any) => ({ Id: s.Id, Path: s.Path, Size: s.Size, Container: s.Container, Streams: s.MediaStreams.map((x: any) => [x.Index, x.Type, x.Codec, x.IsExternal, x.Path]) })),
    }));
    return out.sort((a, b) => a.Id.localeCompare(b.Id));
  };
  const imgSha = async () => {
    const r = await fetch(`${base}/Items/${M.A}/Images/Primary`, { headers: { Authorization: `MediaBrowser Token="${tok}"` } });
    return { status: r.status, sha: sha(Buffer.from(await r.arrayBuffer())) };
  };
  const before = await snapshot();
  const imgBefore = await imgSha();
  const tiersBefore = (await status()).FileStates;
  expect(before.find((i) => i.Id === M.A)!.UserData.Pos).toBe(123_000_000);
  expect(before.find((i) => i.Id === ep[1][1])!.UserData.Played).toBe(true);
  expect(imgBefore.status).toBe(200);

  const mark = await ltsMark();
  await ok('/Library/Refresh', { method: 'POST' });
  await sleep(3000);
  await waitFor('library scan finished', async () => {
    const t = (await ok('/ScheduledTasks')).find((x: any) => x.Key === 'RefreshLibrary');
    return t && t.State === 'Idle' ? true : false;
  }, 180_000 * scale, 1000);
  await sleep(4000);

  const after = await snapshot();
  const evs = await ltsSince(mark);
  note('library-scan', { items: after.length, ltsFileEvents: ofFile(evs).length, ltsDirEvents: evs.length - ofFile(evs).length, detail: counts(evs), fileStatesBefore: tiersBefore, fileStatesAfter: (await status()).FileStates });
  expect(after).toEqual(before);
  expect(await imgSha()).toEqual(imgBefore);
  expect((await status()).FileStates).toEqual(tiersBefore);
  expectNoLtsTouch(evs);
  // the archived files are still not on STS (a scan must not resurrect them) and still on LTS
  expect(exists('/media/ArchiveMovies/Arch Movie A (2020)/Arch Movie A (2020).mkv')).toBe(false);
  expect(exists('/archives/ArchiveMovies/Arch Movie A (2020)/Arch Movie A (2020).mkv')).toBe(true);
  expect((await tierOf(season[1])).Summary).toBe('LTS');
});

test('direct play of an archived movie: static stream with ranges returns the right bytes from LTS', async () => {
  const src = hostFile(SRC.A);
  const url = streamUrl(M.A);
  const mark = await ltsMark();

  const ranges: Array<[number, number]> = [[0, 1023], [4096, 65535], [Math.floor(src.length / 2), Math.floor(src.length / 2) + 9999], [src.length - 4096, src.length - 1]];
  const results: unknown[] = [];
  for (const [s, e] of ranges) {
    const r = await rangeGet(url, s, e);
    expect(r.status, `range ${s}-${e}`).toBe(206);
    expect(r.contentRange).toBe(`bytes ${s}-${e}/${src.length}`);
    expect(sha(r.buf), `sha of range ${s}-${e}`).toBe(sha(src.subarray(s, e + 1)));
    results.push({ s, e, sha: sha(r.buf).slice(0, 12) });
  }
  const full = await fetch(url, { headers: { Authorization: `MediaBrowser Token="${tok}"` } });
  expect(full.status).toBe(200);
  expect(sha(Buffer.from(await full.arrayBuffer()))).toBe(sha(src));
  // open-ended and suffix ranges
  const open = await fetch(url, { headers: { Authorization: `MediaBrowser Token="${tok}"`, Range: `bytes=${src.length - 100}-` } });
  expect(open.status).toBe(206);
  expect(Buffer.from(await open.arrayBuffer()).equals(src.subarray(src.length - 100))).toBe(true);

  await sleep(2500);
  const evs = await ltsSince(mark);
  note('direct-play', { ranges: results, ltsOpens: opens(evs).length, ltsAccesses: accesses(evs).length, onlyOnMovieFile: ofFile(evs).every((e) => e.path.endsWith('Arch Movie A (2020).mkv')) });
  expect(opens(evs).length).toBeGreaterThanOrEqual(3);
  expect(ofFile(evs).every((e) => e.path.endsWith('Arch Movie A (2020).mkv'))).toBe(true);
  expect((await fileTier(M.A)).Tier).toBe('LTS');
});

test('HLS transcode of an archived movie works from LTS with real ffmpeg', async () => {
  test.setTimeout(300_000 * scale);
  const logBefore = serverLog().length;
  const playSession = randomUUID();
  const pb = await ok(`/Items/${M.A}/PlaybackInfo?userId=${uid}`, {
    method: 'POST',
    body: {
      UserId: uid, MediaSourceId: M.A, MaxStreamingBitrate: 20_000, StartTimeTicks: 0,
      EnableDirectPlay: false, EnableDirectStream: false, EnableTranscoding: true, AllowVideoStreamCopy: false, AllowAudioStreamCopy: false, AutoOpenLiveStream: false,
      DeviceProfile: {
        Name: 'jb-e2e', MaxStreamingBitrate: 20_000, DirectPlayProfiles: [], ContainerProfiles: [], CodecProfiles: [],
        TranscodingProfiles: [{ Container: 'ts', Type: 'Video', VideoCodec: 'h264', AudioCodec: 'aac', Protocol: 'hls', Context: 'Streaming', MaxAudioChannels: '2', MinSegments: 1, BreakOnNonKeyFrames: true }],
        SubtitleProfiles: [{ Format: 'srt', Method: 'External' }],
      },
    },
  });
  const src = pb.MediaSources[0];
  expect(src.Path, 'the media source path in PlaybackInfo').toContain('/archives/');
  expect(src.SupportsDirectPlay).toBe(false);
  expect(src.TranscodingUrl, JSON.stringify(src).slice(0, 600)).toBeTruthy();
  expect(src.TranscodingUrl).toContain('master.m3u8');

  const mark = await ltsMark();
  const t0 = Date.now();
  const master = await call(src.TranscodingUrl);
  expect(master.status, master.text.slice(0, 500)).toBe(200);
  expect(master.text.startsWith('#EXTM3U')).toBe(true);
  const masterUrl = new URL(src.TranscodingUrl, base);
  const variantRel = master.text.split('\n').find((l) => l && !l.startsWith('#'))!;
  const variantUrl = new URL(variantRel, masterUrl);
  const variant = await call(variantUrl.pathname + variantUrl.search);
  expect(variant.status, variant.text.slice(0, 500)).toBe(200);
  const segs = variant.text.split('\n').filter((l) => l && !l.startsWith('#'));
  expect(segs.length).toBeGreaterThanOrEqual(3);
  const got: Array<{ seg: string; bytes: number }> = [];
  for (const seg of segs.slice(0, 3)) {
    const u = new URL(seg, variantUrl);
    const r = await fetch(u, { headers: { Authorization: `MediaBrowser Token="${tok}"` } });
    expect(r.status, seg).toBe(200);
    const b = Buffer.from(await r.arrayBuffer());
    expect(b.length, seg).toBeGreaterThan(188 * 10);
    expect(b[0], 'MPEG-TS sync byte').toBe(0x47);
    expect(b.length % 188, 'whole TS packets').toBe(0);
    got.push({ seg: seg.split('?')[0], bytes: b.length });
  }
  const ms = Date.now() - t0;
  const rd = (await status()).ActiveReaders;
  await sleep(2000);
  const evs = await ltsSince(mark);
  // stop the transcode so its input is released
  const killed = await call(`/Videos/ActiveEncodings?deviceId=${encodeURIComponent(new URL(src.TranscodingUrl, base).searchParams.get('DeviceId') ?? '')}&playSessionId=${encodeURIComponent(new URL(src.TranscodingUrl, base).searchParams.get('PlaySessionId') ?? playSession)}`, { method: 'DELETE' });
  expect(killed.status).toBe(204);

  await readersGone('hls-transcode-killed');
  const log = serverLog().slice(logBefore);
  note('hls-transcode', { transcodeMs: ms, segments: got, activeReadersDuringTranscode: rd, ltsOpens: opens(evs).length, ltsAccesses: accesses(evs).length, counts: counts(evs) });
  expect(opens(evs).length, 'ffmpeg opened the archived file').toBeGreaterThanOrEqual(1);
  expect(ofFile(evs).every((e) => e.path.endsWith('Arch Movie A (2020).mkv'))).toBe(true);
  expect(log).not.toContain('Refusing to read an archived file');
  expect((await fileTier(M.A)).Tier).toBe('LTS');
});

test('playing an archived episode prefetches its season; the playing episode stays on LTS until playback stops', async () => {
  test.setTimeout(300_000 * scale);
  // state: Season 1 on LTS (E01 was prewarmed and marked played earlier)
  for (const n of [1, 2, 3]) expect((await fileTier(ep[1][n])).Tier).toBe('LTS');
  const mark = await ltsMark();

  // play E02: a real range read from LTS, and the playback report the clients send
  const r = await rangeGet(streamUrl(ep[1][2]), 0, 65535);
  expect(r.status).toBe(206);
  const ps = await playStart(ep[1][2]);

  // E03 (after the playing one) is restored by a prefetch job; E02 is paused behind its own stream
  await waitFor('prefetch job of E03 done', async () => (await jobsOf(ep[1][3], { Origin: 'prefetch' })).some((j) => j.State === 'done'), 120_000 * scale, 500);
  await waitSummary(ep[1][3], 'STS');
  const j2 = await jobsOf(ep[1][2], { Origin: 'prefetch' });
  expect(j2.length, 'a prefetch job exists for the playing episode').toBe(1);
  expect(j2[0].State).toBe('paused');
  await sleep(4000);
  expect((await fileTier(ep[1][2])).Tier, 'the playing episode stays on LTS while playing').toBe('LTS');
  expect(exists('/archives/ArchiveShows/Arch Show (2015)/Season 01/Arch Show S01E02.mkv')).toBe(true);
  expect((await fileTier(ep[1][1])).Tier, 'the episode before the playing one is not prefetched').toBe('LTS');
  expect(await jobsOf(ep[1][1], { Origin: 'prefetch' })).toHaveLength(0);
  expect(exists('/media/ArchiveShows/Arch Show (2015)/Season 01/Arch Show S01E03.mkv')).toBe(true);

  // stop: now it moves
  await playStop(ep[1][2], ps);
  await waitFor('prefetch job of E02 done', async () => (await jobsOf(ep[1][2], { Origin: 'prefetch' })).some((j) => j.State === 'done'), 120_000 * scale, 500);
  await waitSummary(ep[1][2], 'STS');
  expect(exists('/media/ArchiveShows/Arch Show (2015)/Season 01/Arch Show S01E02.mkv')).toBe(true);
  // the restored files are byte-identical to the generated ones
  const e2 = await rangeGet(streamUrl(ep[1][2]), 0, 1_000_000);
  expect(sha(e2.buf)).toBe(sha(hostFile('ArchiveShows/Arch Show (2015)/Season 01/Arch Show S01E02.mkv').subarray(0, e2.buf.length)));
  // the LTS copies are deleted (the restore itself woke the disk, so the deferred delete may run)
  await waitFor('LTS copies of E02/E03 deleted', async () => !exists('/archives/ArchiveShows/Arch Show (2015)/Season 01/Arch Show S01E02.mkv') && !exists('/archives/ArchiveShows/Arch Show (2015)/Season 01/Arch Show S01E03.mkv'), 90_000 * scale, 1000).catch(() => undefined);
  const evs = await ltsSince(mark);
  const left = [2, 3].filter((n) => exists(`/archives/ArchiveShows/Arch Show (2015)/Season 01/Arch Show S01E0${n}.mkv`));
  note('season-prefetch', { jobs: (await ok(`${A}/Jobs?limit=500`)).Items.filter((j: any) => j.Origin === 'prefetch').map((j: any) => `${j.Title}:${j.State}`), ltsEvents: counts(evs), ltsCopiesLeft: left, status: await status() });
  expect(left, 'LTS copies deleted after the restore').toHaveLength(0);
  expect((await fileTier(ep[1][1])).Tier).toBe('LTS');
  expect((await tierOf(season[1])).Summary).toBe('MIXED');
});

test('favoriting an archived movie restores it; the LTS copy is removed once nothing reads it', async () => {
  test.setTimeout(240_000 * scale);
  await archiveAndWait(M.B);
  const lts = (await fileTier(M.B)).LtsPath as string;
  expect(exists(lts)).toBe(true);
  const mark = await ltsMark();

  await ok(`/UserFavoriteItems/${M.B}?userId=${uid}`, { method: 'POST' });
  await waitFor('favorite restore job', async () => (await jobsOf(M.B, { Origin: 'favorite' })).length > 0, 30_000 * scale, 300);
  await waitJobsDone((await jobsOf(M.B, { Origin: 'favorite' })).map((j) => j.Id));
  await waitSummary(M.B, 'STS');
  expect(exists('/media/ArchiveMovies/Arch Movie B (2021)/Arch Movie B (2021).mkv')).toBe(true);
  const t0 = Date.now();
  const gone = await waitFor('LTS copy deleted', async () => !exists(lts), 60_000 * scale, 500).then(() => true, () => false);
  const st = await status();
  note('favorite-restore', { lts: lts, ltsCopyDeleted: gone, msUntilDeleted: Date.now() - t0, ltsAwake: st.LtsAwake, pendingLtsDeletes: st.PendingLtsDeletes, ltsEvents: counts(await ltsSince(mark)), jobs: (await jobsOf(M.B)).map((j) => `${j.Kind}/${j.Origin}:${j.State}`) });
  expect(await jobsOf(M.B, { Origin: 'favorite' }), 'one restore job, no duplicates').toHaveLength(1);
  expect(gone, `LTS copy still present; status ${JSON.stringify(st)}`).toBe(true);
  expect((await fileTier(M.B)).Tier).toBe('STS');
  // the restored file plays and is the same file
  const b = await rangeGet(streamUrl(M.B), 0, 99999);
  expect(b.status).toBe(206);
  expect(sha(b.buf)).toBe(sha(hostFile('ArchiveMovies/Arch Movie B (2021)/Arch Movie B (2021).mkv').subarray(0, 100000)));
  // favoriting again changes nothing
  await ok(`/UserFavoriteItems/${M.B}?userId=${uid}`, { method: 'POST' });
  await sleep(2000);
  expect((await fileTier(M.B)).Tier).toBe('STS');
});

test('manual archive while the file is read: it waits for the reader, then moves', async () => {
  test.setTimeout(300_000 * scale);
  // a held stream needs a file larger than the socket buffers, so the large file E is both read and archived here
  const base0 = (await status()).ActiveReaders; // a subtitle extraction lease may still be running
  const holder = holdStream(streamUrl(M.E));
  try {
    await waitFor('reader registered', async () => (await status()).ActiveReaders > base0, 30_000 * scale, 300);
    const ps = await playStart(M.E);
    const r = await archive(M.E);
    expect(r.Queued).toBe(1);
    // the job stays queued and the file stays on STS while the reader is open
    await sleep(8000);
    const jobs = await jobsOf(M.E, { Kind: 'archive' });
    expect(['queued', 'paused']).toContain(jobs[0].State);
    expect((await fileTier(M.E)).Tier).toBe('STS');
    expect(exists('/media/ArchiveMovies/Arch Movie E (2024)/Arch Movie E (2024).mkv')).toBe(true);
    const mid = await rangeGet(streamUrl(M.E), 1_000_000, 1_999_999);
    expect(mid.status).toBe(206);
    expect(sha(mid.buf)).toBe(sha(hostFile(SRC.E).subarray(1_000_000, 2_000_000)));

    const t0 = Date.now();
    holder.stop();
    await playStop(M.E, ps);
    await waitFor('held stream released', async () => (await status()).ActiveReaders <= base0, 30_000 * scale, 100);
    const tFree = Date.now() - t0;
    await waitJobsDone(jobs.map((j) => j.Id));
    await waitSummary(M.E, 'LTS');
    note('archive-waits-for-reader', { heldBytesRead: holder.bytes, waitedMs: 8000, readersFreedMs: tFree, movedMsAfterRelease: Date.now() - t0, finalTier: (await fileTier(M.E)).Tier });
    expect(exists('/media/ArchiveMovies/Arch Movie E (2024)/Arch Movie E (2024).mkv')).toBe(false);
  } finally {
    holder.stop();
  }
});

test('archive in flight while streaming: playback continues across the swap, the STS copy is kept until the stream ends', async () => {
  test.setTimeout(480_000 * scale);
  const src = hostFile(SRC.C);
  const url = streamUrl(M.C);
  const stsPath = '/media/ArchiveMovies/Arch Movie C (2022)/Arch Movie C (2022).mkv';
  const ltsPath = '/archives/ArchiveMovies/Arch Movie C (2022)/Arch Movie C (2022).mkv';
  expect((await fileTier(M.C)).Tier).toBe('STS');

  // a keeper reader on another file switches the mover to its throttled rate (1 MB/s) before the job starts
  await restoreAndWait(M.E);
  const base0 = (await status()).ActiveReaders;
  const keeper = holdStream(streamUrl(M.E));
  let holder: ReturnType<typeof holdStream> | undefined;
  let ps = '';
  try {
    await waitFor('keeper registered', async () => (await status()).ActiveReaders > base0, 30_000 * scale, 300);
    const r = await archive(M.C);
    expect(r.Queued).toBe(1);
    const timeline: Array<{ s: number; tier: string; done?: number }> = [];
    const t0 = Date.now();
    const lap = async () => {
      const f = await fileTier(M.C);
      const j = (await jobsOf(M.C, { Kind: 'archive' }))[0];
      timeline.push({ s: Math.round((Date.now() - t0) / 100) / 10, tier: f.Tier, done: j?.BytesDone });
      return f.Tier as string;
    };
    await waitFor('archiving in progress', async () => (await lap()) === 'ARCHIVING', 60_000 * scale, 200);
    const st = await status();
    ps = await playStart(M.C);
    holder = holdStream(url);
    await waitFor('player reader registered', async () => (await status()).ActiveReaders > base0 + 1, 30_000 * scale, 200);

    // seek around while the copy runs and across the swap: every response is a 206 with the right bytes
    let n = 0, afterSwap = 0, sawArchiving = 0, sawDraining = 0;
    const offsets = [0, 3_000_000, 9_999_000, 15_000_000, 20_000_000, 5_000_000, 12_345_678, 21_000_000, 1_000, 18_000_000];
    const deadline = Date.now() + 240_000 * scale;
    for (;;) {
      const tier = await lap();
      if (tier === 'ARCHIVING') sawArchiving++;
      if (tier === 'LTS_DRAINING') { sawDraining++; afterSwap++; }
      if (tier === 'LTS') afterSwap++;
      const s = offsets[n % offsets.length];
      const e = Math.min(src.length - 1, s + 262_143);
      const g = await rangeGet(url, s, e);
      expect(g.status, `range ${s}-${e} during ${tier}`).toBe(206);
      expect(g.contentRange).toBe(`bytes ${s}-${e}/${src.length}`);
      expect(sha(g.buf), `bytes of range ${s}-${e} during ${tier}`).toBe(sha(src.subarray(s, e + 1)));
      n++;
      if (afterSwap >= 8) break;
      if (Date.now() > deadline) throw new Error('archive never swapped: ' + JSON.stringify(timeline.slice(-5)));
    }
    expect(sawArchiving, 'ranges were served while the copy was running').toBeGreaterThan(2);
    expect(sawDraining, 'ranges were served after the swap while the player still read the old copy').toBeGreaterThan(0);
    // swap done: the held stream still reads (no error), new requests are served from LTS, the STS copy is kept
    expect(holder.status).toBe(200);
    const bytesBeforeStop = holder.bytes;
    await sleep(2000);
    expect(holder.bytes, 'the player stream is still flowing').toBeGreaterThan(bytesBeforeStop);
    expect((await fileTier(M.C)).Tier).toBe('LTS_DRAINING');
    expect(exists(stsPath), 'STS copy kept while a stream reads it').toBe(true);
    expect(exists(ltsPath)).toBe(true);

    holder.stop();
    await playStop(M.C, ps);
    keeper.stop();
    await waitSummary(M.C, 'LTS');
    await waitFor('STS copy deleted after the stream ended', async () => !exists(stsPath), 60_000 * scale, 500);
    const j = (await jobsOf(M.C, { Kind: 'archive' }))[0];
    note('archive-during-play', { rangeRequests: n, duringCopy: sawArchiving, afterSwap, whileDraining: sawDraining, throttledDuringCopy: st.Throttled, jobSeconds: timeline.at(-1)?.s, jobState: j.State, timeline: timeline.filter((_, i) => i % 6 === 0).slice(0, 14) });
    expect(j.State).toBe('done');
    expect(sh(`sha256sum '${ltsPath}'`).slice(0, 64)).toBe(sha(src));
  } finally {
    holder?.stop();
    keeper.stop();
  }
  // the policy variant ("play during a policy archive cancels it") needs policy-origin jobs, which the API cannot create yet
});

test('seeking during a restore swap: every range is a 206 with the right bytes, the LTS copy outlives the reader', async () => {
  test.setTimeout(480_000 * scale);
  const src = hostFile(SRC.C);
  const url = streamUrl(M.C);
  const stsPath = '/media/ArchiveMovies/Arch Movie C (2022)/Arch Movie C (2022).mkv';
  const ltsPath = '/archives/ArchiveMovies/Arch Movie C (2022)/Arch Movie C (2022).mkv';
  expect((await fileTier(M.C)).Tier).toBe('LTS');

  const mark = await ltsMark();
  const base0 = (await status()).ActiveReaders;
  const holder = holdStream(url); // the player: a slow stream from LTS; its presence also throttles the mover to 1 MB/s
  try {
    await waitFor('player reader registered', async () => (await status()).ActiveReaders > base0, 30_000 * scale, 200);
    const ps = await playStart(M.C);
    const r = await restore(M.C);
    expect(r.Queued).toBe(1);
    const timeline: Array<{ s: number; tier: string; done?: number }> = [];
    const t0 = Date.now();
    let n = 0, duringCopy = 0, whileDraining = 0, afterSwap = 0, throttledSeen = false;
    const offsets = [0, 2_000_000, 8_888_888, 14_000_000, 20_500_000, 6_000_000, 11_111_111, 21_900_000, 500, 17_000_000];
    const deadline = Date.now() + 240_000 * scale;
    for (;;) {
      const f = await fileTier(M.C);
      const j = (await jobsOf(M.C, { Kind: 'restore' }))[0];
      timeline.push({ s: Math.round((Date.now() - t0) / 100) / 10, tier: f.Tier, done: j?.BytesDone });
      if (f.Tier === 'RESTORING') { duringCopy++; throttledSeen ||= (await status()).Throttled; }
      if (f.Tier === 'STS_DRAINING') { whileDraining++; afterSwap++; }
      if (f.Tier === 'STS') afterSwap++;
      const s = offsets[n % offsets.length];
      const e = Math.min(src.length - 1, s + 262_143);
      const g = await rangeGet(url, s, e);
      expect(g.status, `range ${s}-${e} during ${f.Tier}`).toBe(206);
      expect(g.contentRange).toBe(`bytes ${s}-${e}/${src.length}`);
      expect(sha(g.buf), `bytes of range ${s}-${e} during ${f.Tier}`).toBe(sha(src.subarray(s, e + 1)));
      n++;
      if (afterSwap >= 8) break;
      if (Date.now() > deadline) throw new Error('restore never swapped: ' + JSON.stringify(timeline.slice(-5)));
    }
    expect(duringCopy, 'ranges were served while the copy was running').toBeGreaterThan(2);
    expect(whileDraining, 'ranges were served after the swap').toBeGreaterThan(0);
    expect(throttledSeen, 'the mover reported itself throttled while the player streamed').toBe(true);
    expect(holder.status).toBe(200);
    const b0 = holder.bytes;
    await sleep(2000);
    expect(holder.bytes, 'the player stream (opened on the LTS copy) is still flowing after the swap').toBeGreaterThan(b0);
    expect((await fileTier(M.C)).Tier).toBe('STS_DRAINING');
    expect(exists(ltsPath), 'LTS copy kept while a stream reads it').toBe(true);
    expect(exists(stsPath)).toBe(true);
    // the STS copy is the same file
    expect(sh(`sha256sum '${stsPath}'`).slice(0, 64)).toBe(sha(src));

    holder.stop();
    await playStop(M.C, ps);
    await waitSummary(M.C, 'STS');
    const gone = await waitFor('LTS copy deleted after the stream ended', async () => !exists(ltsPath), 60_000 * scale, 500).then(() => true, () => false);
    const st = await status();
    const evs = await ltsSince(mark);
    note('restore-swap-seek', { rangeRequests: n, duringCopy, whileDraining, afterSwap, secondsToSwap: timeline.find((t) => t.tier === 'STS_DRAINING')?.s, ltsCopyDeletedAfterStop: gone, pendingLtsDeletes: st.PendingLtsDeletes, ltsAwake: st.LtsAwake, ltsEvents: counts(evs), timeline: timeline.filter((_, i) => i % 6 === 0).slice(0, 14) });
    expect(gone, `LTS copy still there after the player stopped; status ${JSON.stringify(st)}`).toBe(true);
  } finally {
    holder.stop();
  }
});

test('subtitles of an archived movie: the external .srt (moved with it) and the embedded track are served', async () => {
  test.setTimeout(240_000 * scale);
  const logBefore = serverLog().length;
  const item = await ok(`/Items/${M.A}?userId=${uid}&Fields=MediaSources`);
  const streams = item.MediaSources[0].MediaStreams as any[];
  const ext = streams.find((s) => s.Type === 'Subtitle' && s.IsExternal);
  const emb = streams.find((s) => s.Type === 'Subtitle' && !s.IsExternal);
  expect(ext, JSON.stringify(streams.map((s) => [s.Index, s.Type, s.IsExternal]))).toBeTruthy();
  expect(ext.Path).toContain('/archives/');
  expect(emb).toBeTruthy();

  const mark = await ltsMark();
  const e1 = await call(`/Videos/${M.A}/${M.A}/Subtitles/${ext.Index}/Stream.srt`);
  expect(e1.status).toBe(200);
  expect(e1.text).toContain('External subtitle one');
  const e2 = await call(`/Videos/${M.A}/${M.A}/Subtitles/${ext.Index}/0/Stream.vtt`);
  expect(e2.status).toBe(200);
  expect(e2.text.startsWith('WEBVTT')).toBe(true);
  expect(e2.text).toContain('External subtitle two');
  const extEvents = await ltsSince(mark);

  const mark2 = await ltsMark();
  const t0 = Date.now();
  const b1 = await call(`/Videos/${M.A}/${M.A}/Subtitles/${emb.Index}/Stream.srt`);
  const embMs = Date.now() - t0;
  note('subtitles', {
    externalStatus: [e1.status, e2.status], externalLtsOpens: opens(extEvents).map((e) => e.path.split('/').pop()),
    embeddedStatus: b1.status, embeddedMs: embMs, embeddedBody: b1.text.slice(0, 120),
  });
  expect(b1.status, `embedded extraction: ${b1.text.slice(0, 300)}`).toBe(200);
  expect(b1.text).toContain('Embedded subtitle one');
  const embEvents = await ltsSince(mark2);
  note('subtitles', { embeddedLtsOpens: opens(embEvents).map((e) => e.path.split('/').pop()) });
  expect(opens(extEvents, '.en.srt').length).toBeGreaterThanOrEqual(1);
  expect(opens(embEvents, 'Arch Movie A (2020).mkv').length).toBeGreaterThanOrEqual(1);
  // extractions hold their input by a timed lease (2 minutes in the product), not by the request: later scenarios therefore compare
  // against the reader count they start with, and the end of the suite asserts that the lease did expire
  note('subtitle-lease', { readersRightAfterRequests: (await status()).ActiveReaders });
  const log = serverLog().slice(logBefore);
  expect(log).not.toContain('Refusing to read an archived file');
});

test('no archive errors in the server log, nothing was refused, nothing is left half-moved', async () => {
  test.setTimeout(240_000 * scale); // waits up to 180 s for the subtitle extraction lease (120 s) to expire
  const log = serverLog();
  const bad = log.split('\n').filter((l) => /Refusing to read an archived file/.test(l) || (/\[ERR\]/.test(l) && /Jellyboost\.Archive/.test(l)));
  note('server-log', { suspiciousLines: bad.slice(0, 10) });
  expect(bad, bad.join('\n')).toHaveLength(0);
  await readersGone('end-of-suite', 180_000 * scale); // the subtitle extraction lease has expired by now; nothing else may hold a reader
  const st = await status();
  note('final-status', { fileStates: st.FileStates, jobStates: st.JobStates, activeReaders: st.ActiveReaders, pendingLtsDeletes: st.PendingLtsDeletes });
  expect(st.JobStates.failed).toBe(0);
  expect(st.FileStates.ARCHIVING + st.FileStates.RESTORING + st.FileStates.LTS_DRAINING + st.FileStates.STS_DRAINING).toBe(0);
  expect(sh('find /archives -name "*.jbpart" | wc -l').trim()).toBe('0');
});
