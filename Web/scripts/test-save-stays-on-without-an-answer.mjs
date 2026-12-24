import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { buttonLabeled, featureTree, inert, modalTitled, ofType } from './component-tree.mjs';
import { ApiError, isUnansweredError } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import { make, moduleUrl } from './transpile-module.mjs';

const SCHEDULES = 'src/components/features/management/schedules';
const CONFIG_KEY = 'management.schedules.services.scheduledPrefill.config';
const CUSTOM_KEY = 'management.schedules.customSchedule';
const SERVICES = ['steam', 'epic', 'xbox', 'battleNet', 'riot'];
const t = (key) => key;

const refusal = () =>
  new ApiError({ status: 400, kind: 'http', body: { error: 'Refused' }, message: 'Refused' });
const FAILURES = {
  ...Object.fromEntries(
    Object.entries(LOST_ANSWERS).map(([reason, failure]) => [reason, { failure, open: true }])
  ),
  'the server refused it': { failure: refusal, open: false }
};

/** The shipped dialog `name` of `file`, drawn again after each step with the `props` as they are. */
const mountDialog = async (file, name, props, bindings) => {
  const { hooks, draw, unmount } = hookStore();
  const { Root: Dialog, draw: drawFeatures } = await featureTree(
    file,
    name,
    {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t }),
      SAVE_TIMEOUT_MS: 30_000,
      // The shipped check on the ApiError class of this file's own failures.
      isUnansweredError,
      useConnectionLost: () => false,
      useRefusedSave: make('src/hooks/useRefusedSave.ts', 'useRefusedSave', { ...hooks, ApiError }),
      ...bindings
    },
    { '@/i18n': moduleUrl("export default { t: (key) => key, language: 'en' };") }
  );
  const render = () => draw(() => drawFeatures(Dialog(props)));
  const settle = async () => {
    for (let step = 0; step < 4; step += 1) {
      await turns(3);
      render();
    }
  };
  render();
  await settle();
  return {
    render,
    settle,
    unmount,
    press: async (label) => {
      buttonLabeled(render(), label).props.onClick();
      await settle();
    }
  };
};

test('the old custom schedule can be saved again after a save without an answer', async () => {
  const wrong = [];
  for (const [reason, { failure, open }] of Object.entries(FAILURES)) {
    const opened = {
      expression: '0 3 * * *',
      timeZoneId: 'UTC',
      windowStart: null,
      windowEnd: null
    };
    let stored = opened;
    const closed = [];
    const props = {
      opened: true,
      intervalHours: 24,
      schedule: opened,
      onClose: () => closed.push(true),
      onApply: async (applied, expected) => {
        if (applied.windowStart !== null) {
          if (open) stored = applied;
          throw failure();
        }
        // The server takes a schedule only from a page that saw the stored one.
        if (expected.customSchedule.windowStart !== stored.windowStart)
          return { status: 'stale', current: { intervalHours: 24, customSchedule: stored } };
        stored = applied;
        return { status: 'saved' };
      }
    };
    const dialog = await mountDialog(
      `${SCHEDULES}/custom-schedule/CustomScheduleModal.tsx`,
      'CustomScheduleModal',
      props,
      {
        // The time zone menu is not read here, and its few hundred rows take most of each draw.
        listZoneRegions: () => [],
        useReaderClock: () => ({ use24Hour: true, useLocalTimezone: false, useUtc: true })
      }
    );
    const windowSwitch = () => ofType(dialog.render(), 'ToggleSwitch')[0].props;
    try {
      windowSwitch().onChange('true');
      await dialog.press(`${CUSTOM_KEY}.save`);
      windowSwitch().onChange('false');
      const saveOn = !buttonLabeled(dialog.render(), `${CUSTOM_KEY}.save`).props.disabled;
      if (saveOn !== open) wrong.push(`${reason}: Save is ${saveOn ? 'on' : 'off'}`);
      if (saveOn) await dialog.press(`${CUSTOM_KEY}.save`);
      if (stored.windowStart !== null) wrong.push(`${reason}: the server keeps the window`);
      if (saveOn && closed.length !== 1) wrong.push(`${reason}: the dialog stays open`);
    } finally {
      dialog.unmount();
    }
  }
  assert.deepEqual(wrong, [], 'the old schedule cannot be saved back');
});

test('Cancel asks first when the old prefill schedule is put back after a save without an answer', async () => {
  const schedule = {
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
  };
  const wrong = [];
  for (const [reason, { failure, open }] of Object.entries(FAILURES)) {
    for (const order of ['answer first', 'old value first']) {
      const answer = deferred();
      const closed = [];
      const dialog = await mountDialog(
        `${SCHEDULES}/scheduled-prefill/ScheduledPrefillConfigModal.tsx`,
        'ScheduledPrefillConfigModal',
        {
          target: {
            opening: 1,
            serviceKey: 'steam',
            scheduleId: schedule.id,
            name: schedule.name,
            create: false,
            schedule
          },
          identity: 'account-a',
          onClose: () => closed.push(true),
          onSaved: () => undefined,
          onLoaded: () => undefined
        },
        {
          useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
          useReconnectRefetch: () => undefined,
          getPersistentServiceId: () => 'Steam',
          isScheduledPrefillAnonymousService: () => false,
          ScheduledPrefillPlatformsPanel: inert('ScheduledPrefillPlatformsPanel'),
          GameSelectionModal: inert('GameSelectionModal'),
          ApiService: {
            getScheduledPrefillConfig: async () => ({ steam: { schedules: [schedule] } }),
            updateScheduledPrefillSchedule: () => answer.promise
          }
        }
      );
      const pickName = async (name) => {
        ofType(dialog.render(), 'ScheduledPrefillPlatformsPanel')[0].props.onChange({
          ...schedule,
          name
        });
        await dialog.settle();
      };
      const fail = async () => {
        answer.reject(failure());
        await dialog.settle();
      };
      try {
        await pickName('Night');
        await dialog.press(`${CONFIG_KEY}.actions.save`);
        const steps = [fail, () => pickName(schedule.name)];
        for (const step of order === 'answer first' ? steps : steps.toReversed()) await step();
        await dialog.press('common.cancel');
        const asks = modalTitled(dialog.render(), 'discardChanges').props.opened;
        if (asks !== open || closed.length !== (open ? 0 : 1))
          wrong.push(`${reason}, ${order}: Cancel ${asks ? 'asks' : 'closes at once'}`);
      } finally {
        dialog.unmount();
      }
    }
  }
  assert.deepEqual(wrong, [], 'Cancel does not know the server may hold the new schedule');
});

test('the shared prefill settings opened again after a save without an answer trust the stored values', async () => {
  const stored = { days: 30, mode: 'killOnRestart' };
  const props = {
    opened: true,
    onClose: () => undefined,
    containers: { clearLogins: async () => [], loadPersistentContainers: async () => undefined }
  };
  const lose = async (setting, value) => {
    stored[setting] = value;
    throw LOST_ANSWERS['the connection broke']();
  };
  const dialog = await mountDialog(
    `${SCHEDULES}/scheduled-prefill/ScheduledPrefillSharedSettingsModal.tsx`,
    'ScheduledPrefillSharedSettingsModal',
    props,
    {
      useErrorHandler: () => ({ notifyError: () => undefined }),
      ApiService: {
        getPersistentPrefillValidity: async () => ({ days: stored.days }),
        getScheduledPrefillConfig: async () => ({
          persistenceMode: stored.mode,
          ...Object.fromEntries(SERVICES.map((key) => [key, { persistenceMode: null }]))
        }),
        updatePersistentPrefillValidity: ({ days }) => lose('days', days),
        setScheduledPrefillPersistence: (mode) => lose('mode', mode)
      }
    }
  );
  const days = () => ofType(dialog.render(), 'NumberInput')[0].props;
  const mode = () => ofType(dialog.render(), 'SegmentedControl')[0].props;
  const saveOff = () =>
    buttonLabeled(dialog.render(), `${CONFIG_KEY}.settings.save`).props.disabled;
  try {
    days().onChange(60);
    mode().onChange('fullPersistence');
    await dialog.press(`${CONFIG_KEY}.settings.save`);
    assert.equal(saveOff(), false, 'Save went off after a save without an answer');
    for (const opened of [false, true]) {
      props.opened = opened;
      dialog.render();
      await dialog.settle();
    }
    assert.deepEqual([days().value, mode().value], [60, 'fullPersistence']);
    days().onChange(45);
    days().onChange(60);
    mode().onChange('killOnRestart');
    mode().onChange('fullPersistence');
    assert.equal(saveOff(), true, 'the stored values still count as a change');
  } finally {
    dialog.unmount();
  }
});

test('the date range picker offers the range of every event', async () => {
  const events = Array.from({ length: 7 }, (_, index) => ({
    id: index + 1,
    name: `LAN ${index + 1}`,
    startTimeUtc: `2030-01-0${index + 1}T10:00:00Z`,
    endTimeUtc: `2030-01-0${index + 1}T18:00:00Z`,
    colorIndex: 1
  }));
  const starts = [];
  const ends = [];
  const picker = await mountDialog(
    'src/components/common/DateRangePicker.tsx',
    'DateRangePicker',
    {
      startDate: null,
      endDate: null,
      onStartDateChange: (date) => starts.push(date.toISOString()),
      onEndDateChange: (date) => ends.push(date.toISOString()),
      onClose: () => undefined
    },
    {
      useTranslation: () => ({ t: (key, options) => (options?.returnObjects ? [] : key) }),
      useEvents: () => ({ events }),
      useReaderClock: () => ({ use24Hour: true, useLocalTimezone: false, useUtc: true }),
      useActiveExpiry: () => null
    }
  );
  try {
    const presets = ofType(picker.render(), 'Tooltip').filter(({ props }) =>
      events.some((event) => String(props.content).startsWith(`${event.name}: `))
    );
    assert.equal(presets.length, 7, 'an event has no range button');
    presets[6].props.children.props.onClick();
    assert.ok(starts[0].startsWith('2030-01-07'), `the seventh range starts at ${starts[0]}`);
    assert.ok(ends[0].startsWith('2030-01-07'), `the seventh range ends at ${ends[0]}`);
  } finally {
    picker.unmount();
  }
});
