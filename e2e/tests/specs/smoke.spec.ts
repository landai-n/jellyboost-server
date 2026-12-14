import { test, expect } from '@playwright/test';
import { mkdirSync, readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { homeLibraryTile, items, token, uiLogin } from './helpers';

const here = dirname(fileURLToPath(import.meta.url));

test.describe.configure({ mode: 'serial' });

test('API: public info reports expected version', async ({ baseURL }) => {
  const r = await fetch(`${baseURL}/System/Info/Public`);
  const info = await r.json();
  const expected = process.env.JB_EXPECT_VERSION || '12.4.0';
  expect(info.Version).toBe(expected);
  expect(info.StartupWizardCompleted).toBe(true);
});

test('API: item counts', async ({ baseURL }) => {
  const c = async (t: string) => (await items(baseURL!, `IncludeItemTypes=${t}&Limit=1`)).TotalRecordCount;
  expect(await c('Movie')).toBe(2);
  expect(await c('Series')).toBe(1);
  expect(await c('Season')).toBe(2);
  expect(await c('Episode')).toBe(4);
});

test('web UI is served at /web and login works, home loads', async ({ page }) => {
  await uiLogin(page);
  await expect(page.locator('.homePage, #indexPage')).toBeVisible();
  // the libraries are listed on the home page
  await expect(homeLibraryTile(page, 'Movies')).toBeVisible({ timeout: 30_000 });
  await expect(homeLibraryTile(page, 'Shows')).toBeVisible();
});

test('Movies library shows 2 items', async ({ page, baseURL }) => {
  await uiLogin(page);
  const tok = await token(baseURL!);
  const views = await (await fetch(`${baseURL}/UserViews`, { headers: { Authorization: `MediaBrowser Token="${tok}"` } })).json();
  const movies = views.Items.find((v: any) => v.Name === 'Movies');
  expect(movies, 'Movies view exists').toBeTruthy();
  await page.goto(`/web/index.html#/movies?topParentId=${movies.Id}&collectionType=movies`);
  const cards = page.locator('.card[data-type="Movie"]:visible');
  await expect(cards).toHaveCount(2, { timeout: 30_000 });
});

test('series detail shows 2 seasons, episode detail loads', async ({ page, baseURL }) => {
  await uiLogin(page);
  const series = (await items(baseURL!, 'IncludeItemTypes=Series')).Items[0];
  await page.goto(`/web/index.html#/details?id=${series.Id}`);
  await expect(page.locator('h1, .itemName').filter({ hasText: 'Test Show' }).first()).toBeVisible({ timeout: 30_000 });
  const seasons = page.locator('.card[data-type="Season"]:visible');
  await expect(seasons).toHaveCount(2, { timeout: 30_000 });

  const ep = (await items(baseURL!, `IncludeItemTypes=Episode&ParentId=${series.Id}&SortBy=SortName`)).Items[0];
  await page.goto(`/web/index.html#/details?id=${ep.Id}`);
  // the series page stays in the DOM, hidden, after navigating: only the visible title and Play button are the episode's
  await expect(page.locator('h1:visible, .itemName:visible').filter({ hasText: /Test Show|S01E01|Episode 1/ }).first()).toBeVisible({ timeout: 30_000 });
  await expect(page.locator('.btnPlay:visible').first()).toBeVisible();
});

test('playback starts (currentTime > 1)', async ({ page, baseURL }) => {
  await uiLogin(page);
  const movie = (await items(baseURL!, 'IncludeItemTypes=Movie&SortBy=SortName')).Items[0];
  await page.goto(`/web/index.html#/details?id=${movie.Id}`);
  await page.locator('.btnPlay:visible').first().click();
  const video = page.locator('video');
  await video.waitFor({ state: 'attached', timeout: 30_000 });
  await expect
    .poll(() => video.evaluate((v: HTMLVideoElement) => v.currentTime), { timeout: 45_000, intervals: [500] })
    .toBeGreaterThan(1);
});

// ---- Jellyboost fork checks (JB_FORK=1 only; stock images do not have these) ----
const fork = process.env.JB_FORK === '1';

test('fork: /Branding/Splashscreen serves the bundled Jellyboost splash', async ({ baseURL }) => {
  test.skip(!fork, 'JB_FORK != 1');
  // Anonymous callers get 404 unless Branding.SplashscreenEnabled is on (upstream default: off); admins always
  // get the image, so authenticate to test the fork's file hook independently of that setting.
  const r = await fetch(`${baseURL}/Branding/Splashscreen`, { headers: { Authorization: `MediaBrowser Token="${await token(baseURL!)}"` } });
  expect(r.status).toBe(200);
  expect(r.headers.get('content-type')).toContain('image/png');
  const got = Buffer.from(await r.arrayBuffer());
  const want = readFileSync(resolve(here, '../../../jellyboost/res/jellyboost-splash.png'));
  expect(got.equals(want), `splash bytes differ (got ${got.length}, want ${want.length})`).toBe(true);
});

test('fork: Jellyboost theme is the default after login', async ({ page }) => {
  test.skip(!fork, 'JB_FORK != 1');
  await uiLogin(page);
  await expect
    .poll(() => page.evaluate(() => document.documentElement.dataset.theme), { timeout: 15_000 })
    .toBe('jellyboost');
});

test('screenshots: home page and series detail page', async ({ page, baseURL }) => {
  const dir = resolve(here, '../../artifacts/screenshots');
  mkdirSync(dir, { recursive: true });
  await uiLogin(page);
  await expect(homeLibraryTile(page, 'Movies')).toBeVisible({ timeout: 30_000 });
  await page.waitForLoadState('networkidle').catch(() => {});
  await page.screenshot({ path: resolve(dir, 'home.png'), fullPage: true });

  const series = (await items(baseURL!, 'IncludeItemTypes=Series')).Items[0];
  await page.goto(`/web/index.html#/details?id=${series.Id}`);
  await expect(page.locator('.card[data-type="Season"]:visible')).toHaveCount(2, { timeout: 30_000 });
  await page.waitForLoadState('networkidle').catch(() => {});
  await page.screenshot({ path: resolve(dir, 'series-detail.png'), fullPage: true });
});
