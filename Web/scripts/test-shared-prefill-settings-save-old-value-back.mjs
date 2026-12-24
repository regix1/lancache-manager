import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { buttonLabeled, featureTree, modalTitled, ofType } from './component-tree.mjs';
import { ApiError } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import { moduleUrl } from './transpile-module.mjs';

const DIALOG =
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillSharedSettingsModal.tsx';
const SERVICES = ['steam', 'epic', 'xbox', 'battleNet', 'riot'];
const t = (key) => key;

// The days box stays editable while a save runs; the mode control is off until the save ends.
const SETTINGS = {
  days: {
    before: 30,
    after: 60,
    control: (tree) => ofType(tree, 'NumberInput')[0],
    orders: ['answer first', 'old value first']
  },
  mode: {
    before: 'killOnRestart',
    after: 'fullPersistence',
    control: (tree) => ofType(tree, 'SegmentedControl')[0],
    orders: ['answer first']
  }
};

const refusal = () =>
  new ApiError({ status: 400, kind: 'http', body: { error: 'Refused' }, message: 'Refused' });

/** The settings dialog on a server that holds the old values; each write waits in `writes`. */
const openSettings = async () => {
  const { hooks, draw, unmount } = hookStore();
  const stored = { days: SETTINGS.days.before, mode: SETTINGS.mode.before };
  const writes = [];
  const closed = [];
  const write = (setting, value, answer) => {
    const gate = deferred();
    writes.push({ store: () => (stored[setting] = value), gate });
    return gate.promise.then(() => answer);
  };
  const { Root: Dialog, draw: drawFeatures } = await featureTree(
    DIALOG,
    'ScheduledPrefillSharedSettingsModal',
    {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t }),
      useErrorHandler: () => ({ notifyError: () => undefined }),
      useConnectionLost: () => false,
      ApiService: {
        getPersistentPrefillValidity: async () => ({ days: stored.days }),
        getScheduledPrefillConfig: async () => ({
          persistenceMode: stored.mode,
          ...Object.fromEntries(SERVICES.map((key) => [key, { persistenceMode: null }]))
        }),
        updatePersistentPrefillValidity: ({ days }) => write('days', days, { days }),
        setScheduledPrefillPersistence: (mode) => write('mode', mode, { persistenceMode: mode })
      }
    },
    { '@/i18n': moduleUrl('export default { t: (key) => key };') }
  );
  const props = {
    opened: true,
    onClose: () => closed.push(true),
    containers: { clearLogins: async () => [], loadPersistentContainers: async () => undefined }
  };
  let tree;
  const render = () => {
    tree = draw(() => drawFeatures(Dialog(props)));
  };
  const settle = async () => {
    for (let step = 0; step < 4; step += 1) {
      await turns(3);
      render();
    }
  };
  render();
  await settle();
  const button = (label) => buttonLabeled(tree, label);
  return {
    stored,
    writes,
    closed,
    settle,
    unmount,
    pick: async (setting, value) => {
      SETTINGS[setting].control(tree).props.onChange(value);
      await settle();
    },
    saveOn: () =>
      !button('management.schedules.services.scheduledPrefill.config.settings.save').props.disabled,
    pressSave: async () => {
      button('management.schedules.services.scheduledPrefill.config.settings.save').props.onClick();
      await settle();
    },
    pressCancel: async () => {
      button('common.cancel').props.onClick();
      await settle();
    },
    asksToDiscard: () => modalTitled(tree, 'discardChanges').props.opened
  };
};

/** Saves the new value, fails that save with `failure`, and picks the old value again. */
const goBackAfterFailedSave = async (setting, order, failure, stores) => {
  const { before, after } = SETTINGS[setting];
  const dialog = await openSettings();
  await dialog.pick(setting, after);
  await dialog.pressSave();
  assert.equal(dialog.writes.length, 1, `${setting}: the new value was not sent`);
  const [sent] = dialog.writes;
  const steps = [
    async () => {
      if (stores) sent.store();
      sent.gate.reject(failure());
      await dialog.settle();
    },
    () => dialog.pick(setting, before)
  ];
  for (const step of order === 'answer first' ? steps : steps.toReversed()) await step();
  return dialog;
};

test('the old shared prefill setting can be saved again after a save without an answer', async () => {
  const wrong = [];
  for (const [setting, { before, orders }] of Object.entries(SETTINGS)) {
    for (const order of orders) {
      for (const [reason, lostAnswer] of Object.entries(LOST_ANSWERS)) {
        const dialog = await goBackAfterFailedSave(setting, order, lostAnswer, true);
        try {
          await dialog.pressCancel();
          const asked = dialog.asksToDiscard() && dialog.closed.length === 0;
          const saveOn = dialog.saveOn();
          if (saveOn) {
            await dialog.pressSave();
            const again = dialog.writes[1];
            again?.store();
            again?.gate.resolve();
            await dialog.settle();
          }
          if (!asked || !saveOn || dialog.stored[setting] !== before)
            wrong.push(
              `${setting}, ${reason}, ${order}: Save is ${saveOn ? 'on' : 'off'}, Cancel ${asked ? 'asks first' : 'closes at once'}, the server keeps ${dialog.stored[setting]} instead of ${before}`
            );
        } finally {
          dialog.unmount();
        }
      }
      // A refused save stored nothing, so the old value needs no save.
      const refused = await goBackAfterFailedSave(setting, order, refusal, false);
      try {
        assert.equal(refused.saveOn(), false, `${setting}: Save is on for the stored value`);
      } finally {
        refused.unmount();
      }
    }
  }
  assert.deepEqual(wrong, [], 'the old value cannot be saved back');
});
