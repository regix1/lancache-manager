import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { errorAlertsIn, textsIn } from './component-tree.mjs';
import { Button, Modal, mountCard } from './rotated-key-card.mjs';

/**
 * Management > Authentication, signed out. A refused "Guest mode" of the card is told by its own
 * notice, so the sign-in dialog opened afterwards starts without a failure. A refusal of the guest
 * button inside the dialog is shown in the dialog.
 */

const REFUSAL = 'Guest access is turned off';

/** The signed-out card, on a server that refuses every guest session. */
const openCard = async () => {
  const draw = mountCard(() => ({
    authMode: 'unauthenticated',
    authenticationEnabled: true,
    accountMode: 'password',
    refreshAuth: async () => null,
    startGuestSession: async () => ({ success: false, message: REFUSAL })
  }));
  const settle = async () => {
    for (let step = 0; step < 4; step += 1) {
      draw(Modal);
      await turns(1);
    }
  };
  await settle();
  return {
    dialog: () => {
      const [{ opened, children }] = draw(Modal);
      return { opened, errors: errorAlertsIn(children).map((alert) => alert.props.children) };
    },
    press: async (label) => {
      const button = draw(Button).find(
        ({ children }) => children === label || textsIn(children).includes(label)
      );
      assert.ok(button, `the card draws no ${label}`);
      void button.onClick();
      await settle();
    }
  };
};

test('the sign-in dialog opens without the refusal of the card guest button', async () => {
  const inside = await openCard();
  await inside.press('management.auth.authenticate');
  await inside.press('management.auth.modal.continueAsGuest');
  assert.deepEqual(
    inside.dialog(),
    { opened: true, errors: [REFUSAL] },
    'a refusal of the dialog button is shown in the dialog'
  );

  const card = await openCard();
  await card.press('management.auth.guestMode');
  assert.equal(card.dialog().opened, false, 'a refused guest session opens no dialog');
  await card.press('management.auth.authenticate');
  assert.deepEqual(
    card.dialog(),
    { opened: true, errors: [] },
    'the sign-in dialog opens with the refusal of the card guest button'
  );
});
