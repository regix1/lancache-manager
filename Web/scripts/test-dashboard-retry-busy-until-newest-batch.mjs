import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, quietConsole, turn } from './component-hooks.mjs';
import { inert as stub, withStubs } from './component-tree.mjs';
import { compileToUrl, make, moduleUrl } from './transpile-module.mjs';

/**
 * When the dashboard's services section fails, the Service analytics card shows an error block
 * with Retry. A forced batch (a reconnect, a time range change, a finished scan) can start while
 * the batch Retry asked for is out, and replace it. The newer batch is the one that will replace
 * the box, so Retry shows busy until that batch lands, in either order of the click and the
 * forced batch.
 *
 * The shipped dashboard data provider, the shipped `useStats`, the shipped card and the shipped
 * error block run here on small hook stores; every other component is a stub, and the test reads
 * the props the Retry button is drawn with, so it does not care which of them keeps the busy state.
 */

const DASHBOARD_STATE = 'src/contexts/DashboardDataContext/index.tsx';
const CHART = 'src/components/features/dashboard/ServiceAnalyticsChart/ServiceAnalyticsChart.tsx';
const ERROR_BLOCK = 'src/components/ui/ErrorBlock.tsx';

const Button = stub('Button');

/** A batch whose services sub-query failed and every other section answered. */
const SERVICES_FAILED = {
  cache: { totalCacheSize: 1, usedCacheSize: 0 },
  clients: [],
  services: null,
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
};

// The selectors read the provider's value from here, as `useContext` would.
const contextBox = moduleUrl(`
  export const box = { value: null };
  export const createContextHook = () => () => box.value;
`);
const { box } = await import(contextBox);
const { useStats, useGameDetection } = await import(
  await compileToUrl('../src/contexts/DashboardDataContext/hooks.ts', {
    react: moduleUrl('export const useMemo = (build) => build();'),
    '../createContextHook': contextBox,
    './types': moduleUrl('export const DashboardDataContext = {};')
  })
);
const batchModule = await import(
  await compileToUrl('../src/contexts/DashboardDataContext/applyBatchResponse.ts')
);
const chartConstants = await import(
  await compileToUrl('../src/components/features/dashboard/ServiceAnalyticsChart/constants.ts')
);

/** The provider and the Service analytics card; batches are answered when the test chooses. */
const mountDashboard = () => {
  const out = [];
  const getDashboardBatch = (signal) =>
    new Promise((resolve, reject) => {
      const read = { answer: resolve, aborted: false };
      signal.addEventListener('abort', () => {
        read.aborted = true;
        reject(Object.assign(new Error('aborted'), { name: 'AbortError' }));
      });
      out.push(read);
    });
  const newest = () => out.filter((read) => !read.aborted).at(-1);

  let reconnect = () => undefined;
  // No effect runs on these stores: the test starts every read.
  const stateStore = hookStore({ effects: false });
  const DashboardState = make(DASHBOARD_STATE, 'DashboardDataProvider', {
    ...withStubs(DASHBOARD_STATE, {}),
    React: { ...React, ...stateStore.hooks },
    ...stateStore.hooks,
    i18n: { t: (key) => key },
    ApiService: { getDashboardBatch, getEvents: async () => [] },
    ApiError: class ApiError extends Error {},
    getErrorMessage: (error) => error.message,
    isAbortError: (error) => error?.name === 'AbortError',
    ...batchModule,
    useTimeFilter: () => ({
      getTimeRangeParams: () => ({ startTime: undefined, endTime: undefined }),
      timeRange: 'live',
      customStartDate: null,
      customEndDate: null,
      selectedEventIds: [],
      setSelectedEventIds: () => undefined,
      setTimeRange: () => undefined
    }),
    useRefreshRate: () => ({ getRefreshInterval: () => 1000 }),
    useRefreshThrottle: () => () => undefined,
    useSignalR: () => ({ isConnected: true, on: () => undefined, off: () => undefined }),
    useAuth: () => ({ hasSession: true, isLoading: false }),
    useConnectionLost: () => false,
    useReconnectRefetch: (_isConnected, onReconnect) => {
      reconnect = onReconnect;
    },
    useRepairEnd: () => undefined,
    useTimezone: () => undefined,
    getEffectiveTimezone: () => 'UTC',
    DashboardDataContext: { Provider: stub('DashboardDataProvider') },
    DownloadFilterFetchContext: { Provider: stub('DownloadFilterFetchProvider') }
  });

  const blockStore = hookStore({ effects: false });
  const ErrorBlock = make(ERROR_BLOCK, 'ErrorBlock', {
    ...withStubs(ERROR_BLOCK, {}),
    React: { ...React, ...blockStore.hooks },
    ...blockStore.hooks,
    useConnectionLost: () => false,
    Button
  });
  const chartStore = hookStore({ effects: false });
  const ServiceAnalyticsChart = make(CHART, 'ServiceAnalyticsChart', {
    ...withStubs(CHART, {}),
    React: { ...React, ...chartStore.hooks },
    ...chartStore.hooks,
    useTranslation: () => ({ t: (key) => key }),
    useStats,
    useGameDetection,
    getChartGames: () => [],
    buildGamesOnDiskDisplayStats: () => null,
    isActiveGame: () => true,
    formatServiceLabel: (key) => key,
    useChartData: () => ({ isEmpty: true, datasets: [], labels: [], total: 0 }),
    getInsightCards: () => [],
    getLegendColorClass: () => '',
    formatBytes: (bytes) => `${bytes} B`,
    ...chartConstants,
    APP_EVENTS: { NAVIGATE_TO_TAB: 'navigate-to-tab' },
    ErrorBlock,
    Button
  });

  /** Draws the provider, then the card under it, and returns the card's Retry buttons. */
  const retryButtons = () => {
    box.value = stateStore.draw(() => DashboardState({ children: null })).props.value;
    const found = [];
    const walk = (node) => {
      if (Array.isArray(node)) {
        node.forEach(walk);
        return;
      }
      if (!React.isValidElement(node)) return;
      if (node.type === ErrorBlock) {
        walk(blockStore.draw(() => ErrorBlock(node.props)));
        return;
      }
      if (node.type === Button && node.props.children === 'common.retry') found.push(node.props);
      Object.values(node.props).forEach(walk);
    };
    walk(chartStore.draw(() => ServiceAnalyticsChart.type({ serviceStats: [], loading: false })));
    return found;
  };
  return { retryButtons, newest, reconnect: () => reconnect() };
};

for (const order of ['the click, then the forced batch', 'the forced batch, then the click']) {
  test(`a Service analytics Retry shows busy until the newest batch lands when ${order} come in that order`, async () => {
    await quietConsole(async () => {
      const dashboard = mountDashboard();
      dashboard.retryButtons();
      void box.value.refreshData(true);
      await turn();
      dashboard.newest().answer(SERVICES_FAILED);
      await turn();
      await turn();

      const [failed] = dashboard.retryButtons();
      assert.ok(failed, 'a failed services section draws no Retry button on Service analytics');
      assert.ok(!failed.loading, 'Retry shows busy before it was clicked');

      const steps = {
        click: () => dashboard.retryButtons()[0].onClick(),
        forced: () => dashboard.reconnect()
      };
      const sequence =
        order === 'the click, then the forced batch' ? ['click', 'forced'] : ['forced', 'click'];
      for (const step of sequence) {
        steps[step]();
        await turn();
      }
      await turn();

      const [running] = dashboard.retryButtons();
      assert.ok(running, 'clicking Retry removes the Retry button while a batch is out');
      assert.ok(dashboard.newest(), 'no batch is out after the click and the forced batch');
      assert.equal(
        running.loading,
        true,
        `after ${order}, the Retry button is drawn with loading ${String(running.loading)} while the newest batch, the one that will replace the box, is still out`
      );

      dashboard.newest().answer(SERVICES_FAILED);
      await turn();
      await turn();
      await turn();
      const [again] = dashboard.retryButtons();
      assert.ok(again, 'a batch that failed the services section again draws no Retry button');
      assert.ok(!again.loading, 'Retry still shows busy after the newest batch landed');
    });
  });
}
