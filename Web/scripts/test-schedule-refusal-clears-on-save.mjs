import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn, turns } from './component-hooks.mjs';
import { elementsIn, inert, withStubs } from './component-tree.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { compileToUrl, make, moduleUrl } from './transpile-module.mjs';

const MODAL_FILE =
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillConfigModal.tsx';
const t = (key) => key;
const SAVE_LABEL = 'management.schedules.services.scheduledPrefill.config.actions.save';

const { isSameSchedule } = await import(
  await compileToUrl(
    '../src/components/features/management/schedules/custom-schedule/customSchedulePreview.ts',
    {
      croner: moduleUrl('export class Cron {}'),
      '@utils/timezone': moduleUrl('export const getTimeInTimezone = () => ({});'),
      '@utils/dateTimeFormat': moduleUrl('export const resolveDisplayLocale = () => "en-US";'),
      './types': await compileToUrl(
        '../src/components/features/management/schedules/custom-schedule/types.ts'
      )
    }
  )
);
const {
  SCHEDULED_PREFILL_MAX_CONCURRENCY_BOUNDS,
  SCHEDULED_PREFILL_SUPPORTED_OPERATING_SYSTEMS,
  SCHEDULED_PREFILL_SUPPORTED_PRESETS,
  SCHEDULED_PREFILL_TOP_COUNT_MAX
} = await import(
  await compileToUrl(
    '../src/components/features/management/schedules/scheduled-prefill/constants.ts',
    {
      '@components/features/prefill/hooks/prefillConstants': await compileToUrl(
        '../src/components/features/prefill/hooks/prefillConstants.ts'
      )
    }
  )
);

const schedule = (name) => ({
  id: 'schedule-1',
  name,
  enabled: true,
  intervalHours: 24,
  customSchedule: null,
  preset: 'All',
  selectedAppIds: ['10'],
  topCount: null,
  operatingSystems: ['Windows'],
  force: false,
  maxConcurrency: { mode: 'Auto' },
  notificationMode: 'all',
  notificationDisplayMode: 'full'
});

test('a later save that lands while the schedule dialog stays open clears the refused-save alert', async () => {
  const { hooks, draw, unmount } = hookStore();
  const opened = schedule('Evening');
  const newer = schedule('Server edit');
  const saves = [];
  const closed = [];
  const savedNotices = [];

  const ChangedElsewhereAlert = make(
    'src/components/common/ChangedElsewhereAlert.tsx',
    'ChangedElsewhereAlert',
    {
      React: { ...React, ...hooks },
      Alert: inert('Alert'),
      Button: inert('Button'),
      useTranslation: () => ({ t })
    }
  );
  const useRefusedSave = make('src/hooks/useRefusedSave.ts', 'useRefusedSave', hooks);
  const Modal = make(
    MODAL_FILE,
    'ScheduledPrefillConfigModal',
    withStubs(MODAL_FILE, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useReconnectRefetch: () => undefined,
      useConnectionLost: () => false,
      useRefusedSave,
      ChangedElsewhereAlert,
      CustomScrollbar: ({ children }) => React.createElement('div', null, children),
      getErrorMessage: (error) => error.message,
      isAbortError: (error) => error?.name === 'AbortError',
      getPersistentServiceId: () => 'Steam',
      isScheduledPrefillAnonymousService: () => false,
      isSameSchedule,
      SCHEDULED_PREFILL_MAX_CONCURRENCY_BOUNDS,
      SCHEDULED_PREFILL_SUPPORTED_OPERATING_SYSTEMS,
      SCHEDULED_PREFILL_SUPPORTED_PRESETS,
      SCHEDULED_PREFILL_TOP_COUNT_MAX,
      failedAttempt,
      ApiError: Error,
      ApiService: {
        getScheduledPrefillConfig: async () => ({ steam: { schedules: [opened] } }),
        updateScheduledPrefillSchedule: (_platform, values) => {
          const request = deferred();
          saves.push({ values, request });
          return request.promise;
        }
      },
      ScheduledPrefillPlatformsPanel: inert('ScheduledPrefillPlatformsPanel'),
      GameSelectionModal: inert('GameSelectionModal')
    })
  );

  const props = {
    target: {
      opening: 1,
      serviceKey: 'steam',
      scheduleId: opened.id,
      name: opened.name,
      create: false,
      schedule: opened
    },
    identity: 'account-a',
    onClose: () => closed.push(true),
    onSaved: (_serviceKey, record) => savedNotices.push(record),
    onLoaded: () => undefined
  };

  let drawn = [];
  const render = () => {
    drawn = elementsIn(draw(() => Modal(props)));
  };
  const settle = async () => {
    await turns(6);
    render();
  };
  const findPanel = () => {
    const panel = drawn.find((el) => el.type?.name === 'ScheduledPrefillPlatformsPanel');
    assert.ok(panel, 'ScheduledPrefillPlatformsPanel was not drawn');
    return panel;
  };
  const findSaveButton = () => {
    const button = drawn.find(
      (el) => el.type?.name === 'Button' && el.props.children === SAVE_LABEL
    );
    assert.ok(button, 'Save button was not drawn');
    return button;
  };
  const refusalAlerts = () => drawn.filter((el) => el.type === ChangedElsewhereAlert);

  try {
    render();
    await settle();

    findPanel().props.onChange(schedule('Mine'));
    render();
    findSaveButton().props.onClick();
    await turn();
    assert.equal(saves.length, 1, 'first save was not sent');
    saves[0].request.resolve({ status: 'stale', current: newer });
    await settle();

    assert.equal(refusalAlerts().length, 1, 'refused save did not show ChangedElsewhereAlert');
    assert.equal(findPanel().props.config.name, 'Server edit');

    // Type a new value and save without clicking Put back; edit again while the save runs so the
    // dialog stays open after the save lands.
    findPanel().props.onChange(schedule('Draft 1'));
    render();
    findSaveButton().props.onClick();
    await turn();
    assert.equal(saves.length, 2, 'second save was not sent');

    findPanel().props.onChange(schedule('Draft 2'));
    render();
    saves[1].request.resolve({
      status: 'saved',
      saved: { steam: { schedules: [schedule('Draft 1')] } }
    });
    await settle();

    assert.deepEqual(closed, [], 'dialog closed over an edit made while the second save ran');
    assert.equal(findPanel().props.config.name, 'Draft 2');
    assert.equal(savedNotices.at(-1)?.name, 'Draft 1');
    assert.equal(
      refusalAlerts().length,
      0,
      'ChangedElsewhereAlert remained in the open schedule dialog after the later save landed'
    );
  } finally {
    unmount();
  }
});
