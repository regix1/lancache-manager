import assert from 'node:assert/strict';
import React from 'react';
import { eventHub, hookStore, turn } from './component-hooks.mjs';
import { inert, withStubs } from './component-tree.mjs';
import { compileTree, make } from './transpile-module.mjs';

/**
 * The shipped dashboard data provider on a hook store that runs its effects, with its timers a list
 * the settle runs. Moved unchanged from `test-dashboard-clear-end-shows-outdated-scan.mjs`.
 */

const DASHBOARD_STATE = 'src/contexts/DashboardDataContext/index.tsx';

const appModule = async (path) => import(await compileTree(`../${path}`));
const batchModule = await appModule('src/contexts/DashboardDataContext/applyBatchResponse.ts');
const detectionModule = await appModule('src/utils/gameDetection.ts');
const signalRTypes = await appModule('src/contexts/SignalRContext/types.ts');
const speedConstants = await appModule('src/contexts/SpeedContext/constants.ts');

/** How long the provider lets one batch request run. */
const REQUEST_LIMIT_MS = 15_000;

/** The ranges the person can have on screen: live, and the last day chosen from the range picker. */
export const RANGES = {
  live: { startTime: undefined, endTime: undefined },
  '24h': { startTime: 1_763_500_000, endTime: 1_763_586_400 }
};

/** A detection section with no stored scan. */
export const NO_DETECTION = {
  hasCachedResults: false,
  games: [],
  services: [],
  games_on_disk_bytes: 0,
  games_on_disk_count: 0,
  identified_cache_bytes: 0,
  identified_service_bytes: 0
};

/**
 * A dashboard batch with every section answered from what the server holds: `scanStale` is its
 * outdated mark, `clients` the clients its downloads list, `clientOptions` and `recentDownloads` the
 * client filter and the newest downloads, `detection` its game detection.
 */
const batchFor = ({
  scanStale,
  clients = [],
  clientOptions = [],
  recentDownloads = { groups: [], rows: [] },
  detection = NO_DETECTION
}) => ({
  cache: { totalCacheSize: 8192, usedCacheSize: 4096, hasCacheScan: true, scanStale },
  clients,
  services: [],
  dashboard: {},
  downloadTotals: {},
  filteredDownloadTotals: {},
  serviceOptions: [],
  clientOptions,
  recentDownloads,
  detection,
  sparklines: {},
  hourlyActivity: {},
  cacheSnapshot: {}
});

/**
 * The shipped provider in `range`. `server` is what the next batch answers with. A batch sent while
 * `server.refused` is true fails, one sent while `server.held` is a promise answers once that
 * resolves, and `authMode` is the kind of viewer. `reconnect` runs the read after a reconnect; the returned
 * `cacheInfo` reads what the provider hands `useStats`, which both cards read, `filterFetching` is
 * its signal for an unanswered filter change, and `frames` holds every value the provider handed its
 * children, one per draw. An aborted batch fails at once. `signOut` ends the session at the next
 * draw, and `reachTimeLimit` ends each request that is still out by its time limit. The live refresh throttle runs its callback on the next timer pass, as the
 * refresh-rate interval would.
 */
export const mountDashboard = (range, server, authMode = 'authenticated') => {
  const signalR = eventHub();
  const timers = [];
  const auth = { hasSession: true, authMode, isLoading: false };
  const setTimeout = (run, delay) => {
    const timer = { run, delay, done: false };
    timers.push(timer);
    return timer;
  };
  const clearTimeout = (timer) => {
    if (timer) timer.done = true;
  };
  let batches = 0;
  let reconnect = null;
  const timeFilter = {
    getTimeRangeParams: () => RANGES[range],
    timeRange: range,
    customStartDate: null,
    customEndDate: null,
    selectedEventIds: [],
    setSelectedEventIds: () => undefined,
    setTimeRange: () => undefined
  };
  const refreshRate = { getRefreshInterval: () => 1000 };
  const scheduleLiveRefresh = (run) => {
    setTimeout(run);
  };
  const store = hookStore();
  const DashboardState = make(
    DASHBOARD_STATE,
    'DashboardDataProvider',
    withStubs(DASHBOARD_STATE, {
      React: { ...React, ...store.hooks },
      ...store.hooks,
      setTimeout,
      clearTimeout,
      i18n: { t: (key) => key },
      ApiService: {
        getDashboardBatch: async (signal) => {
          batches += 1;
          const batch = batchFor(server);
          const refused = server.refused === true;
          const aborted = new Promise((_resolve, reject) => {
            signal.addEventListener('abort', () => reject(signal.reason));
          });
          await Promise.race([server.held, aborted]);
          if (refused) throw new Error('HTTP 503');
          return batch;
        },
        getEvents: async () => []
      },
      ApiError: class ApiError extends Error {},
      getErrorMessage: (error) => error.message,
      isAbortError: (error) => error?.name === 'AbortError',
      ...batchModule,
      buildDetectionLookupMaps: detectionModule.buildDetectionLookupMaps,
      SIGNALR_REFRESH_EVENTS: signalRTypes.SIGNALR_REFRESH_EVENTS,
      isSkippedRun: signalRTypes.isSkippedRun,
      DISCONNECTED_POLL_MS: speedConstants.DISCONNECTED_POLL_MS,
      useTimeFilter: () => timeFilter,
      useRefreshRate: () => refreshRate,
      useRefreshThrottle: () => scheduleLiveRefresh,
      useSignalR: () => signalR,
      useAuth: () => auth,
      useConnectionLost: () => false,
      useReconnectRefetch: (_connected, onReconnect) => {
        reconnect = onReconnect;
      },
      // The clear's repair runs on for the whole case: the outdated mark must not wait for its end.
      useRepairEnd: () => undefined,
      useTimezone: () => undefined,
      getEffectiveTimezone: () => 'UTC',
      DashboardDataContext: { Provider: inert('DashboardDataContextProvider') },
      DownloadFilterFetchContext: { Provider: inert('DownloadFilterFetchProvider') }
    })
  );

  let value = null;
  let filterFetching = false;
  const frames = [];
  const draw = () =>
    store.draw(() => {
      const { props } = DashboardState({ children: null });
      value = props.value;
      filterFetching = props.children.props.value;
      frames.push(value);
    });
  const runTimers = (chosen) => {
    for (const timer of timers.filter((entry) => !entry.done && chosen(entry))) {
      timer.done = true;
      timer.run();
    }
  };
  /** Lets every answer land, and runs each timer the provider set but a request's time limit. */
  const settle = async () => {
    for (let pass = 0; pass < 8; pass += 1) {
      await turn();
      draw();
      runTimers((timer) => timer.delay !== REQUEST_LIMIT_MS);
    }
  };
  return {
    draw,
    settle,
    fire: signalR.deliver,
    events: signalR.events,
    reconnect: () => reconnect(),
    signOut: () => {
      auth.hasSession = false;
    },
    reachTimeLimit: () => runTimers((timer) => timer.delay === REQUEST_LIMIT_MS),
    cacheInfo: () => value.cacheInfo,
    clientStats: () => value.clientStats,
    value: () => value,
    filterFetching: () => filterFetching,
    frames: () => frames,
    batches: () => batches
  };
};

/**
 * The dashboard in `range` on `server`, which lists one client, drawn and settled. Asserts the
 * dashboard lists that client before `before` happens, so a case that goes on to remove it proves
 * something, and returns the dashboard with the number of batches it read so far.
 */
export const mountListingOneClient = async (range, server, before, authMode) => {
  const dashboard = mountDashboard(range, server, authMode);
  dashboard.draw();
  await dashboard.settle();
  assert.equal(
    dashboard.clientStats().length,
    1,
    `in the ${range} range the dashboard did not list the client before ${before}, so this case proves nothing`
  );
  return { dashboard, loaded: dashboard.batches() };
};
