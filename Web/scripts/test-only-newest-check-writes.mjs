import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { createComponent, eventHub, hookStore, reactUrl, turn } from './component-hooks.mjs';
import { textsIn, withStubs } from './component-tree.mjs';
import { deferred, permissions } from './login-hook-drivers.mjs';
import { compileToUrl, make, moduleUrl } from './transpile-module.mjs';

/**
 * A check started again while an older one is still out (a push, a reconnect, a Recheck) leaves
 * two answers on their way. Only the newest may reach the screen: an older one that ends later,
 * by timing out, failing or answering with what was true before, must not undo it. Each member
 * is the shipped hook or component, and the test runs every order of the two endings.
 */

const ORDERS = [
  ['older', 'newer'],
  ['newer', 'older']
];

const server = { reads: [] };
globalThis.__newestCheckServer = server;
/** A request the test answers: its deferred joins `server.reads` in the order it was sent. */
const held = () => {
  const answer = deferred();
  server.reads.push(answer);
  return answer.promise;
};
globalThis.__newestCheckHeld = held;
globalThis.fetch = held;
const hub = eventHub();
globalThis.__newestCheckHub = hub;
const shared = {
  react: reactUrl,
  'react-i18next': moduleUrl('const t=key=>key; export const useTranslation=()=>({t});'),
  '@contexts/SignalRContext/useSignalR': moduleUrl(
    'export const useSignalR=()=>globalThis.__newestCheckHub;'
  ),
  '@hooks/useReconnectRefetch': moduleUrl('export const useReconnectRefetch=()=>{};')
};

const { useDirectoryPermissions } = await import(
  await compileToUrl('../src/hooks/useDirectoryPermissions.ts', {
    ...shared,
    '@services/api.service': moduleUrl(
      'export default { getFetchOptions: (options) => options ?? {} };'
    ),
    '@services/apiError': moduleUrl('export const assertOk = async () => {};'),
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);
const { useCacheScanBlocked } = await import(
  await compileToUrl('../src/hooks/useCacheScanBlocked.ts', {
    ...shared,
    '@services/api.service': moduleUrl(
      'export default { getCacheScanBlocked: () => globalThis.__newestCheckHeld() };'
    ),
    '@utils/error': moduleUrl("export const isAbortError=error=>error?.name==='AbortError';")
  })
);

const timedOut = () => Object.assign(new Error('aborted'), { name: 'AbortError' });

/** A shipped hook on its own component; `again` starts the newer check. */
const hookMember = (useHook, again, shown) => () => {
  const component = createComponent();
  const draw = () => component.render(() => useHook());
  draw();
  again(draw());
  return { shown: () => shown(draw()), unmount: component.unmount };
};

const DOWNLOADS_HEADER = 'src/components/features/downloads/DownloadsHeader.tsx';
/** The shipped Downloads header; its reconnect read is the newer check. */
const mountDownloadsHeader = () => {
  const { hooks, draw, unmount } = hookStore();
  let reconnect = null;
  const throttle = (run) => run();
  const Header = make(
    DOWNLOADS_HEADER,
    'DownloadsHeader',
    withStubs(DOWNLOADS_HEADER, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      useDownloads: () => ({ downloadTotals: { cacheHitBytes: 0, cacheMissBytes: 0 } }),
      useSignalR: () => hub,
      useSpeed: () => ({
        speedSnapshot: null,
        gameSpeeds: [],
        activeDownloadCount: 0,
        totalActiveClients: 0
      }),
      useActivityStatus: () => ({ isActive: () => false }),
      useTimeFilter: () => ({ timeRange: 'live' }),
      useRefreshRate: () => ({ getRefreshInterval: () => 1000 }),
      useRefreshThrottle: () => throttle,
      useReconnectRefetch: (_connected, read) => {
        reconnect = read;
      },
      buildTrafficKey: () => 'game',
      formatBytes: (bytes) => `bytes:${bytes}`,
      formatPercent: String,
      formatSpeedWithSeparatedUnit: () => ({ value: '0', unit: 'B/s' }),
      getErrorMessage: (error) => error.message,
      ApiService: { getSpeedHistory: held }
    })
  );
  const view = () => draw(() => Header({ activeTab: 'active', onTabChange: () => undefined }));
  view();
  reconnect();
  return {
    shown: () => textsIn(view()).filter((text) => text.startsWith('bytes:')),
    unmount
  };
};

const members = [
  {
    name: 'useDirectoryPermissions',
    mount: hookMember(
      useDirectoryPermissions,
      (permissionsNow) => void permissionsNow.reload(),
      ({ cacheWritable, timedOut: late, error }) => ({ cacheWritable, timedOut: late, error })
    ),
    newer: (read) => read.resolve(permissions(true)),
    newest: { cacheWritable: true, timedOut: false, error: null },
    endings: {
      'times out': (read) => read.reject(timedOut()),
      'answers what was true before': (read) => read.resolve(permissions(false))
    }
  },
  {
    name: 'useCacheScanBlocked',
    mount: hookMember(
      useCacheScanBlocked,
      () => hub.deliver('CacheScanBlockedChanged'),
      ({ available, blocked }) => ({ available, blocked })
    ),
    newer: (read) => read.resolve({ blocked: true, reason: 'a download is writing' }),
    newest: { available: false, blocked: true },
    endings: {
      fails: (read) => read.reject(new Error('offline')),
      'answers what was true before': (read) => read.resolve({ blocked: false, reason: null })
    }
  },
  {
    name: 'DownloadsHeader',
    mount: mountDownloadsHeader,
    newer: (read) => read.resolve({ totalBytes: 200 }),
    newest: ['bytes:200'],
    endings: {
      'answers what was true before': (read) => read.resolve({ totalBytes: 100 })
    }
  }
];

test('only the newest permission, scan gate and history check reaches the screen', async () => {
  const wrong = [];
  let runs = 0;
  for (const member of members)
    for (const [ending, endOlder] of Object.entries(member.endings))
      for (const order of ORDERS) {
        server.reads = [];
        const mounted = member.mount();
        try {
          assert.equal(server.reads.length, 2, `${member.name}: two checks are out`);
          const [older, newer] = server.reads;
          for (const step of order) {
            if (step === 'older') endOlder(older);
            else member.newer(newer);
            await turn();
            await turn();
          }
          runs += 1;
          const shown = mounted.shown();
          if (JSON.stringify(shown) !== JSON.stringify(member.newest))
            wrong.push(
              `${member.name} (older check ${ending}; ${order.join(' ends, then ')} ends): the screen reads ${JSON.stringify(shown)}, not the newest check's ${JSON.stringify(member.newest)}`
            );
        } finally {
          mounted.unmount();
        }
      }
  assert.equal(runs, 10);
  assert.deepEqual(wrong, [], 'an older check overwrote the newest one');
});
