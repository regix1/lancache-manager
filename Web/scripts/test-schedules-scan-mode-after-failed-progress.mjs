import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, quietConsole, turns } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { mountProgress, running } from './pics-step.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { bindLifted, declaredValue, inert, liftConstArrow, make } from './transpile-module.mjs';

/**
 * The Schedules page restores a cached `pics_progress_cache` entry on reload. Until a fresh
 * `/api/depots/rebuild/progress` read succeeds, the incremental Steam scan mode must stay
 * selectable even if the cached blob reports zero mappings. A failed network request or non-ok
 * HTTP response is not an answer.
 */

const SCHEDULES = 'src/components/features/management/schedules/SchedulesSection.tsx';
const getDepotScanModeRequirement = bindLifted(
  liftConstArrow(SCHEDULES, 'getDepotScanModeRequirement'),
  {}
);

const DEPOT_SCHEDULE = {
  key: 'depotMapping',
  intervalHours: 24,
  customSchedule: null,
  runOnStartup: true,
  notificationMode: 'all',
  notificationDisplayMode: 'full',
  notificationDisplayModeOverridden: false,
  scanMode: null,
  isRunning: false,
  lastRunUtc: null,
  nextRunUtc: null,
  runNowScanType: null
};

const mountSchedulesOverProgress = (cachedProgress) => {
  const progress = mountProgress(cachedProgress);
  const { hooks, draw, unmount: unmountSchedules } = hookStore();
  const managerLoading = {
    isLoading: false,
    setLoading: () => undefined,
    markLoaded: () => undefined
  };
  const errorHandler = { notifyError: () => undefined };
  const Section = make(
    SCHEDULES,
    'SchedulesSection',
    withStubs(
      SCHEDULES,
      {
        React: { ...React, ...hooks },
        ...hooks,
        memo: React.memo,
        useTranslation: () => ({ t: (key) => key }),
        useScheduleDisplayModes: () => ({ defaultMode: 'full' }),
        useMockMode: () => ({ mockMode: false }),
        useManagerLoading: () => managerLoading,
        useOptimisticPending: () => ({
          isPending: () => false,
          markStarting: () => undefined,
          clearPending: () => undefined
        }),
        useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
        useNotifications: () => ({ addNotification: () => undefined, runs: [] }),
        useNotifySuccess: () => ({ notifySuccess: () => undefined }),
        useErrorHandler: () => errorHandler,
        usePicsProgress: () => progress.shown(),
        useSteamWebApiStatus: () => ({ status: { isFullyOperational: true } }),
        useSetupStatus: () => ({ setupStatus: { isCompleted: true }, isSetupStatusKnown: true }),
        useReconnectRefetch: () => undefined,
        readSchedules: declaredValue(
          'src/components/features/management/schedules/types.ts',
          'readSchedules'
        ),
        getErrorMessage: (error) => String(error),
        isUnansweredError: () => false,
        ApiService: { getSchedules: async () => [DEPOT_SCHEDULE] }
      },
      () => inert()
    )
  );
  const render = () => {
    progress.shown();
    return draw(() => Section({ isAdmin: true }));
  };
  const readIncrementalRequirement = () => {
    const tree = render();
    const row = elementsIn(tree, () => undefined).find(
      (element) => element.props?.depotScanModeAvailability !== undefined
    );
    assert.ok(row, 'expected SchedulesSection to draw a row with depotScanModeAvailability');
    return getDepotScanModeRequirement('incremental', row.props.depotScanModeAvailability);
  };
  return {
    progress,
    render,
    readIncrementalRequirement,
    unmount: () => {
      unmountSchedules();
      progress.unmount();
    }
  };
};

test('a failed depot progress read does not gray out incremental Steam scan mode on Schedules', async () => {
  const cachedZero = { ...running, isProcessing: false, status: 'idle', depotMappingsFound: 0 };
  const failures = [];

  await quietConsole(async () => {
    for (const scenario of [
      {
        name: 'read still in flight',
        settle: async () => undefined,
        expectedLabelKey: null
      },
      {
        name: 'network failure',
        settle: async (read) => read.reject(new Error('network down')),
        expectedLabelKey: null
      },
      {
        name: 'HTTP 500 response',
        settle: async (read) => read.resolve(reply(500, { error: 'internal error' })),
        expectedLabelKey: null
      },
      {
        name: 'HTTP 200 with zero mappings (control)',
        settle: async (read) => read.resolve(reply(200, cachedZero)),
        expectedLabelKey: 'management.depotMapping.modes.incrementalMappingsRequired'
      },
      {
        name: 'HTTP 200 with mappings (control)',
        settle: async (read) =>
          read.resolve(reply(200, { ...cachedZero, depotMappingsFound: 300000 })),
        expectedLabelKey: null
      }
    ]) {
      const mounted = mountSchedulesOverProgress(cachedZero);
      try {
        // Trigger the initial effects for both provider and section so getSchedules settles.
        mounted.render();
        await turns(4);
        assert.equal(
          mounted.progress.reads.length,
          1,
          `${scenario.name}: expected one progress read`
        );

        await scenario.settle(mounted.progress.reads[0]);
        await turns(4);

        const requirement = mounted.readIncrementalRequirement();
        const shownLabelKey = requirement?.labelKey ?? null;
        if (shownLabelKey !== scenario.expectedLabelKey) {
          failures.push(
            `${scenario.name}: expected incremental requirement=${scenario.expectedLabelKey}, got ${shownLabelKey}`
          );
        }
      } finally {
        mounted.unmount();
      }
    }
  });

  assert.deepEqual(failures, []);
});
