import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { inert, withStubs } from './component-tree.mjs';
import { dashboardBatch } from './live-refetch-harness.mjs';
import { compileTree, make } from './transpile-module.mjs';

/**
 * A cache clear or removal marks the saved Cache Size scan outdated when it starts, and the server
 * sends `CacheSizeOutdated` right after the mark is written
 * (`Api/LancacheManager/Core/Services/Operations/OperationStateService.Repairs.cs` `PrepareRepairAsync`).
 * A Dashboard or Management page that was already open on a historical range reads the mark only
 * from a new dashboard batch, so that event must bring one in every range, not only the live one.
 *
 * The shipped dashboard data provider runs here on a hook store that runs its effects; its timers
 * are a list the test runs, as the clock would.
 */

const DASHBOARD_STATE = 'src/contexts/DashboardDataContext/index.tsx';

const appModule = async (path) => import(await compileTree(`../${path}`));
const batchModule = await appModule('src/contexts/DashboardDataContext/applyBatchResponse.ts');
const detectionModule = await appModule('src/utils/gameDetection.ts');
const signalRTypes = await appModule('src/contexts/SignalRContext/types.ts');
const speedConstants = await appModule('src/contexts/SpeedContext/constants.ts');

/** The last day, chosen from the range picker. */
const LAST_DAY = { startTime: 1_763_500_000, endTime: 1_763_586_400 };

/** A dashboard batch whose Cache Size figure carries the server's outdated mark. */
const batchFor = (scanStale) => ({
  ...dashboardBatch(),
  cache: { totalCacheSize: 8192, usedCacheSize: 4096, hasCacheScan: true, scanStale }
});

for (const eventName of ['CacheSizeOutdated', 'DatasourceCacheSizeChanged']) {
  test(`${eventName} refetches the dashboard batch on a 24h range, so the figure updates right away`, async () => {
    const server = { scanStale: false };
    const handlers = new Map();
    const signalR = {
      isConnected: true,
      on: (name, handler) => handlers.set(name, [...(handlers.get(name) ?? []), handler]),
      off: (name, handler) =>
        handlers.set(
          name,
          (handlers.get(name) ?? []).filter((registered) => registered !== handler)
        )
    };
    const timers = [];
    const setTimeout = (run) => {
      const timer = { run, done: false };
      timers.push(timer);
      return timer;
    };
    const clearTimeout = (timer) => {
      if (timer) timer.done = true;
    };
    let batches = 0;
    // One object each, as the app's providers hand the same values to every draw.
    const timeFilter = {
      getTimeRangeParams: () => LAST_DAY,
      timeRange: '24h',
      customStartDate: null,
      customEndDate: null,
      selectedEventIds: [],
      setSelectedEventIds: () => undefined,
      setTimeRange: () => undefined
    };
    const refreshRate = { getRefreshInterval: () => 1000 };
    const scheduleLiveRefresh = (run) => setTimeout(run);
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
          getDashboardBatch: async () => {
            batches += 1;
            return batchFor(server.scanStale);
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
        useAuth: () => ({ hasSession: true, isLoading: false }),
        useConnectionLost: () => false,
        useReconnectRefetch: () => undefined,
        // The removal runs on for the whole case: the mark must not wait for its end.
        useRepairEnd: () => undefined,
        useTimezone: () => undefined,
        getEffectiveTimezone: () => 'UTC',
        DashboardDataContext: { Provider: inert('DashboardDataContextProvider') },
        DownloadFilterFetchContext: { Provider: inert('DownloadFilterFetchProvider') }
      })
    );

    let value = null;
    const draw = () =>
      store.draw(() => {
        value = DashboardState({ children: null }).props.value;
      });
    const settle = async () => {
      for (let pass = 0; pass < 8; pass += 1) {
        await turn();
        draw();
        for (const timer of timers.filter((due) => !due.done)) {
          timer.done = true;
          timer.run();
        }
      }
    };

    draw();
    await settle();
    assert.equal(
      value.cacheInfo?.scanStale,
      false,
      'the dashboard did not load the current scan before the removal, so this case proves nothing'
    );
    const loaded = batches;

    // The server marks the scan outdated or changes a datasource size limit, then sends the event.
    server.scanStale = true;
    (handlers.get(eventName) ?? []).forEach((handler) => handler());
    await settle();

    assert.equal(
      value.cacheInfo?.scanStale,
      true,
      `after ${eventName} on a 24h range the page fetched ${batches - loaded} batch(es) and still ` +
        'showed the old Cache Size figure'
    );
  });
}
