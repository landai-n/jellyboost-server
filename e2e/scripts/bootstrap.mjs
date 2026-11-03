#!/usr/bin/env node
// Drives the Jellyfin startup wizard over HTTP, adds libraries and waits for the scan.
import { randomBytes } from 'node:crypto';
import { api, waitForServer, saveCreds, sleep, BASE, SCALE } from './lib.mjs';

const info = await waitForServer();
console.log(`server up: ${info.ServerName} ${info.Version} at ${BASE}`);
if (info.StartupWizardCompleted) throw new Error('startup wizard already completed; expected a fresh instance');

const username = 'e2eadmin';
const password = randomBytes(18).toString('base64url');

await api('/Startup/Configuration', { method: 'POST', body: { ServerName: 'jb-e2e', UICulture: 'en-US', MetadataCountryCode: 'US', PreferredMetadataLanguage: 'en' } });
await api('/Startup/User'); // initialises the default user before it is renamed
await api('/Startup/User', { method: 'POST', body: { Name: username, Password: password } });
await api('/Startup/RemoteAccess', { method: 'POST', body: { EnableRemoteAccess: true, EnableAutomaticPortMapping: false } });
await api('/Startup/Complete', { method: 'POST' });
saveCreds({ baseUrl: BASE, username, password });
console.log('wizard completed, admin created');

const auth = await api('/Users/AuthenticateByName', { method: 'POST', body: { Username: username, Pw: password } });
const token = auth.AccessToken;

const opts = (path) => ({
  EnableRealtimeMonitor: false,
  EnableInternetProviders: false,
  AutomaticRefreshIntervalDays: 0,
  SaveLocalMetadata: false,
  MetadataSavers: [],
  PathInfos: [{ Path: path }],
});
for (const [name, type, path] of [['Movies', 'movies', '/media/Movies'], ['Shows', 'tvshows', '/media/Shows']]) {
  await api(`/Library/VirtualFolders?name=${name}&collectionType=${type}&refreshLibrary=false`, { method: 'POST', token, body: { LibraryOptions: opts(path) } });
  console.log(`added library ${name}`);
}
await api('/Library/Refresh', { method: 'POST', token });

const count = async (type) => (await api(`/Items?Recursive=true&IncludeItemTypes=${type}&Limit=1`, { token })).TotalRecordCount;
const want = { Movie: 2, Series: 1, Season: 2, Episode: 4 };
const end = Date.now() + 240000 * SCALE;
for (;;) {
  const got = {};
  for (const t of Object.keys(want)) got[t] = await count(t);
  if (Object.keys(want).every((t) => got[t] === want[t])) { await sleep(5000); const again = await count('Season'); if (again !== want.Season) continue; console.log('library scanned', got); break; }
  if (Date.now() > end) throw new Error('scan timeout: ' + JSON.stringify(got));
  await sleep(2000);
}
