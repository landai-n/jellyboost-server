#!/usr/bin/env node
// Fork only (JB_FORK=1): points Jellyboost Discover at the TMDB/Radarr/Sonarr stub and creates a non-admin user.
import { randomBytes } from 'node:crypto';
import { api, login, loadCreds, saveCreds, sleep } from './lib.mjs';

const token = await login();
const stub = 'http://stub:8080'; // as seen from the server container

const config = {
  TmdbBaseUrl: `${stub}/tmdb/3`,
  TmdbToken: 'e2e-tmdb-key',
  MetadataLanguage: 'en',
  RadarrUrl: `${stub}/radarr`,
  RadarrApiKey: 'e2e-arr-key',
  RadarrQualityProfileId: 1,
  RadarrRootFolder: '/movies',
  SonarrUrl: `${stub}/sonarr`,
  SonarrApiKey: 'e2e-arr-key',
  SonarrQualityProfileId: 1,
  SonarrRootFolder: '/tv',
  RequestUsers: [],
  Region: 'US',
  MinVoteCount: 0,
  ShowOnHome: true,
  HomePosition: -1,
  RecommendationsOnHome: true,
  RecommendationsInDiscover: true,
  Services: [
    { ProviderId: 8, Name: 'Netflix', Enabled: true },
    { ProviderId: 119, Name: 'Prime Video', Enabled: true },
  ],
  Rows: [
    { Kind: 'new', ProviderId: 8, MediaType: 'all', Enabled: true },
    { Kind: 'popular', ProviderId: 8, MediaType: 'all', Enabled: true },
    { Kind: 'new', ProviderId: 119, MediaType: 'movie', Enabled: true },
  ],
};
await api('/System/Configuration/jellyboost-discover', { method: 'POST', token, body: config });
console.log('discover configured against the stub');

// the config watcher / effective config must pick the new values up
const end = Date.now() + 30000;
for (;;) {
  const eff = await api('/Jellyboost/Discover/Config/Effective', { token });
  if (eff.services?.length === 2) break;
  if (Date.now() > end) throw new Error('Discover config not applied: ' + JSON.stringify(eff).slice(0, 300));
  await sleep(1000);
}

const creds = loadCreds();
const viewer = { username: 'e2eviewer', password: randomBytes(18).toString('base64url') };
await api('/Users/New', { method: 'POST', token, body: { Name: viewer.username, Password: viewer.password } });
saveCreds({ ...creds, viewer });
console.log('non-admin user created');
