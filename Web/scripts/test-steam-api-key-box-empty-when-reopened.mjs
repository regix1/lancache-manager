import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { buttonLabeled, textsIn } from './component-tree.mjs';
import { mountKeyModal, SAVE_LABEL } from './steam-api-key-modal.mjs';

/**
 * The Steam Web API key dialog of Management > Integrations stays mounted between two openings. A key
 * that was saved, or left with Cancel, is gone the next time the dialog opens, and so is the result of
 * its test. While the dialog fades out it goes on showing what it held.
 */

const TEST_LABEL = 'modals.steamWebApi.actions.testConnection';
const TEST_PASSED = 'management.steamWebApi.test.valid';

/** Each way the dialog closes with a tested key in it. */
const CLOSINGS = {
  'a save': async (dialog) => {
    const { pending } = await dialog.save();
    dialog.saves[0].resolve();
    await pending;
  },
  Cancel: async (dialog) => dialog.closeModal()
};

/** The dialog with KEY typed, tested and then left through `closing`, not drawn since. */
const closedAfter = async (closing) => {
  const dialog = mountKeyModal();
  dialog.type('KEY');
  await buttonLabeled(dialog.render(), TEST_LABEL).props.onClick();
  await turns(2);
  assert.deepEqual(shownBy(dialog), { key: 'KEY', testPassed: true });
  await closing(dialog);
  await turns(2);
  assert.equal(dialog.closed(), 1, 'the dialog did not close');
  return dialog;
};

const shownBy = (dialog) => ({
  key: dialog.input().props.value,
  testPassed: textsIn(dialog.render()).includes(TEST_PASSED)
});

for (const [name, closing] of Object.entries(CLOSINGS)) {
  test(`the Steam Web API key dialog reopened after ${name} is empty`, async () => {
    const dialog = await closedAfter(closing);
    try {
      dialog.setOpen(false);
      assert.deepEqual(shownBy(dialog), { key: 'KEY', testPassed: true }, 'while it fades out');

      dialog.setOpen(true);
      assert.deepEqual(shownBy(dialog), { key: '', testPassed: false }, 'opened again');

      dialog.type('NEXT');
      await turns(2);
      assert.deepEqual(shownBy(dialog), { key: 'NEXT', testPassed: false }, 'typed after opening');
    } finally {
      dialog.unmount();
    }
  });

  test(`the Steam Web API key dialog fading out after ${name} takes no key and sends nothing`, async () => {
    const dialog = await closedAfter(closing);
    try {
      dialog.setOpen(false);
      const sent = dialog.saves.length;
      dialog.type('LATE');
      void buttonLabeled(dialog.render(), SAVE_LABEL).props.onClick();
      await turns(2);
      assert.equal(dialog.saves.length, sent, 'the fading dialog saved a key');
      dialog.setOpen(true);
      assert.deepEqual(shownBy(dialog), { key: '', testPassed: false });
    } finally {
      dialog.unmount();
    }
  });
}
