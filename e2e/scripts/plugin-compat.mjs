#!/usr/bin/env node
// Installs InfuseSync (Firecore repo) + Open Subtitles (default catalog), restarts the container, asserts Active.
import { execFileSync } from 'node:child_process';
import { api, login, waitForServer, sleep, SCALE } from './lib.mjs';

const WANT = ['InfuseSync', 'Open Subtitles'];
const container = process.env.JB_CONTAINER || 'jb-e2e-server';
const token = await login();

// InfuseSync is not in the stock Jellyfin catalog; it ships from Firecore's own repository.
const EXTRA_REPOS = [{ Name: 'Firecore (InfuseSync)', Url: 'https://files.firecore.com/jellyfin/manifest.json', Enabled: true }];
const repos = await api('/Repositories', { token });
for (const r of EXTRA_REPOS) if (!repos.some((x) => x.Url === r.Url)) repos.push(r);
await api('/Repositories', { method: 'POST', token, body: repos });

const end = Date.now() + 120000 * SCALE;
let pkgs = [];
while (Date.now() < end) {
  pkgs = await api('/Packages', { token });
  if (WANT.every((n) => pkgs.some((p) => p.name === n))) break;
  await sleep(3000);
}
for (const name of WANT) {
  const p = pkgs.find((x) => x.name === name);
  if (!p) throw new Error(`plugin ${name} not in catalog`);
  const q = `/Packages/Installed/${encodeURIComponent(name)}?assemblyGuid=${p.guid}`;
  await api(q, { method: 'POST', token });
  console.log(`install requested: ${name}`);
}
// wait for installs to finish
for (let i = 0; i < 60 * SCALE; i++) {
  const pending = await api('/Packages/Installing', { token }).catch(() => []);
  if (!pending || pending.length === 0) break;
  await sleep(2000);
}

console.log(`restarting ${container}`);
execFileSync('docker', ['restart', container], { stdio: 'inherit' });
await sleep(3000);
await waitForServer();
const token2 = await login();

const deadline = Date.now() + 120000 * SCALE;
let plugins;
let missing;
do {
  plugins = await api('/Plugins', { token: token2 });
  missing = WANT.filter((n) => !plugins.some((p) => p.Name === n && p.Status === 'Active'));
  if (!missing.length) break;
  await sleep(3000);
} while (Date.now() < deadline);
console.log(plugins.map((p) => `${p.Name} ${p.Version} ${p.Status}`).join('\n'));
if (missing.length) { console.error('NOT ACTIVE: ' + missing.join(', ')); process.exit(1); }
console.log('plugin-compat OK');
