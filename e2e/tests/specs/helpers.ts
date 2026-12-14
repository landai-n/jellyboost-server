import { readFileSync } from 'node:fs';
import { resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import type { Locator, Page } from '@playwright/test';

const here = dirname(fileURLToPath(import.meta.url));
export const creds: { baseUrl: string; username: string; password: string; viewer?: { username: string; password: string } } =
  JSON.parse(readFileSync(resolve(here, '../../.cache/creds.json'), 'utf8'));

export async function token(baseURL: string, who: { username: string; password: string } = creds): Promise<string> {
  const r = await fetch(`${baseURL}/Users/AuthenticateByName`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      Authorization: 'MediaBrowser Client="jb-e2e", Device="e2e", DeviceId="jb-e2e-api", Version="1.0"',
    },
    body: JSON.stringify({ Username: who.username, Pw: who.password }),
  });
  if (!r.ok) throw new Error(`auth failed ${r.status}`);
  return (await r.json()).AccessToken;
}

export async function items(baseURL: string, query: string): Promise<any> {
  const t = await token(baseURL);
  const r = await fetch(`${baseURL}/Items?Recursive=true&${query}`, {
    headers: { Authorization: `MediaBrowser Token="${t}"` },
  });
  return r.json();
}

export async function uiLogin(page: Page, who: { username: string; password: string } = creds) {
  await page.goto('/web/index.html');
  await page.locator('#txtManualName').waitFor({ timeout: 30_000 });
  await page.fill('#txtManualName', who.username);
  await page.fill('#txtManualPassword', who.password);
  await page.getByRole('button', { name: /sign in/i }).click();
  // the cursor stays where Sign in was, and whatever card the home page draws under it gets the hover preview, which
  // fetches the item (and prewarms it when it is archived): park it in the corner so only a test that hovers hovers
  await page.mouse.move(0, 0);
  await page.waitForURL(/#\/home/, { timeout: 30_000 });
}

/**
 * A library's tile in the home page's "My Media" row (the first home section by default). Not getByText(name): the navigation
 * drawer lists the libraries too, hidden until it is opened, and which of the two comes first in the DOM depends on which
 * loaded first.
 */
export function homeLibraryTile(page: Page, name: string): Locator {
  return page.locator('#indexPage .card[data-type="CollectionFolder"]:visible').filter({ has: page.getByText(name, { exact: true }) });
}
