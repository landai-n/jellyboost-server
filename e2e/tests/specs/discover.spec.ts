import { test, expect } from '@playwright/test';
import { creds, token, uiLogin } from './helpers';

// Jellyboost Discover (fork only). The server is pointed at the TMDB/Radarr/Sonarr stub (e2e/stub, container "stub")
// by scripts/discover-setup.mjs; the stub records every Radarr/Sonarr write and is read back on the host port.
const fork = process.env.JB_FORK === '1';
const stubUrl = `http://localhost:${process.env.JB_STUB_PORT || 8097}`;
const D = '/Jellyboost/Discover';

test.describe.configure({ mode: 'serial' });
test.skip(!fork, 'JB_FORK != 1');

let adminTok = '';
let viewerTok = '';

async function call(baseURL: string, path: string, opts: { tok?: string | null; method?: string; body?: unknown } = {}) {
  const tok = opts.tok === undefined ? adminTok : opts.tok;
  const r = await fetch(`${baseURL}${path}`, {
    method: opts.method ?? 'GET',
    headers: { ...(tok ? { 'X-Emby-Token': tok } : {}), ...(opts.body !== undefined ? { 'Content-Type': 'application/json' } : {}) },
    body: opts.body === undefined ? undefined : JSON.stringify(opts.body),
  });
  const text = await r.text();
  let json: any = null;
  try { json = text ? JSON.parse(text) : null; } catch { /* not json */ }
  return { status: r.status, json, text };
}

async function recorded(service: 'radarr' | 'sonarr'): Promise<any[]> {
  return (await fetch(`${stubUrl}/__recorded?service=${service}`)).json();
}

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
  for (const [method, path, body] of [
    ['GET', `${D}/Config/Effective`, undefined],
    ['POST', `${D}/Test/tmdb`, { apiKey: 'e2e-tmdb-key' }],
    ['POST', `${D}/Arr/radarr/Options`, { url: 'http://stub:8080/radarr', apiKey: 'e2e-arr-key' }],
  ] as const) {
    expect((await call(baseURL!, path, { tok: viewerTok, method, body })).status, `viewer ${method} ${path}`).toBe(403);
    expect((await call(baseURL!, path, { tok: null, method, body })).status, `anonymous ${method} ${path}`).toBe(401);
  }
  const eff = await call(baseURL!, `${D}/Config/Effective`);
  expect(eff.status).toBe(200);
  expect(eff.json.services.map((s: any) => s.ProviderId ?? s.providerId)).toEqual([8, 119]);
  expect(eff.json.rows.length).toBe(3);
  expect(eff.json.defaultRows.length).toBeGreaterThan(3);
});

test('API: Test and Arr/Options talk to the stub with the values given', async ({ baseURL }) => {
  const tmdb = await call(baseURL!, `${D}/Test/tmdb`, { method: 'POST', body: { apiKey: 'e2e-tmdb-key' } });
  expect(tmdb.status).toBe(200);
  expect(tmdb.json.message).toContain('TMDB');
  expect((await call(baseURL!, `${D}/Test/tmdb`, { method: 'POST', body: { apiKey: 'wrong' } })).status).toBeGreaterThanOrEqual(400);

  for (const [svc, name] of [['radarr', 'Radarr'], ['sonarr', 'Sonarr']]) {
    const body = { url: `http://stub:8080/${svc}`, apiKey: 'e2e-arr-key' };
    const t = await call(baseURL!, `${D}/Test/${svc}`, { method: 'POST', body });
    expect(t.status).toBe(200);
    expect(t.json.message).toContain(`Connected to ${name}`);
    const o = await call(baseURL!, `${D}/Arr/${svc}/Options`, { method: 'POST', body });
    expect(o.status).toBe(200);
    expect(o.json.profiles.map((p: any) => p.name)).toEqual(['HD-1080p', 'Any']);
    expect(o.json.rootFolders).toEqual([svc === 'radarr' ? '/movies' : '/tv']);
    const bad = await call(baseURL!, `${D}/Test/${svc}`, { method: 'POST', body: { ...body, apiKey: 'wrong' } });
    expect(bad.status).toBeGreaterThanOrEqual(400);
  }
  expect((await call(baseURL!, `${D}/Test/bogus`, { method: 'POST', body: { url: 'http://x', apiKey: 'y' } })).status).toBe(404);
});

test('API: Request validates its body', async ({ baseURL }) => {
  for (const body of [{ mediaType: 'book', tmdbId: 1 }, { mediaType: 'movie', tmdbId: 0 }, { mediaType: 'tv', tmdbId: 1399, seasons: [0] }]) {
    expect((await call(baseURL!, `${D}/Request`, { method: 'POST', body })).status, JSON.stringify(body)).toBe(400);
  }
  expect((await call(baseURL!, `${D}/Request`, { method: 'POST', body: { mediaType: 'movie', tmdbId: 603 }, tok: null })).status).toBe(401);
});

test('API: requesting a movie reaches Radarr and shows in Live and Rows', async ({ baseURL }) => {
  const r = await call(baseURL!, `${D}/Request`, { method: 'POST', body: { mediaType: 'movie', tmdbId: 603 }, tok: viewerTok });
  expect(r.status).toBe(200);
  expect(r.json.message).toBe('ok');

  const posts = (await recorded('radarr')).filter((x) => x.method === 'POST' && x.path === '/movie');
  expect(posts).toHaveLength(1);
  expect(posts[0].body).toMatchObject({ tmdbId: 603, qualityProfileId: 1, rootFolderPath: '/movies', monitored: true });
  expect(posts[0].body.addOptions.searchForMovie).toBe(true);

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

test('API: requesting seasons of a series reaches Sonarr with only those seasons monitored', async ({ baseURL }) => {
  const r = await call(baseURL!, `${D}/Request`, { method: 'POST', body: { mediaType: 'tv', tmdbId: 1399, seasons: [1] } });
  expect(r.status).toBe(200);
  const posts = (await recorded('sonarr')).filter((x) => x.method === 'POST' && x.path === '/series');
  expect(posts).toHaveLength(1);
  expect(posts[0].body).toMatchObject({ tvdbId: 121361, qualityProfileId: 1, rootFolderPath: '/tv', monitored: true });
  expect(posts[0].body.seasons.map((s: any) => [s.seasonNumber, s.monitored])).toEqual([[1, true], [2, false]]);

  const live = await call(baseURL!, `${D}/Live`);
  expect(live.json.statuses.requested).toEqual(expect.arrayContaining(['movie:603', 'tv:1399']));
  expect(live.json.requests.find((i: any) => i.tmdbId === 1399).request.seasons).toEqual([1]);
});

test('API: Search again re-runs the search on a wanted title, and refuses one that is not wanted', async ({ baseURL }) => {
  const ok = await call(baseURL!, `${D}/Search`, { method: 'POST', body: { mediaType: 'movie', tmdbId: 603 } });
  expect(ok.status).toBe(200);
  const cmds = (await recorded('radarr')).filter((x) => x.path === '/command' && x.body?.name === 'MoviesSearch');
  expect(cmds.length).toBeGreaterThan(0);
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
    expect((await recorded('radarr')).some((x) => x.body?.tmdbId === 605)).toBe(false);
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

test('UI: the home page has a Discover tab that shows the stub titles', async ({ page }) => {
  await uiLogin(page);
  const tab = page.locator('.emby-tab-button').filter({ hasText: /^\s*(Discover|Découvrir)\s*$/ });
  await expect(tab).toBeVisible({ timeout: 30_000 });
  await tab.click();
  await expect(page.locator('.jellyboost-discover')).toBeVisible({ timeout: 30_000 });
  await expect(page.locator('.jellyboost-discover-card [aria-label="Stub Movie Beta"]').first()).toBeVisible({ timeout: 30_000 });
});

test('UI: the home page shows the streaming service tiles', async ({ page }) => {
  await uiLogin(page);
  await expect(page.locator('.jellyboost-service-tile a[aria-label="Netflix"]')).toBeVisible({ timeout: 30_000 });
});

test('UI: #/discover lists titles, a title opens its dialog, Request marks it requested', async ({ page }) => {
  await uiLogin(page);
  await page.goto('/web/index.html#/discover');
  await expect(page.locator('.jellyboost-discover')).toBeVisible({ timeout: 30_000 });
  const beta = page.locator('.jellyboost-discover-card [aria-label="Stub Movie Beta"]').first();
  await expect(beta).toBeVisible({ timeout: 30_000 });
  await page.getByRole('button', { name: 'Series', exact: true }).click();
  await expect(page.locator('.jellyboost-discover-card [aria-label="Stub Show Gamma"]').first()).toBeVisible({ timeout: 30_000 });
  await page.getByRole('button', { name: 'Movies', exact: true }).click();
  await beta.click();

  const dialog = page.getByRole('dialog');
  await expect(dialog.getByRole('heading', { name: 'Stub Movie Beta' })).toBeVisible({ timeout: 30_000 });
  await expect(dialog.getByText('Beta is another stub movie.')).toBeVisible();
  await dialog.getByRole('button', { name: 'Request', exact: true }).click();
  await expect(dialog.getByText('Request sent')).toBeVisible({ timeout: 30_000 });
  await expect(dialog.locator('.dscv-chip.requested', { hasText: 'Requested' })).toBeVisible();

  const posts = (await recorded('radarr')).filter((x) => x.method === 'POST' && x.path === '/movie');
  expect(posts.map((p) => p.body.tmdbId)).toContain(604);

  await dialog.getByRole('button', { name: 'Close' }).click();
  await expect(dialog).toBeHidden();
  await expect(page.locator('.jellyboost-discover-card:has([aria-label="Stub Movie Beta"]) .dscv-status[title="Requested"]').first()).toBeVisible({ timeout: 30_000 });
});

test('UI: dashboard Discover page loads and Save round-trips', async ({ page, baseURL }) => {
  const before = (await call(baseURL!, '/System/Configuration/jellyboost-discover')).json;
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
    expect(after.RadarrUrl).toBe(before.RadarrUrl);
    expect(after.SonarrApiKey).toBe(before.SonarrApiKey);
    expect(after.Rows.map((r: any) => [r.Kind, r.ProviderId, r.MediaType])).toEqual(before.Rows.map((r: any) => [r.Kind, r.ProviderId, r.MediaType]));
    expect(after.Services.map((s: any) => s.Name)).toEqual(['Netflix', 'Prime Video']);
  } finally {
    await call(baseURL!, '/System/Configuration/jellyboost-discover', { method: 'POST', body: before });
  }
});

test('UI: a non-admin user cannot use the Discover dashboard page but can open #/discover', async ({ page }) => {
  await uiLogin(page, creds.viewer!);
  await page.goto('/web/index.html#/discover');
  await expect(page.locator('.jellyboost-discover-card [aria-label="Stub Movie Alpha"]').first()).toBeVisible({ timeout: 30_000 });
  await page.goto('/web/index.html#/dashboard/jellyboost/discover');
  await expect(page.getByLabel('New releases: released within (days)')).toHaveCount(0, { timeout: 10_000 });
});
