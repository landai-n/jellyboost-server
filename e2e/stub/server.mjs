// Stub of TMDB + Radarr + Sonarr for the Jellyboost Discover e2e tests. Static fixtures, in-memory state,
// every Radarr/Sonarr write is recorded. Control endpoints: GET /__recorded[?service=radarr|sonarr], POST /__reset.
import { createServer } from 'node:http';
import { readFileSync } from 'node:fs';

const TMDB_KEY = 'e2e-tmdb-key';
const ARR_KEY = 'e2e-arr-key';
const PORT = Number(process.env.PORT || 8080);

const movies = [
  { id: 603, title: 'Stub Movie Alpha', release_date: '2025-03-01', popularity: 90, vote_average: 7.9, overview: 'Alpha is a movie that only exists in the e2e stub.' },
  { id: 604, title: 'Stub Movie Beta', release_date: '2025-04-02', popularity: 80, vote_average: 6.5, overview: 'Beta is another stub movie.' },
  { id: 605, title: 'Stub Movie Delta', release_date: '2025-05-03', popularity: 70, vote_average: 7.1, overview: 'Delta is a third stub movie.' },
];
const shows = [
  { id: 1399, tvdb: 121361, name: 'Stub Show Gamma', first_air_date: '2024-06-01', popularity: 85, vote_average: 8.2, overview: 'Gamma is a series that only exists in the e2e stub.',
    seasons: [{ season_number: 0, name: 'Specials', episode_count: 2 }, { season_number: 1, name: 'Season 1', episode_count: 8, air_date: '2024-06-01' }, { season_number: 2, name: 'Season 2', episode_count: 8, air_date: '2025-06-01' }] },
  { id: 1400, tvdb: 121362, name: 'Stub Show Epsilon', first_air_date: '2024-07-01', popularity: 60, vote_average: 7.0, overview: 'Epsilon is another stub series.',
    seasons: [{ season_number: 1, name: 'Season 1', episode_count: 6, air_date: '2024-07-01' }] },
];
const providers = [{ provider_id: 8, provider_name: 'Netflix', logo_path: null }, { provider_id: 119, provider_name: 'Prime Video', logo_path: null }];
const genres = { movie: [{ id: 28, name: 'Action' }, { id: 18, name: 'Drama' }], tv: [{ id: 10759, name: 'Action & Adventure' }, { id: 18, name: 'Drama' }] };

const listMovie = (m) => ({ id: m.id, title: m.title, original_title: m.title, release_date: m.release_date, poster_path: null, backdrop_path: null, overview: m.overview, popularity: m.popularity, vote_average: m.vote_average });
const listShow = (s) => ({ id: s.id, name: s.name, original_name: s.name, first_air_date: s.first_air_date, poster_path: null, backdrop_path: null, overview: s.overview, popularity: s.popularity, vote_average: s.vote_average });
const page = (results) => ({ page: 1, total_pages: 1, total_results: results.length, results });
const flatrate = { results: { US: { flatrate: [providers[0]] }, FR: { flatrate: [providers[0]] } } };

let radarr, sonarr, recorded;
function reset() { radarr = { next: 1, items: [] }; sonarr = { next: 1, items: [] }; recorded = []; }
reset();

function tmdb(path, q) {
  let m;
  if ((m = path.match(/^\/discover\/(movie|tv)$/))) return page((m[1] === 'movie' ? movies.map(listMovie) : shows.map(listShow)));
  if ((m = path.match(/^\/genre\/(movie|tv)\/list$/))) return { genres: genres[m[1]] };
  if ((m = path.match(/^\/watch\/providers\/(movie|tv)$/))) return { results: providers };
  if (path === '/search/multi') {
    const t = (q.get('query') || '').toLowerCase();
    return page([...movies.map((x) => ({ ...listMovie(x), media_type: 'movie' })), ...shows.map((x) => ({ ...listShow(x), media_type: 'tv' }))]
      .filter((r) => (r.title || r.name).toLowerCase().includes(t)));
  }
  if ((m = path.match(/^\/(movie|tv)\/(\d+)\/recommendations$/))) return page(m[1] === 'movie' ? movies.map(listMovie) : shows.map(listShow));
  if ((m = path.match(/^\/movie\/(\d+)$/))) {
    const x = movies.find((v) => v.id === Number(m[1]));
    return x && { ...listMovie(x), runtime: 112, tagline: 'Only in the stub', genres: genres.movie, 'watch/providers': flatrate, external_ids: {} };
  }
  if ((m = path.match(/^\/tv\/(\d+)$/))) {
    const x = shows.find((v) => v.id === Number(m[1]));
    return x && { ...listShow(x), episode_run_time: [45], tagline: 'Only in the stub', genres: genres.tv, seasons: x.seasons, 'watch/providers': flatrate, external_ids: { tvdb_id: x.tvdb } };
  }
  return undefined;
}

const seasonsOf = (s) => s.seasons.filter((x) => x.season_number > 0).map((x) => ({ seasonNumber: x.season_number, monitored: false,
  statistics: { episodeFileCount: 0, episodeCount: x.episode_count, totalEpisodeCount: x.episode_count } }));

function arr(kind, st, method, path, q, body) {
  if (path === '/system/status') return { appName: kind === 'radarr' ? 'Radarr' : 'Sonarr', version: '0.0.0-e2e-stub' };
  if (path === '/qualityprofile') return [{ id: 1, name: 'HD-1080p' }, { id: 2, name: 'Any' }];
  if (path === '/rootfolder') return [{ id: 1, path: kind === 'radarr' ? '/movies' : '/tv', accessible: true }];
  if (path === '/queue') return { page: 1, pageSize: 1000, totalRecords: 0, records: [] };
  if (path === '/command') return method === 'GET' ? [] : { id: 1, name: body?.name, status: 'queued' };
  if (kind === 'radarr') {
    if (path === '/movie' && method === 'GET') { const id = q.get('tmdbId'); return st.items.filter((m) => !id || m.tmdbId === Number(id)); }
    if (path === '/movie/lookup/tmdb') { const x = movies.find((v) => v.id === Number(q.get('tmdbId'))); return x && { title: x.title, year: 2025, tmdbId: x.id, images: [], monitored: false, hasFile: false, isAvailable: true }; }
    if (path === '/movie' && method === 'POST') { const m = { ...body, id: st.next++, hasFile: false, isAvailable: true, added: new Date().toISOString() }; st.items.push(m); return m; }
    let m = path.match(/^\/movie\/(\d+)$/);
    if (m && method === 'PUT') { const i = st.items.findIndex((x) => x.id === Number(m[1])); if (i >= 0) st.items[i] = { ...st.items[i], ...body }; return body; }
  } else {
    if (path === '/series' && method === 'GET') { const id = q.get('tvdbId'); return st.items.filter((s) => !id || s.tvdbId === Number(id)); }
    if (path === '/series/lookup') { const id = Number((q.get('term') || '').replace('tvdb:', '')); const x = shows.find((v) => v.tvdb === id); return x ? [{ title: x.name, tvdbId: x.tvdb, tmdbId: x.id, images: [], seasons: seasonsOf(x) }] : []; }
    if (path === '/series' && method === 'POST') { const s = { ...body, id: st.next++, added: new Date().toISOString() }; st.items.push(s); return s; }
    let m = path.match(/^\/series\/(\d+)$/);
    if (m && method === 'PUT') { const i = st.items.findIndex((x) => x.id === Number(m[1])); if (i >= 0) st.items[i] = { ...st.items[i], ...body }; return body; }
  }
  return undefined;
}

createServer((req, res) => {
  const url = new URL(req.url, 'http://stub');
  const chunks = [];
  req.on('data', (c) => chunks.push(c));
  req.on('end', () => {
    let body; try { body = chunks.length ? JSON.parse(Buffer.concat(chunks).toString()) : undefined; } catch { body = undefined; }
    const send = (code, obj) => { res.writeHead(code, { 'content-type': 'application/json' }); res.end(JSON.stringify(obj ?? null)); };
    const p = url.pathname, q = url.searchParams;
    if (p === '/__reset' && req.method === 'POST') { reset(); return send(200, { ok: true }); }
    if (p === '/__recorded') { const s = q.get('service'); return send(200, recorded.filter((r) => !s || r.service === s)); }
    // inotify log of the LTS volume (written by the lts-watch sidecar): GET /__lts?from=N returns the lines from index N on
    if (p === '/__lts') {
      let lines = [];
      try { lines = readFileSync('/ltslog/lts.log', 'utf8').split('\n').filter(Boolean); } catch { /* sidecar not up yet */ }
      const from = Number(q.get('from') || 0) || 0;
      return send(200, { total: lines.length, lines: lines.slice(from) });
    }
    let m;
    if ((m = p.match(/^\/tmdb\/3(\/.*)$/))) {
      const bearer = (req.headers.authorization || '') === `Bearer ${TMDB_KEY}`;
      if (!bearer && q.get('api_key') !== TMDB_KEY) return send(401, { status_code: 7, status_message: 'Invalid API key: stub' });
      const out = tmdb(m[1], q);
      return out === undefined ? send(404, { status_code: 34, status_message: 'The resource you requested could not be found.' }) : send(200, out);
    }
    if ((m = p.match(/^\/(radarr|sonarr)\/api\/v3(\/.*)$/))) {
      const kind = m[1];
      if (req.headers['x-api-key'] !== ARR_KEY) return send(401, { message: 'Unauthorized' });
      if (req.method !== 'GET') recorded.push({ service: kind, method: req.method, path: m[2], body });
      const out = arr(kind, kind === 'radarr' ? radarr : sonarr, req.method, m[2], q, body);
      return out === undefined ? send(404, { message: 'NotFound' }) : send(200, out);
    }
    send(404, { message: 'stub: unknown ' + req.method + ' ' + p });
  });
}).listen(PORT, () => console.log('jb-e2e stub listening on ' + PORT));
