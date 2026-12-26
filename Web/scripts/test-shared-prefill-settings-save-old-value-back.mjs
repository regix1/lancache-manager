import assert from 'node:assert/strict';
import test from 'node:test';
import { buttonLabeled, modalTitled, ofType, textsIn } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { LOST_ANSWERS, refusedChange } from './lost-answers.mjs';
import { mountDialog } from './schedule-dialog.mjs';

const DIALOG =
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillSharedSettingsModal.tsx';
const SERVICES = ['steam', 'epic', 'xbox', 'battleNet', 'riot'];
const TEXTS = 'management.schedules.services.scheduledPrefill.config.settings';
const SAVE = `${TEXTS}.save`;

/** A text as its key and the values put into it. One function, because the dialog reads again when it changes. */
const t = (key, values = {}) => [key, ...Object.values(values)].join(' ');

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

/** The settings dialog on a server that holds the old values; each write waits in `writes`. */
const openSettings = async () => {
  const stored = { days: SETTINGS.days.before, mode: SETTINGS.mode.before };
  const writes = [];
  const closed = [];
  const popups = [];
  const props = {
    opened: true,
    onClose: () => closed.push(true),
    containers: { clearLogins: async () => [], loadPersistentContainers: async () => undefined }
  };
  const write = (setting, value, answer) => {
    const gate = deferred();
    writes.push({ store: () => (stored[setting] = value), gate });
    return gate.promise.then(() => answer);
  };
  const dialog = await mountDialog(DIALOG, 'ScheduledPrefillSharedSettingsModal', props, {
    useTranslation: () => ({ t }),
    useErrorHandler: () => ({ notifyError: (...lines) => popups.push(lines) }),
    ApiService: {
      getPersistentPrefillValidity: async () => ({ days: stored.days }),
      getScheduledPrefillConfig: async () => ({
        persistenceMode: stored.mode,
        ...Object.fromEntries(SERVICES.map((key) => [key, { persistenceMode: null }]))
      }),
      updatePersistentPrefillValidity: ({ days }) => write('days', days, { days }),
      setScheduledPrefillPersistence: (mode) => write('mode', mode, { persistenceMode: mode })
    }
  });
  return {
    stored,
    writes,
    closed,
    popups,
    close: async () => {
      props.opened = false;
      await dialog.settle();
    },
    texts: () => textsIn(dialog.render()),
    settle: dialog.settle,
    unmount: dialog.unmount,
    pick: async (setting, value) => {
      SETTINGS[setting].control(dialog.render()).props.onChange(value);
      await dialog.settle();
    },
    saveOn: () => !buttonLabeled(dialog.render(), SAVE).props.disabled,
    pressSave: () => dialog.press(SAVE),
    pressCancel: () => dialog.press('common.cancel'),
    asksToDiscard: () => modalTitled(dialog.render(), 'discardChanges').props.opened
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
      const refused = await goBackAfterFailedSave(setting, order, refusedChange, false);
      try {
        assert.equal(refused.saveOn(), false, `${setting}: Save is on for the stored value`);
      } finally {
        refused.unmount();
      }
    }
  }
  assert.deepEqual(wrong, [], 'the old value cannot be saved back');
});

test('the dialog says that some settings were saved only when the save stored one', async () => {
  const dialog = await openSettings();
  const partlySaved = () => dialog.texts().includes(`${TEXTS}.partialSave`);
  try {
    await dialog.pick('days', SETTINGS.days.after);
    await dialog.pressSave();
    dialog.writes[0].gate.reject(refusedChange());
    await dialog.settle();
    assert.equal(partlySaved(), false, 'the only setting sent was refused');

    await dialog.pick('mode', SETTINGS.mode.after);
    await dialog.pressSave();
    assert.equal(dialog.writes.length, 3);
    dialog.writes[1].gate.reject(refusedChange());
    dialog.writes[2].gate.resolve();
    await dialog.settle();
    assert.equal(partlySaved(), true, 'one of two settings was stored');

    await dialog.pressSave();
    dialog.writes[3].gate.reject(refusedChange());
    await dialog.settle();
    assert.equal(partlySaved(), false, 'the retry sent one setting, which was refused');
    assert.deepEqual(dialog.closed, []);
  } finally {
    dialog.unmount();
  }
});

test('a setting whose save ends after the dialog closed is named, and called failed only when it was refused', async () => {
  for (const [setting, label] of [
    ['days', 'persistentValidityLabel'],
    ['mode', 'persistenceModeLabel']
  ])
    for (const [failure, popup] of [
      [
        LOST_ANSWERS['the answer took too long'],
        [`${TEXTS}.oneSetting ${TEXTS}.${label}`, 'common.errors.changeNoAnswer']
      ],
      [refusedChange, [`${TEXTS}.saveError Refused`]]
    ]) {
      const dialog = await openSettings();
      try {
        await dialog.pick(setting, SETTINGS[setting].after);
        await dialog.pressSave();
        await dialog.close();
        dialog.writes[0].gate.reject(failure());
        await dialog.settle();
        assert.deepEqual(dialog.popups, [popup], setting);
      } finally {
        dialog.unmount();
      }
    }
});
