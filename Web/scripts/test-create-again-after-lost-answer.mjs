import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { buttonLabeled, errorAlertsIn, featureTree, inert, ofType } from './component-tree.mjs';
import { mountEventModal } from './event-form.mjs';
import { ApiError } from './failure-attempt.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import { make, moduleUrl } from './transpile-module.mjs';

const SCHEDULE_DIALOG =
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillConfigModal.tsx';
const SAVE = 'management.schedules.services.scheduledPrefill.config.actions.save';
const t = (key) => key;

/** A server whose first create gets no answer, after it stored the record or before that. */
const forgetfulServer = (lostAnswer, storesFirst) => {
  const stored = [];
  let creates = 0;
  return {
    stored,
    create: (record) => {
      creates += 1;
      if (creates > 1 || storesFirst) stored.push(record);
      if (creates === 1) throw lostAnswer();
      return record;
    }
  };
};

/** The event the server stores from `request`. */
const eventFrom = (id, request) => ({
  id,
  name: request.name,
  description: request.description,
  startTimeUtc: new Date(request.startTime * 1000).toISOString(),
  endTimeUtc: new Date(request.endTime * 1000).toISOString(),
  colorIndex: request.colorIndex,
  createdAtUtc: '2026-12-01T09:00:00Z'
});

const createEventTwice = async (server) => {
  const dialog = mountEventModal({
    event: null,
    createEvent: async (request) => server.create(eventFrom(server.stored.length + 1, request)),
    updateEvent: async (id, request) => ({ status: 'saved', saved: eventFrom(id, request) }),
    getEvents: async () => [...server.stored]
  });
  try {
    dialog.typeName('Winter LAN');
    await dialog.submit();
    assert.equal(dialog.alerts().length, 1, 'the lost answer was not reported');
    await dialog.submit();
    return {
      saved: dialog.saved.length > 0,
      errors: dialog.alerts().map((alert) => alert.props.children)
    };
  } finally {
    dialog.unmount();
  }
};

const createScheduleTwice = async (server) => {
  const { hooks, draw, unmount } = hookStore();
  const answer = () => ({ steam: { schedules: [...server.stored] } });
  const { Root: Dialog, draw: drawFeatures } = await featureTree(
    SCHEDULE_DIALOG,
    'ScheduledPrefillConfigModal',
    {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useReconnectRefetch: () => undefined,
      useConnectionLost: () => false,
      useRefusedSave: make('src/hooks/useRefusedSave.ts', 'useRefusedSave', { ...hooks, ApiError }),
      getPersistentServiceId: () => 'Steam',
      isScheduledPrefillAnonymousService: () => false,
      SAVE_TIMEOUT_MS: 30_000,
      ScheduledPrefillPlatformsPanel: inert('ScheduledPrefillPlatformsPanel'),
      GameSelectionModal: inert('GameSelectionModal'),
      ApiService: {
        getScheduledPrefillConfig: async () => answer(),
        createScheduledPrefillSchedule: async (_service, schedule) => {
          // The server takes each schedule id once (ScheduledPrefillConfig.cs, ValidateAndNormalize).
          if (server.stored.some((one) => one.id === schedule.id)) {
            const error = `Schedule id '${schedule.id}' must be unique across all platforms.`;
            throw new ApiError({ status: 400, kind: 'http', body: { error }, message: error });
          }
          server.create(schedule);
          return answer();
        },
        updateScheduledPrefillSchedule: async () => ({ status: 'saved', saved: answer() })
      }
    },
    { '@/i18n': moduleUrl('export default { t: (key) => key };') }
  );
  const saved = [];
  const props = {
    target: {
      opening: 1,
      serviceKey: 'steam',
      scheduleId: 'schedule-1',
      name: 'Evening',
      create: true,
      schedule: {
        id: 'schedule-1',
        name: 'Evening',
        enabled: true,
        intervalHours: 24,
        customSchedule: null,
        preset: 'All',
        selectedAppIds: [],
        topCount: null,
        operatingSystems: ['Windows'],
        force: false,
        maxConcurrency: { mode: 'Auto' },
        notificationMode: 'all',
        notificationDisplayMode: 'full'
      }
    },
    identity: 'account-a',
    onClose: () => undefined,
    onSaved: (_service, schedule) => saved.push(schedule),
    onLoaded: () => undefined
  };
  const render = () => draw(() => drawFeatures(Dialog(props)));
  const pressSave = async () => {
    buttonLabeled(render(), SAVE).props.onClick();
    await turns(8);
    render();
  };
  try {
    render();
    assert.equal(ofType(render(), 'ScheduledPrefillPlatformsPanel').length, 1, 'no form drawn');
    await pressSave();
    assert.equal(errorAlertsIn(render()).length, 1, 'the lost answer was not reported');
    await pressSave();
    return {
      saved: saved.length > 0,
      errors: errorAlertsIn(render()).map((alert) => alert.props.children)
    };
  } finally {
    unmount();
  }
};

const DIALOGS = { event: createEventTwice, 'prefill schedule': createScheduleTwice };

test('a second press of Create after a lost answer ends with the one new record saved', async () => {
  const wrong = [];
  for (const [record, createTwice] of Object.entries(DIALOGS)) {
    for (const [reason, lostAnswer] of Object.entries(LOST_ANSWERS)) {
      for (const storesFirst of [true, false]) {
        const server = forgetfulServer(lostAnswer, storesFirst);
        const { saved, errors } = await createTwice(server);
        // The page takes a dialog that saved off the screen, with the first press's error on it.
        if (server.stored.length !== 1 || !saved)
          wrong.push(
            `${record}, ${reason} ${storesFirst ? 'after' : 'before'} the server stored it: ${server.stored.length} stored, ${saved ? 'saved' : `not saved, shows ${errors}`}`
          );
      }
    }
  }
  assert.deepEqual(wrong, [], 'the second press did not end with one saved record');
});
