import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { compileTree, declaredValue, inert, make } from './transpile-module.mjs';

/**
 * "Last run" in the list of schedules moves on by itself: one timer runs for the whole list, each
 * minute hands every row a new time, and the timer stops when the page is left.
 */

const SCHEDULES = 'src/components/features/management/schedules';
const { formatLastRun } = await import(await compileTree(`../${SCHEDULES}/scheduleFormatting.ts`));

const schedule = (key) => ({
  key,
  intervalHours: 24,
  customSchedule: null,
  isRunning: false,
  lastRunUtc: new Date(Date.now()).toISOString(),
  nextRunUtc: null,
  runNowScanType: null
});

test('one minute timer moves the last run of every row and ends with the page', async (t) => {
  t.mock.timers.enable({ apis: ['Date', 'setInterval'], now: Date.UTC(2030, 0, 1) });
  const timers = new Set();
  const start = globalThis.setInterval;
  const stop = globalThis.clearInterval;
  t.mock.method(globalThis, 'setInterval', (...args) => {
    const timer = start(...args);
    timers.add(timer);
    return timer;
  });
  t.mock.method(globalThis, 'clearInterval', (timer) => {
    timers.delete(timer);
    stop(timer);
  });

  const { hooks, draw, unmount } = hookStore();
  const same = { t: (key) => key, notifyError: () => undefined };
  const loading = { isLoading: false, setLoading: () => undefined, markLoaded: () => undefined };
  const Section = make(
    `${SCHEDULES}/SchedulesSection.tsx`,
    'SchedulesSection',
    withStubs(
      `${SCHEDULES}/SchedulesSection.tsx`,
      {
        React: { ...React, ...hooks },
        ...hooks,
        memo: React.memo,
        useMinuteClock: make('src/hooks/useMinuteClock.ts', 'useMinuteClock', hooks),
        useTranslation: () => same,
        useScheduleDisplayModes: () => ({ defaultMode: 'full' }),
        useManagerLoading: () => loading,
        useOptimisticPending: () => ({
          isPending: () => false,
          markStarting: () => undefined,
          clearPending: () => undefined
        }),
        useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
        useNotifications: () => ({ addNotification: () => undefined, runs: [] }),
        useNotifySuccess: () => ({ notifySuccess: () => undefined }),
        useErrorHandler: () => same,
        usePicsProgress: () => ({
          progress: null,
          isLoading: false,
          refreshProgress: async () => undefined,
          updateProgress: () => undefined
        }),
        useSteamWebApiStatus: () => ({ status: null }),
        useSetupStatus: () => ({ setupStatus: null, isSetupStatusKnown: false }),
        useReconnectRefetch: () => undefined,
        readSchedules: declaredValue(`${SCHEDULES}/types.ts`, 'readSchedules'),
        ApiService: {
          getSchedules: async () => [schedule('logProcessing'), schedule('cacheSnapshot')]
        }
      },
      () => inert()
    )
  );
  const rows = () =>
    elementsIn(
      draw(() => Section({ isAdmin: true })),
      () => undefined
    ).filter(({ type, props }) => props.service && type?.$$typeof === Symbol.for('react.memo'));
  const lastRuns = () => rows().map(({ props }) => formatLastRun(props.service.lastRunUtc, same.t));

  rows();
  await turns(4);
  const first = rows().map(({ props }) => props.now);
  assert.deepEqual(first, [Date.now(), Date.now()], 'each row gets the time');
  assert.deepEqual(lastRuns(), ['management.schedules.justNow', 'management.schedules.justNow']);
  assert.equal(timers.size, 1, 'timers of the list');

  t.mock.timers.tick(60_000);
  assert.deepEqual(
    rows().map(({ props }) => props.now),
    [Date.now(), Date.now()],
    'a memo row draws again only with a new time'
  );
  assert.deepEqual(lastRuns(), [
    'management.schedules.minutesAgo',
    'management.schedules.minutesAgo'
  ]);
  assert.equal(timers.size, 1, 'timers of the list after a minute');

  unmount();
  assert.equal(timers.size, 0, 'the timer runs on after the page is left');
});
