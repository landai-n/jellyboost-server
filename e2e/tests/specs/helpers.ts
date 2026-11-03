import { readFileSync } from 'node:fs';
import { resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import type { Page } from '@playwright/test';

const here = dirname(fileURLToPath(import.meta.url));
export const creds: { baseUrl: string; username: string; password: string } =
  JSON.parse(readFileSync(resolve(here, '../../.cache/creds.json'), 'utf8'));

export async function token(baseURL: string): Promise<string> {
  const r = await fetch(`${baseURL}/Users/AuthenticateByName`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      'X-Emby-Authorization': 'MediaBrowser Client="jb-e2e", Device="e2e", DeviceId="jb-e2e-api", Version="1.0"',
    },
    body: JSON.stringify({ Username: creds.username, Pw: creds.password }),
  });
  if (!r.ok) throw new Error(`auth failed ${r.status}`);
  return (await r.json()).AccessToken;
}

export async function items(baseURL: string, query: string): Promise<any> {
  const t = await token(baseURL);
  const r = await fetch(`${baseURL}/Items?Recursive=true&${query}`, {
    headers: { 'X-Emby-Token': t },
  });
  return r.json();
}

export async function uiLogin(page: Page) {
  await page.goto('/web/index.html');
  await page.locator('#txtManualName').waitFor({ timeout: 30_000 });
  await page.fill('#txtManualName', creds.username);
  await page.fill('#txtManualPassword', creds.password);
  await page.getByRole('button', { name: /sign in/i }).click();
  await page.waitForURL(/#\/home/, { timeout: 30_000 });
}
