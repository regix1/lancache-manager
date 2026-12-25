import assert from 'node:assert/strict';
import test from 'node:test';
import { errorAlertsIn, inert, ofType } from './component-tree.mjs';
import { eventFrom, mountEventModal } from './event-form.mjs';
import { ApiError } from './failure-attempt.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import { mountDialog } from './schedule-dialog.mjs';

const SCHEDULE_DIALOG =
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillConfigModal.tsx';
const SAVE = 'management.schedules.services.scheduledPrefill.config.actions.save';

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
  const answer = () => ({ steam: { schedules: [...server.stored] } });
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
  const dialog = await mountDialog(SCHEDULE_DIALOG, 'ScheduledPrefillConfigModal', props, {
    useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
    useReconnectRefetch: () => undefined,
    getPersistentServiceId: () => 'Steam',
    isScheduledPrefillAnonymousService: () => false,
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
  });
  try {
    assert.equal(
      ofType(dialog.render(), 'ScheduledPrefillPlatformsPanel').length,
      1,
      'no form drawn'
    );
    await dialog.press(SAVE);
    assert.equal(errorAlertsIn(dialog.render()).length, 1, 'the lost answer was not reported');
    await dialog.press(SAVE);
    return {
      saved: saved.length > 0,
      errors: errorAlertsIn(dialog.render()).map((alert) => alert.props.children)
    };
  } finally {
    dialog.unmount();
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
