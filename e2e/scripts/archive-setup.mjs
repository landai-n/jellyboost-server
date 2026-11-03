#!/usr/bin/env node
// Fork only (JB_FORK=1): prepares the built-in archive for the e2e. The archive itself is switched on by the compose
// environment (JELLYBOOST_LTS_ROOT=/archives, the volume watched by the lts-watch sidecar). The mover options are read at
// startup, so they are saved here and the container is restarted once: a 1 MB/s mover rate while a reader streams (so a
// restore of the 22 MB test file takes long enough to be played from and seeked in) and no STS free-space margin (the CI
// disk is small).
import { execFileSync } from 'node:child_process';
import { api, login, waitForServer, sleep, SCALE } from './lib.mjs';

const container = process.env.JB_CONTAINER || 'jb-e2e-server';
const token = await login();

const status = await api('/Jellyboost/Archive/Status', { token });
if (!status.Enabled && !status.enabled) throw new Error('archive is not enabled (JELLYBOOST_LTS_ROOT not set?): ' + JSON.stringify(status));

await api('/System/Configuration/jellyboost-archive', {
  method: 'POST', token,
  body: { Enabled: true, LtsRoot: '/archives', ThrottleWhileStreamingMBps: 1, StsFreeSpaceMarginGB: 0, LtsDeleteWindowStartHour: -1, LtsDeleteWindowEndHour: -1, PrewarmMB: 4 },
});
console.log('archive config saved; restarting the server so the mover options apply');
execFileSync('docker', ['restart', container], { stdio: 'inherit' });
await sleep(3000);
await waitForServer(180000 * SCALE);
const t2 = await login();
const again = await api('/Jellyboost/Archive/Status', { token: t2 });
console.log('archive up:', JSON.stringify({ enabled: again.Enabled ?? again.enabled, lts: (again.Lts ?? again.lts)?.Path }));
