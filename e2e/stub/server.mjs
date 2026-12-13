// Stub of TMDB and jellyboost-grab for the Jellyboost Discover e2e tests. Static fixtures, in-memory state, every
// jellyboost-grab write is recorded. Control endpoints: GET /__recorded[?service=grab], POST /__reset.
// The jellyboost-grab answers are built from its contract examples (jellyboost/grab-contract, mounted at /contract), so they
// have the shape the pinned jellyboost-grab answers with; only the values come from this stub's state.
import { createServer } from 'node:http';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';

const TMDB_KEY = 'e2e-tmdb-key';
const GRAB_TOKEN = 'e2e-grab-token';
const PORT = Number(process.env.PORT || 8080);
const CONTRACT = process.env.GRAB_CONTRACT_DIR || '/contract';
const example = (name) => JSON.parse(readFileSync(join(CONTRACT, `${name}.json`), 'utf8')).response.body;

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

let grab, recorded;
function reset() { grab = { next: 1, titles: [] }; recorded = []; }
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

// ---- jellyboost-grab ----------------------------------------------------------------------------------------------
// A title as grab keeps it: episodes (series) with their wanted flag; nothing is ever on disk or downloading.
const today = () => new Date().toISOString().slice(0, 10);
const titleTemplate = example('grab-title-create'); // POST /titles: the full title
const summaryTemplate = example('grab-titles')[0]; // GET /titles: one summary
const healthTemplate = example('grab-health');
const searchTemplate = example('grab-title-search');

function episodeCounts(t) {
  if (t.kind === 'movie') return { total: 1, aired: t.available ? 1 : 0, onDisk: 0, wanted: t.wanted ? 1 : 0 };
  return { total: t.episodes.length, aired: t.episodes.filter((e) => e.airDate <= today()).length, onDisk: 0, wanted: t.episodes.filter((e) => e.wanted).length };
}
function seasonsOf(t) {
  const by = new Map();
  for (const e of t.episodes) {
    const s = by.get(e.season) ?? { season: e.season, wanted: false, episodes: 0, aired: 0, onDisk: 0 };
    s.wanted ||= e.wanted;
    s.episodes++;
    if (e.airDate <= today()) s.aired++;
    by.set(e.season, s);
  }
  return [...by.values()].sort((a, b) => a.season - b.season);
}
const common = (t) => ({
  id: t.id, kind: t.kind, tmdbId: t.tmdbId, imdbId: null, name: t.name, year: t.year, originalLanguage: 'english', status: null,
  releaseDate: null, available: t.available, wanted: t.wanted || t.episodes.some((e) => e.wanted), source: 'request', addedAt: t.addedAt,
  requestedBy: t.requestedBy, hasFile: false, tier: null, tierLabel: null, searching: t.searching, downloading: false, upgradeRequested: 0,
  effectiveTier: null,
});
const fullTitle = (t) => ({ ...titleTemplate, ...common(t), episodes: t.episodes.map((e) => ({ ...e, file: null })), seasons: seasonsOf(t), downloads: [], schedule: [] });
const summary = (t) => ({ ...summaryTemplate, ...common(t), episodes: episodeCounts(t) });

function requestTitle(body) {
  const kind = body?.kind;
  const tmdbId = Number(body?.tmdbId);
  const known = kind === 'movie' ? movies.find((m) => m.id === tmdbId) : kind === 'series' ? shows.find((x) => x.id === tmdbId) : undefined;
  if (!known) return [404, { error: 'unknown title' }];
  let t = grab.titles.find((x) => x.kind === kind && x.tmdbId === tmdbId);
  if (!t) {
    const date = kind === 'movie' ? known.release_date : known.first_air_date;
    t = { id: grab.next++, kind, tmdbId, name: known.title ?? known.name, year: Number(date.slice(0, 4)), available: true, addedAt: new Date().toISOString(), requestedBy: null, wanted: false, searching: false, episodes: [] };
    if (kind === 'series') {
      let id = t.id * 1000;
      for (const s of known.seasons.filter((x) => x.season_number > 0)) {
        for (let e = 1; e <= s.episode_count; e++) t.episodes.push({ id: ++id, season: s.season_number, episode: e, name: `E${e}`, airDate: s.air_date, wanted: false });
      }
    }
    grab.titles.push(t);
  }
  const seasons = Array.isArray(body.seasons) ? body.seasons.map(Number) : null;
  if (kind === 'movie') t.wanted = true;
  for (const e of t.episodes) if (!seasons || seasons.includes(e.season)) e.wanted = true;
  t.searching = true;
  t.requestedBy = body.requestedBy ?? t.requestedBy;
  return [200, fullTitle(t)];
}

function grabRoute(method, path, q, body) {
  let m;
  if (method === 'GET' && path === '/health') return [200, { ...healthTemplate, titles: grab.titles.length, files: 0, downloadsActive: 0 }];
  if (method === 'GET' && path === '/titles') {
    const list = grab.titles.filter((t) => (!q.get('kind') || t.kind === q.get('kind')) && (!q.get('tmdb') || t.tmdbId === Number(q.get('tmdb'))));
    return [200, list.map(summary).filter((t) => !q.get('wanted') || t.wanted === (q.get('wanted') === '1'))];
  }
  if (method === 'POST' && path === '/titles') return requestTitle(body);
  if ((m = path.match(/^\/titles\/(\d+)$/)) && method === 'GET') {
    const t = grab.titles.find((x) => x.id === Number(m[1]));
    return t ? [200, fullTitle(t)] : [404, { error: 'not found' }];
  }
  if ((m = path.match(/^\/titles\/(\d+)\/search$/)) && method === 'POST') {
    const t = grab.titles.find((x) => x.id === Number(m[1]));
    if (!t) return [404, { error: 'not found' }];
    t.searching = true;
    return [200, { ...searchTemplate, id: recorded.length + 1, titleId: t.id, season: body?.season ?? null, episode: body?.episode ?? null, at: new Date().toISOString(), candidates: [] }];
  }
  if (method === 'GET' && path === '/downloads') return [200, []];
  return [404, { error: `no such call: ${method} ${path}` }];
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
    if ((m = p.match(/^\/grab(\/.*)$/))) {
      // as jellyboost-grab: every call but /health needs the bearer token
      if (m[1] !== '/health' && req.headers.authorization !== `Bearer ${GRAB_TOKEN}`) return send(401, example('grab-error-unauthorized'));
      if (req.method !== 'GET') recorded.push({ service: 'grab', method: req.method, path: m[1], body });
      const [code, out] = grabRoute(req.method, m[1], q, body);
      return send(code, out);
    }
    send(404, { message: 'stub: unknown ' + req.method + ' ' + p });
  });
}).listen(PORT, () => console.log('jb-e2e stub listening on ' + PORT));
