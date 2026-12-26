import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { declaredValue, inert, make, ordersOf } from './transpile-module.mjs';

/**
 * A change on a Schedules page row (custom schedule, run on startup, notification mode,
 * notification style, scan mode) shows at once, before its save answers. A schedules read that was
 * already out when the person made the change was asked before it, so its answer must not draw the
 * old value back over the row while the save is still out, in whichever order that answer and the
 * change arrive.
 */

const SCHEDULES = 'src/components/features/management/schedules/SchedulesSection.tsx';
const KEY = 'gameDetection';

const saved = {
  key: KEY,
  intervalHours: 24,
  customSchedule: null,
  runOnStartup: true,
  notificationMode: 'all',
  notificationDisplayMode: 'full',
  notificationDisplayModeOverridden: false,
  scanMode: 'incremental',
  isRunning: false,
  lastRunUtc: null,
  nextRunUtc: null,
  runNowScanType: null
};

const nightly = {
  expression: '0 3 * * *',
  timeZoneId: 'UTC',
  windowStart: null,
  windowEnd: null
};

/** Each row change: the prop the row calls, the value chosen, and how the row's schedule shows it. */
const CHANGES = [
  {
    name: 'custom schedule',
    prop: 'onCustomScheduleChange',
    value: nightly,
    shown: (service) => service.customSchedule
  },
  {
    name: 'run on startup',
    prop: 'onRunOnStartupChange',
    value: false,
    shown: (service) => service.runOnStartup
  },
  {
    name: 'notification mode',
    prop: 'onNotificationModeChange',
    value: 'silent',
    shown: (service) => service.notificationMode
  },
  {
    name: 'notification style',
    prop: 'onNotificationDisplayModeChange',
    value: 'condensed',
    shown: (service) => service.notificationDisplayMode
  },
  {
    name: 'scan mode',
    prop: 'onScanModeChange',
    value: 'full',
    shown: (service) => service.scanMode
  }
];

/** The Schedules page with every schedules read and every save held until the test answers it. */
const mountSchedules = () => {
  const { hooks, draw, unmount } = hookStore();
  const page = { reads: [], saves: [], refetch: null };
  const held = (list) => () => {
    const answer = deferred();
    list.push(answer);
    return answer.promise;
  };
  const save = held(page.saves);
  const translate = (key) => key;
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
        useTranslation: () => ({ t: translate }),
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
        usePicsProgress: () => ({
          progress: null,
          isLoading: false,
          refreshProgress: async () => undefined,
          updateProgress: () => undefined
        }),
        useSteamWebApiStatus: () => ({ status: null }),
        useSetupStatus: () => ({ setupStatus: null, isSetupStatusKnown: false }),
        useReconnectRefetch: (_connected, refetch) => {
          page.refetch = refetch;
        },
        readSchedules: declaredValue(
          'src/components/features/management/schedules/types.ts',
          'readSchedules'
        ),
        getErrorMessage: (error) => String(error),
        isUnansweredError: () => false,
        ApiService: {
          getSchedules: held(page.reads),
          setScheduleCustomSchedule: save,
          setScheduleRunOnStartup: save,
          setScheduleNotificationMode: save,
          setScheduleNotificationDisplayMode: save,
          clearScheduleNotificationDisplayMode: save,
          setScheduleScanMode: save
        }
      },
      () => inert()
    )
  );
  const shown = () => draw(() => Section({ isAdmin: true }));
  const row = () =>
    elementsIn(shown(), () => undefined).find((el) => el.props?.service?.key === KEY);
  return { page, shown, row, unmount };
};

test('a schedules read out before a row change never draws the old value while the save is out', async () => {
  const broken = [];
  for (const change of CHANGES) {
    for (const order of ordersOf(['change', 'olderAnswer'])) {
      const schedules = mountSchedules();
      try {
        schedules.shown();
        await turns(2);
        assert.ok(schedules.page.reads.length > 0, 'the page sent no first schedules read');
        schedules.page.reads[0].resolve([saved]);
        await turns(4);
        assert.ok(schedules.row(), `the ${KEY} row is drawn from the first read`);

        // A reconnect asks again; that read is out before the person changes anything.
        void schedules.page.refetch();
        await turns(2);
        const older = schedules.page.reads.at(-1);
        assert.notEqual(older, schedules.page.reads[0], 'the reconnect sent a second read');

        for (const step of order) {
          if (step === 'change') {
            void schedules.row().props[change.prop](KEY, change.value);
          } else {
            older.resolve([saved]);
          }
          await turns(4);
          schedules.shown();
        }

        assert.ok(schedules.page.saves.length > 0, `${change.name}: the change sent no save`);
        const shownValue = change.shown(schedules.row().props.service);
        if (JSON.stringify(shownValue) !== JSON.stringify(change.value)) {
          broken.push(
            `${change.name}, order ${order.join(' then ')}: the read asked before the change drew ${JSON.stringify(shownValue)} back over the chosen ${JSON.stringify(change.value)} while the save is out`
          );
        }

        // Once the save answers, the page must start exactly one schedules read to replace the
        // older read that the optimistic change retired.
        const readsBeforeSave = schedules.page.reads.length;
        schedules.page.saves[0].resolve({});
        await turns(4);
        schedules.shown();
        const readsAfterSave = schedules.page.reads.length - readsBeforeSave;
        if (readsAfterSave !== 1) {
          broken.push(
            `${change.name}, order ${order.join(' then ')}: expected 1 schedules read after the save answered, got ${readsAfterSave}`
          );
        }
      } finally {
        schedules.unmount();
      }
    }
  }
  assert.deepEqual(broken, [], broken.join('\n'));
});
