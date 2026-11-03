import { readFileSync, writeFileSync, mkdirSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

export const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '..');
export const CREDS = resolve(ROOT, '.cache/creds.json');
export const BASE = process.env.JB_URL || `http://localhost:${process.env.JB_PORT || 8096}`;
const AUTH = 'MediaBrowser Client="jb-e2e", Device="e2e", DeviceId="jb-e2e-device", Version="1.0"';

export const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

export async function api(path, { method = 'GET', body, token, raw } = {}) {
  const headers = { 'X-Emby-Authorization': token ? `${AUTH}, Token="${token}"` : AUTH };
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  let res;
  for (let i = 0; ; i++) {
    try {
      res = await fetch(BASE + path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
    } catch (e) {
      // transient socket resets (stale keep-alive connection, server busy under emulation): retry
      if (i >= 30) throw e;
      await sleep(2000);
      continue;
    }
    // the server answers 503 + an HTML "starting up" page while still initialising
    const starting = res.status === 503 || (res.headers.get('content-type') || '').includes('text/html');
    if (!starting || i >= 90) break;
    await sleep(2000);
  }
  if (raw) return res;
  if (!res.ok) throw new Error(`${method} ${path} -> ${res.status} ${(await res.text().catch(() => '')).slice(0, 300)}`);
  const text = await res.text();
  return text ? JSON.parse(text) : null;
}

// JB_TIMEOUT_SCALE (default 1) stretches every wait; use e.g. 4 when running amd64 images under emulation.
export const SCALE = Number(process.env.JB_TIMEOUT_SCALE || 1) || 1;

export async function waitForServer(timeoutMs = 180000 * SCALE) {
  const end = Date.now() + timeoutMs;
  while (Date.now() < end) {
    try {
      const r = await fetch(BASE + '/System/Info/Public');
      if (r.ok && (r.headers.get('content-type') || '').includes('json')) { const j = await r.json(); if (j && j.Version) return j; }
    } catch {}
    await sleep(2000);
  }
  throw new Error('server did not become ready');
}

export function loadCreds() { return JSON.parse(readFileSync(CREDS, 'utf8')); }
export function saveCreds(c) { mkdirSync(dirname(CREDS), { recursive: true }); writeFileSync(CREDS, JSON.stringify(c, null, 2), { mode: 0o600 }); }

export async function login() {
  const c = loadCreds();
  const r = await api('/Users/AuthenticateByName', { method: 'POST', body: { Username: c.username, Pw: c.password } });
  return r.AccessToken;
}
