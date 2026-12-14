import { test, expect, type Page } from '@playwright/test';
import { creds, token, uiLogin } from './helpers';

// Jellyboost Discover (fork only). The server is pointed at the TMDB and jellyboost-grab stub (e2e/stub, container "stub")
// by scripts/discover-setup.mjs; the stub records every jellyboost-grab write and is read back on the host port.
const fork = process.env.JB_FORK === '1';
const stubUrl = `http://localhost:${process.env.JB_STUB_PORT || 8097}`;
const stubFromServer = process.env.JB_STUB_FROM_SERVER || 'http://stub:8080';
const D = '/Jellyboost/Discover';

test.describe.configure({ mode: 'serial' });
test.skip(!fork, 'JB_FORK != 1');

let adminTok = '';
let viewerTok = '';

async function call(baseURL: string, path: string, opts: { tok?: string | null; method?: string; body?: unknown } = {}) {
  const tok = opts.tok === undefined ? adminTok : opts.tok;
  const r = await fetch(`${baseURL}${path}`, {
    method: opts.method ?? 'GET',
    headers: { ...(tok ? { Authorization: `MediaBrowser Token="${tok}"` } : {}), ...(opts.body !== undefined ? { 'Content-Type': 'application/json' } : {}) },
    body: opts.body === undefined ? undefined : JSON.stringify(opts.body),
  });
  const text = await r.text();
  let json: any = null;
  try { json = text ? JSON.parse(text) : null; } catch { /* not json */ }
  return { status: r.status, json, text };
}

/** The jellyboost-grab writes the stub received (requests, searches), oldest first. */
async function grabWrites(): Promise<any[]> {
  return (await fetch(`${stubUrl}/__recorded?service=grab`)).json();
}
const titleRequests = async () => (await grabWrites()).filter((x) => x.method === 'POST' && x.path === '/titles');

const titles = (items: any[]) => items.map((i) => i.title);

test.beforeAll(async ({ baseURL }) => {
  adminTok = await token(baseURL!);
  expect(creds.viewer, 'discover-setup.mjs must have created the non-admin user').toBeTruthy();
  viewerTok = await token(baseURL!, creds.viewer!);
  await fetch(`${stubUrl}/__reset`, { method: 'POST' });
});

// ---- API ----------------------------------------------------------------------------------------------------

test('API: Rows returns the configured services and rows, for any signed-in user', async ({ baseURL }) => {
  for (const tok of [adminTok, viewerTok]) {
    const r = await call(baseURL!, `${D}/Rows`, { tok });
    expect(r.status).toBe(200);
    expect(r.json.rows.map((x: any) => x.id)).toEqual(['new-8-all', 'popular-8-all', 'new-119-movie']);
    expect(r.json.rows[0]).toMatchObject({ kind: 'new', providerId: 8, providerName: 'Netflix', mediaType: 'all' });
    expect(r.json.services.map((s: any) => s.name)).toEqual(['Netflix', 'Prime Video']);
    expect(r.json.home.show).toBe(true);
    expect(r.json.canRequest).toBe(true);
    expect(r.json.region).toBe('US');
  }
});

test('API: Rows requires authentication', async ({ baseURL }) => {
  expect((await call(baseURL!, `${D}/Rows`, { tok: null })).status).toBe(401);
  expect((await call(baseURL!, `${D}/Live`, { tok: null })).status).toBe(401);
});

test('API: Rows/{id} returns the stub titles, narrowed by type', async ({ baseURL }) => {
  const all = await call(baseURL!, `${D}/Rows/new-8-all`);
  expect(all.status).toBe(200);
  expect(titles(all.json.items)).toEqual(expect.arrayContaining(['Stub Movie Alpha', 'Stub Movie Beta', 'Stub Show Gamma', 'Stub Show Epsilon']));
  const alpha = all.json.items.find((i: any) => i.tmdbId === 603);
  expect(alpha).toMatchObject({ mediaType: 'movie', year: 2025, status: 'missing' });
  expect(all.json.items.find((i: any) => i.tmdbId === 1399)).toMatchObject({ mediaType: 'tv', year: 2024 });

  const tv = await call(baseURL!, `${D}/Rows/new-8-all?type=tv`);
  expect(tv.json.items.length).toBeGreaterThan(0);
  expect(tv.json.items.every((i: any) => i.mediaType === 'tv')).toBe(true);

  const prime = await call(baseURL!, `${D}/Rows/new-119-movie`);
  expect(prime.json.items.every((i: any) => i.mediaType === 'movie')).toBe(true);
  expect((await call(baseURL!, `${D}/Rows/new-119-movie?type=tv`)).json.items).toEqual([]);

  expect((await call(baseURL!, `${D}/Rows/no-such-row`)).status).toBe(404);
});

test('API: Genres and Catalog', async ({ baseURL }) => {
  const g = await call(baseURL!, `${D}/Genres/movie`);
  expect(g.status).toBe(200);
  expect(g.json.map((x: any) => x.name)).toEqual(['Action', 'Drama']);
  expect((await call(baseURL!, `${D}/Genres/nope`)).status).toBe(404);

  const c = await call(baseURL!, `${D}/Catalog/8?type=movie&sort=popular`);
  expect(c.status).toBe(200);
  expect(titles(c.json.items)).toContain('Stub Movie Alpha');
  expect((await call(baseURL!, `${D}/Catalog/8?type=movie&sort=bogus`)).status).toBe(404);
  expect((await call(baseURL!, `${D}/Catalog/424242?type=movie`)).status).toBe(404);
});

test('API: Details for a movie and a series', async ({ baseURL }) => {
  const m = await call(baseURL!, `${D}/Details/movie/603`);
  expect(m.status).toBe(200);
  expect(m.json.item).toMatchObject({ tmdbId: 603, title: 'Stub Movie Alpha', status: 'missing' });
  expect(m.json.runtime).toBe(112);
  expect(m.json.genres).toEqual(['Action', 'Drama']);
  expect(m.json.providers).toEqual(['Netflix']);

  const t = await call(baseURL!, `${D}/Details/tv/1399`);
  expect(t.status).toBe(200);
  expect(t.json.seasons.map((s: any) => [s.seasonNumber, s.episodeCount, s.status])).toEqual([[1, 8, 'missing'], [2, 8, 'missing']]);

  expect((await call(baseURL!, `${D}/Details/movie/999999`)).status).toBe(404);
  expect((await call(baseURL!, `${D}/Details/book/603`)).status).toBe(400);
});

test('API: Recommendations answers (no watch history, no titles)', async ({ baseURL }) => {
  const r = await call(baseURL!, `${D}/Recommendations?type=all&owned=false`, { tok: viewerTok });
  expect(r.status).toBe(200);
  expect(Array.isArray(r.json.items)).toBe(true);
  expect((await call(baseURL!, `${D}/Recommendations?type=bogus`)).status).toBe(400);
});

test('API: admin endpoints require an administrator', async ({ baseURL }) => {
  // Discover's own (the config page's), then the other Jellyboost admin routes: jellyboost-grab's dashboard calls, the
  // services list, the archive, prune, languages and trailers status pages, and the Jellyboost named settings. Each is
  // refused before it runs.
  const grabBody = { url: `${stubFromServer}/grab`, apiKey: 'e2e-grab-token' };
  for (const [method, path, body] of [
    ['GET', `${D}/Config/Effective`, undefined],
    ['POST', `${D}/Test/tmdb`, { apiKey: 'e2e-tmdb-key' }],
    ['POST', `${D}/Test/grab`, grabBody],
    ['GET', '/Jellyboost/Grab/downloads', undefined],
    ['GET', '/Jellyboost/Grab/settings', undefined],
    ['POST', '/Jellyboost/Grab/titles/1/search', {}],
    ['GET', '/Jellyboost/Services', undefined],
    ['GET', '/Jellyboost/Archive/Status', undefined],
    ['GET', '/Jellyboost/Prune/Log', undefined],
    ['GET', '/Jellyboost/Languages/Status', undefined],
    ['GET', '/Jellyboost/Trailers/Status', undefined],
    // upstream answers any signed-in user on its own named settings; the Jellyboost ones hold the grab and TMDB tokens
    ['GET', '/System/Configuration/jellyboost-grab', undefined],
    ['GET', '/System/Configuration/jellyboost-discover', undefined],
    ['GET', '/System/Configuration/jellyboost-archive', undefined],
    ['GET', '/System/Configuration/jellyboost-prune', undefined],
    ['GET', '/System/Configuration/jellyboost-trailers', undefined],
    ['GET', '/System/Configuration/JELLYBOOST-GRAB', undefined],
  ] as const) {
    expect((await call(baseURL!, path, { tok: viewerTok, method, body })).status, `viewer ${method} ${path}`).toBe(403);
    expect((await call(baseURL!, path, { tok: null, method, body })).status, `anonymous ${method} ${path}`).toBe(401);
  }
  expect(await grabWrites(), 'nothing refused reached jellyboost-grab').toEqual([]);
  // an upstream key still answers a non-administrator, as on a stock server
  expect((await call(baseURL!, '/System/Configuration/network', { tok: viewerTok })).status).toBe(200);
  expect((await call(baseURL!, '/System/Configuration/jellyboost-grab')).json.Token).toBe('e2e-grab-token');
  const eff = await call(baseURL!, `${D}/Config/Effective`);
  expect(eff.status).toBe(200);
  expect(eff.json.services.map((s: any) => s.ProviderId ?? s.providerId)).toEqual([8, 119]);
  expect(eff.json.rows.length).toBe(3);
  expect(eff.json.defaultRows.length).toBeGreaterThan(3);
});

test('API: Test talks to TMDB and jellyboost-grab with the values given; Radarr and Sonarr are gone', async ({ baseURL }) => {
  const tmdb = await call(baseURL!, `${D}/Test/tmdb`, { method: 'POST', body: { apiKey: 'e2e-tmdb-key' } });
  expect(tmdb.status).toBe(200);
  expect(tmdb.json.message).toContain('TMDB');
  expect((await call(baseURL!, `${D}/Test/tmdb`, { method: 'POST', body: { apiKey: 'wrong' } })).status).toBeGreaterThanOrEqual(400);

  const body = { url: `${stubFromServer}/grab`, apiKey: 'e2e-grab-token' };
  const g = await call(baseURL!, `${D}/Test/grab`, { method: 'POST', body });
  expect(g.status, g.text).toBe(200);
  expect(g.json.message).toMatch(/^Connected to jellyboost-grab \(\d+ titles\)$/);
  // /health needs no token: the wrong one is caught by the call that does
  expect((await call(baseURL!, `${D}/Test/grab`, { method: 'POST', body: { ...body, apiKey: 'wrong' } })).status).toBeGreaterThanOrEqual(400);
  expect((await call(baseURL!, `${D}/Test/grab`, { method: 'POST', body: { ...body, url: 'not a url' } })).status).toBeGreaterThanOrEqual(400);

  for (const gone of ['radarr', 'sonarr', 'bogus']) {
    expect((await call(baseURL!, `${D}/Test/${gone}`, { method: 'POST', body: { url: 'http://x', apiKey: 'y' } })).status, gone).toBe(404);
  }
  expect((await call(baseURL!, `${D}/Arr/radarr/Options`, { method: 'POST', body: { url: 'http://x', apiKey: 'y' } })).status).toBe(404);
});

test('API: Request validates its body', async ({ baseURL }) => {
  for (const body of [{ mediaType: 'book', tmdbId: 1 }, { mediaType: 'movie', tmdbId: 0 }, { mediaType: 'tv', tmdbId: 1399, seasons: [0] }]) {
    expect((await call(baseURL!, `${D}/Request`, { method: 'POST', body })).status, JSON.stringify(body)).toBe(400);
  }
  expect((await call(baseURL!, `${D}/Request`, { method: 'POST', body: { mediaType: 'movie', tmdbId: 603 }, tok: null })).status).toBe(401);
  expect(await titleRequests()).toEqual([]);
});

test('API: requesting a movie reaches jellyboost-grab and shows in Live and Rows', async ({ baseURL }) => {
  const r = await call(baseURL!, `${D}/Request`, { method: 'POST', body: { mediaType: 'movie', tmdbId: 603 }, tok: viewerTok });
  expect(r.status, r.text).toBe(200);
  expect(r.json.message).toBe('ok');

  const posts = await titleRequests();
  expect(posts).toHaveLength(1);
  expect(posts[0].body).toEqual({ kind: 'movie', tmdbId: 603, requestedBy: creds.viewer!.username });

  const live = await call(baseURL!, `${D}/Live`);
  expect(live.status).toBe(200);
  expect(live.json.statuses.requested).toContain('movie:603');
  const req = live.json.requests.find((i: any) => i.tmdbId === 603);
  expect(req).toMatchObject({ title: 'Stub Movie Alpha', status: 'requested' });
  expect(req.request).toMatchObject({ state: 'searching', requestedBy: creds.viewer!.username });

  const row = await call(baseURL!, `${D}/Rows/new-8-all`);
  expect(row.json.items.find((i: any) => i.tmdbId === 603).status).toBe('requested');
  expect((await call(baseURL!, `${D}/Details/movie/603`)).json.item.status).toBe('requested');
});

test('API: requesting seasons of a series reaches jellyboost-grab with only those seasons wanted', async ({ baseURL }) => {
  const r = await call(baseURL!, `${D}/Request`, { method: 'POST', body: { mediaType: 'tv', tmdbId: 1399, seasons: [1] } });
  expect(r.status, r.text).toBe(200);
  const posts = (await titleRequests()).filter((x) => x.body.kind === 'series');
  expect(posts).toHaveLength(1);
  expect(posts[0].body).toMatchObject({ kind: 'series', tmdbId: 1399, seasons: [1] });

  const live = await call(baseURL!, `${D}/Live`);
  expect(live.json.statuses.requested).toEqual(expect.arrayContaining(['movie:603', 'tv:1399']));
  expect(live.json.requests.find((i: any) => i.tmdbId === 1399).request.seasons).toEqual([1]);
});

test('API: Search again re-runs the search on a wanted title, and refuses one that is not wanted', async ({ baseURL }) => {
  const ok = await call(baseURL!, `${D}/Search`, { method: 'POST', body: { mediaType: 'movie', tmdbId: 603 } });
  expect(ok.status, ok.text).toBe(200);
  const searches = (await grabWrites()).filter((x) => x.method === 'POST' && /^\/titles\/\d+\/search$/.test(x.path));
  expect(searches).toHaveLength(1);
  expect(searches[0].body).toEqual({ download: true });
  const no = await call(baseURL!, `${D}/Search`, { method: 'POST', body: { mediaType: 'movie', tmdbId: 605 } });
  expect(no.status).toBe(409);
});

test('API: RequestUsers restricts who may request', async ({ baseURL }) => {
  const cfg = (await call(baseURL!, '/System/Configuration/jellyboost-discover')).json;
  const adminId = (await call(baseURL!, '/Users/Me')).json.Id;
  try {
    expect((await call(baseURL!, '/System/Configuration/jellyboost-discover', { method: 'POST', body: { ...cfg, RequestUsers: [adminId] } })).status).toBe(204);
    await expect.poll(async () => (await call(baseURL!, `${D}/Rows`, { tok: viewerTok })).json.canRequest).toBe(false);
    const denied = await call(baseURL!, `${D}/Request`, { method: 'POST', body: { mediaType: 'movie', tmdbId: 605 }, tok: viewerTok });
    expect(denied.status).toBe(403);
    expect((await titleRequests()).some((x) => x.body?.tmdbId === 605)).toBe(false);
  } finally {
    await call(baseURL!, '/System/Configuration/jellyboost-discover', { method: 'POST', body: cfg });
  }
  await expect.poll(async () => (await call(baseURL!, `${D}/Rows`, { tok: viewerTok })).json.canRequest).toBe(true);
});

test('WebSocket: JellyboostDiscoverLiveStart pushes JellyboostDiscoverLive', async ({ baseURL }) => {
  const url = baseURL!.replace(/^http/, 'ws') + `/websocket?api_key=${viewerTok}&deviceId=jb-e2e-ws`;
  const msg: any = await new Promise((resolve, reject) => {
    const ws = new WebSocket(url);
    const timer = setTimeout(() => { ws.close(); reject(new Error('no JellyboostDiscoverLive message within 30s')); }, 30_000);
    ws.onopen = () => ws.send(JSON.stringify({ MessageType: 'JellyboostDiscoverLiveStart', Data: '0,1000' }));
    ws.onerror = () => { clearTimeout(timer); reject(new Error('websocket error')); };
    ws.onmessage = (e) => {
      const m = JSON.parse(String(e.data));
      if (m.MessageType === 'JellyboostDiscoverLive') {
        clearTimeout(timer);
        ws.send(JSON.stringify({ MessageType: 'JellyboostDiscoverLiveStop' }));
        ws.close();
        resolve(m);
      }
    };
  });
  expect(msg.Data.statuses.requested).toContain('movie:603');
  expect(Array.isArray(msg.Data.downloads)).toBe(true);
  expect(msg.Data.requests.map((i: any) => i.tmdbId)).toEqual(expect.arrayContaining([603, 1399]));
});

// ---- UI -----------------------------------------------------------------------------------------------------
// A Discover title is a card whose button is labelled "<title>, <what the card says>" (year and kind, or the request state).
const card = (page: Page, title: string) => page.getByRole('button', { name: new RegExp(`^${title}, `) }).first();

test('UI: Discover is its own destination in the navigation; the old Discover home tab leads there', async ({ page }) => {
  await uiLogin(page);
  await page.getByRole('navigation').getByRole('link', { name: 'Discover', exact: true }).click();
  await expect(page).toHaveURL(/#\/discover/);
  await expect(page.getByRole('heading', { name: 'Discover', level: 1 })).toBeVisible({ timeout: 30_000 });
  await expect(card(page, 'Stub Movie Beta')).toBeVisible({ timeout: 30_000 });

  // Discover was the home page's third tab: links to it open the destination instead
  await page.goto('/web/index.html#/home?tab=2');
  await expect(page).toHaveURL(/#\/discover/, { timeout: 30_000 });
  await expect(card(page, 'Stub Movie Beta')).toBeVisible({ timeout: 30_000 });
});

test('UI: the home page shows the streaming service tiles', async ({ page }) => {
  await uiLogin(page);
  await expect(page.locator('.jellyboost-service-tile a[aria-label="Netflix"]')).toBeVisible({ timeout: 30_000 });
});

test('UI: #/discover lists titles, a title opens its dialog, Request marks it requested', async ({ page }) => {
  await uiLogin(page);
  await page.goto('/web/index.html#/discover');
  await expect(card(page, 'Stub Movie Beta')).toBeVisible({ timeout: 30_000 });
  await page.getByRole('button', { name: 'Series', exact: true }).click();
  await expect(card(page, 'Stub Show Gamma')).toBeVisible({ timeout: 30_000 });
  await expect(card(page, 'Stub Movie Beta')).toHaveCount(0);
  await page.getByRole('button', { name: 'Movies', exact: true }).click();
  await card(page, 'Stub Movie Beta').click();

  const dialog = page.getByRole('dialog');
  await expect(dialog.getByRole('heading', { name: 'Stub Movie Beta' })).toBeVisible({ timeout: 30_000 });
  await expect(dialog.getByText('Beta is another stub movie.')).toBeVisible();
  await dialog.getByRole('button', { name: 'Request', exact: true }).click();
  await expect(dialog.getByText('Request sent')).toBeVisible({ timeout: 30_000 });
  await expect(dialog.locator('.jbd-state')).toContainText('Requested');
  await expect(dialog.getByRole('button', { name: 'Request', exact: true })).toHaveCount(0);

  const posts = await titleRequests();
  expect(posts.map((p) => p.body)).toContainEqual({ kind: 'movie', tmdbId: 604, requestedBy: creds.username });

  await dialog.getByRole('button', { name: 'Close' }).click();
  await expect(dialog).toBeHidden();
  await expect(card(page, 'Stub Movie Beta')).toHaveAttribute('aria-label', 'Stub Movie Beta, Searching', { timeout: 30_000 });
});

test('UI: dashboard Discover page loads and Save round-trips', async ({ page, baseURL }) => {
  const before = (await call(baseURL!, '/System/Configuration/jellyboost-discover')).json;
  const grabBefore = (await call(baseURL!, '/System/Configuration/jellyboost-grab')).json;
  try {
    await uiLogin(page);
    await page.goto('/web/index.html#/dashboard/jellyboost/discover');
    await expect(page.getByRole('heading', { name: 'Discover', level: 1 })).toBeVisible({ timeout: 30_000 });
    const days = page.getByLabel('New releases: released within (days)');
    await expect(days).toHaveValue(String(before.NewReleaseDays));
    await days.fill('45');
    await page.getByRole('button', { name: 'Save', exact: true }).click();
    await expect(page.getByText('Settings saved')).toBeVisible({ timeout: 30_000 });

    const after = (await call(baseURL!, '/System/Configuration/jellyboost-discover')).json;
    expect(after.NewReleaseDays).toBe(45);
    // settings the page has no field for, and the rest of the form, survive the save
    expect(after.TmdbBaseUrl).toBe(before.TmdbBaseUrl);
    expect(after.TmdbToken).toBe(before.TmdbToken);
    expect(after.MetadataLanguage).toBe(before.MetadataLanguage);
    expect(after.Region).toBe(before.Region);
    expect(after.RequestUsers).toEqual(before.RequestUsers);
    expect(after.Rows.map((r: any) => [r.Kind, r.ProviderId, r.MediaType])).toEqual(before.Rows.map((r: any) => [r.Kind, r.ProviderId, r.MediaType]));
    expect(after.Services.map((s: any) => s.Name)).toEqual(['Netflix', 'Prime Video']);
    // the jellyboost-grab connection is its own settings: the Discover page leaves it alone
    expect((await call(baseURL!, '/System/Configuration/jellyboost-grab')).json).toEqual(grabBefore);
  } finally {
    await call(baseURL!, '/System/Configuration/jellyboost-discover', { method: 'POST', body: before });
  }
});

test('UI: a non-admin user cannot use the Discover dashboard page but can open #/discover', async ({ page }) => {
  await uiLogin(page, creds.viewer!);
  await page.goto('/web/index.html#/discover');
  await expect(card(page, 'Stub Movie Alpha')).toBeVisible({ timeout: 30_000 });
  await page.goto('/web/index.html#/dashboard/jellyboost/discover');
  await expect(page.getByLabel('New releases: released within (days)')).toHaveCount(0, { timeout: 10_000 });
});
