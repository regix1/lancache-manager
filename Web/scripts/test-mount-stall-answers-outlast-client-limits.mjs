import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { mount, turns } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { heldTimers } from './removal-managers.mjs';
import { compileTree } from './transpile-module.mjs';

/**
 * While the log mount, the cache mount, or both mounts stall, the server waits its mount bound
 * once (running the cache and log checks side by side) and then answers: `/api/system/config` with
 * its config, each datasource whose log folder did not answer marked `logsNotAnswering`, and
 * `/api/system/permissions` with the stalled folders missing and Docker still answered. The page
 * must wait for those answers, so it loads with the datasource notice and keeps the Docker flag,
 * instead of giving up first and showing "timed out" or Docker unavailable. The bound is read from
 * the server's own source, so a shorter server bound counts as well as a longer page limit.
 */

const LOG_MOUNT = new URL(
  '../../Api/LancacheManager/Infrastructure/Utilities/LogMount.cs',
  import.meta.url
);
// The time the answer takes to reach the page once the server stops waiting.
const REPLY_MS = 500;

/** The server's log-mount bound in milliseconds, from `LogMount.AnswerLimit`. */
const serverBoundMs = () => {
  const text = readFileSync(LOG_MOUNT, 'utf8');
  const found = /AnswerLimit\s*=\s*TimeSpan\.From(Seconds|Milliseconds)\((\d+(?:\.\d+)?)\)/.exec(
    text
  );
  assert.ok(
    found,
    'LogMount.cs no longer declares AnswerLimit, so this check has no bound to read'
  );
  return Number(found[2]) * (found[1] === 'Seconds' ? 1000 : 1);
};

/**
 * One request the server answers only when the test says so. Aborting it rejects it the way the
 * browser does.
 */
const heldServer = () => {
  const requests = [];
  const fetch = (url, options) =>
    new Promise((resolve, reject) => {
      const request = { url, resolve, aborted: false };
      requests.push(request);
      options?.signal?.addEventListener('abort', () => {
        request.aborted = true;
        reject(new DOMException('The operation was aborted.', 'AbortError'));
      });
    });
  return { requests, fetch };
};

const CONFIG = 'src/contexts/ConfigContext.tsx';
const PERMISSIONS = 'src/hooks/useDirectoryPermissions.ts';
const DASHBOARD = 'src/contexts/DashboardDataContext/index.tsx';

const HUB = { isConnected: true, on: () => undefined, off: () => undefined };
const NO_EVENTS = [];
const batchModule = await import(
  await compileTree('../src/contexts/DashboardDataContext/applyBatchResponse.ts')
);

test('stalled log and cache mounts load the config with the datasource notice, keep Docker on the permissions check and fill the dashboard, not a page timeout', async () => {
  const answerAt = serverBoundMs() + REPLY_MS;
  const wrong = [];

  // GET /api/system/config: the server's config after its bound. A stalled log mount marks the
  // datasource; a stalled cache mount only slows the size read, which logs it and answers.
  for (const scenario of [
    { label: 'log mount stalled', logsNotAnswering: true },
    { label: 'cache mount stalled', logsNotAnswering: false }
  ]) {
    const timers = heldTimers();
    const server = heldServer();
    const { draw } = mount(CONFIG, 'ConfigProvider', {
      useTranslation: () => ({ t: (key) => key }),
      useSignalR: () => ({ isConnected: true, on: () => undefined, off: () => undefined }),
      ApiService: {
        getFetchOptions: (options) => options,
        handleResponse: async (response) => {
          if (!response.ok) throw new Error(response.body.stageKey);
          return response.body;
        }
      },
      getErrorMessage: (error) => error.message,
      setServerTimezone: () => undefined,
      API_BASE: '/api',
      window: { setTimeout: timers.setTimeout, clearTimeout: timers.clearTimeout },
      fetch: server.fetch
    });
    draw({ children: null });
    await turns(2);
    assert.equal(server.requests.length, 1, 'the page asked for its config once');
    timers.fireDueBy(answerAt);
    for (const request of server.requests.filter((entry) => !entry.aborted))
      request.resolve({
        ok: true,
        status: 200,
        body: {
          timeZone: 'UTC',
          dataSources: [{ name: 'default', logsNotAnswering: scenario.logsNotAnswering }]
        }
      });
    await turns(4);
    const shown = elementsIn(draw({ children: null }));
    const card = shown.find((element) => element.type?.name === 'StartupErrorCard');
    const loaded = shown.find((element) => element.props?.value?.config)?.props.value.config;
    if (card || loaded?.dataSources[0].logsNotAnswering !== scenario.logsNotAnswering)
      wrong.push(
        `${CONFIG} (${scenario.label}): the config load shows ${card ? `"${card.props.message}"` : 'no config'} where the server answers its config after ${answerAt} ms`
      );
  }

  // GET /api/system/permissions: the degraded answer after one bound, with only logs stalled and
  // with both cache and log mounts stalled side by side.
  for (const scenario of [
    {
      label: 'log mount stalled',
      cache: { readOnly: false, exists: true, writable: true, diskFull: false, path: '/cache' },
      logs: { readOnly: false, exists: false, writable: false, diskFull: false, path: '/logs' },
      expectCacheExist: true
    },
    {
      label: 'cache and log mounts both stalled',
      cache: { readOnly: false, exists: false, writable: false, diskFull: false, path: '/cache' },
      logs: { readOnly: false, exists: false, writable: false, diskFull: false, path: '/logs' },
      expectCacheExist: false
    }
  ]) {
    const timers = heldTimers();
    const server = heldServer();
    const { draw } = mount(PERMISSIONS, 'useDirectoryPermissions', {
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      ApiService: { getFetchOptions: (options) => options },
      assertOk: async () => undefined,
      i18n: { t: (key) => key },
      setTimeout: timers.setTimeout,
      clearTimeout: timers.clearTimeout,
      fetch: server.fetch
    });
    draw();
    await turns(2);
    assert.equal(server.requests.length, 1, 'the page asked for the permissions once');
    timers.fireDueBy(answerAt);
    for (const request of server.requests.filter((entry) => !entry.aborted))
      request.resolve({
        ok: true,
        json: async () => ({
          logs: scenario.logs,
          cache: scenario.cache,
          dockerSocket: { available: true }
        })
      });
    await turns(4);
    const shown = draw();
    if (
      !shown.dockerSocketAvailable ||
      shown.logsExist ||
      shown.cacheExist !== scenario.expectCacheExist ||
      shown.timedOut ||
      shown.error !== null
    )
      wrong.push(
        `${PERMISSIONS} (${scenario.label}): the permissions check shows Docker ${shown.dockerSocketAvailable ? 'available' : 'unavailable'}, cache ${shown.cacheExist ? 'present' : 'missing'}, logs ${shown.logsExist ? 'present' : 'missing'}, timedOut=${shown.timedOut} and error "${shown.error}" where the server answers Docker available after ${answerAt} ms`
      );
  }

  // GET /api/dashboard/batch: the server reads the cache folder before every other section, so with a
  // stalled cache mount the whole answer comes after its bound, with the cache section missing.
  {
    const timers = heldTimers();
    const server = heldServer();
    const client = { clientIp: '10.0.0.9' };
    const { draw, unmount } = mount(DASHBOARD, 'DashboardDataProvider', {
      ...batchModule,
      SIGNALR_REFRESH_EVENTS: [],
      useTimeFilter: () => ({
        getTimeRangeParams: () => ({ startTime: undefined, endTime: undefined }),
        timeRange: 'live',
        selectedEventIds: NO_EVENTS
      }),
      useRefreshRate: () => ({ getRefreshInterval: () => 1000 }),
      useRefreshThrottle: () => () => undefined,
      useSignalR: () => HUB,
      useAuth: () => ({ hasSession: true, authMode: 'authenticated', isLoading: false }),
      useConnectionLost: () => false,
      useReconnectRefetch: () => undefined,
      useRepairEnd: () => undefined,
      useTimezone: () => undefined,
      getEffectiveTimezone: () => 'UTC',
      i18n: { t: (key) => key },
      getErrorMessage: (error) => error.message,
      isAbortError: (error) => error?.name === 'AbortError',
      ApiError: class ApiError extends Error {},
      ApiService: {
        getDashboardBatch: (signal) => server.fetch('/api/dashboard/batch', { signal })
      },
      setTimeout: timers.setTimeout,
      clearTimeout: timers.clearTimeout
    });
    draw({ children: null });
    await turns(2);
    assert.equal(server.requests.length, 1, 'the page asked for its dashboard once');
    timers.fireDueBy(answerAt);
    for (const request of server.requests.filter((entry) => !entry.aborted))
      request.resolve({
        cache: null,
        clients: [client],
        services: [],
        dashboard: {},
        downloadTotals: {},
        filteredDownloadTotals: {},
        serviceOptions: [],
        clientOptions: [],
        recentDownloads: { groups: [], rows: [] },
        detection: null,
        sparklines: {},
        hourlyActivity: {},
        cacheSnapshot: {}
      });
    await turns(4);
    const shown = draw({ children: null }).props.value;
    if (shown.clientStats[0] !== client || shown.failedSectionKeys.includes('clients'))
      wrong.push(
        `${DASHBOARD} (cache mount stalled): the dashboard shows "${shown.error}" and no client where the server answers every other section after ${answerAt} ms`
      );
    unmount();
  }

  assert.deepEqual(
    wrong,
    [],
    `the page gives up before the server's mount bound (${serverBoundMs()} ms) answers:\n${wrong.join('\n')}`
  );
});
