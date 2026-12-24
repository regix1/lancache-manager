import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { errorAlertsIn, textsIn } from './component-tree.mjs';
import { Button, Modal, mountCard } from './rotated-key-card.mjs';

/**
 * Management > Authentication, signed out: the person closes the sign-in dialog while its guest
 * request is out, and the server refuses afterwards. The next opening starts without that refusal.
 */
test('a guest refusal that arrives after the dialog was closed is not shown at the next opening', async () => {
  const answer = Promise.withResolvers();
  const draw = mountCard(() => ({
    authMode: 'unauthenticated',
    authenticationEnabled: true,
    accountMode: 'password',
    refreshAuth: async () => null,
    startGuestSession: () => answer.promise
  }));
  const settle = async () => {
    for (let step = 0; step < 4; step += 1) {
      draw(Modal);
      await turns(1);
    }
  };
  const press = async (label) => {
    void draw(Button)
      .find(({ children }) => children === label || textsIn(children).includes(label))
      .onClick();
    await settle();
  };

  await settle();
  await press('management.auth.authenticate');
  await press('management.auth.modal.continueAsGuest');
  draw(Modal)[0].onClose();
  await settle();
  assert.equal(draw(Modal)[0].opened, false, 'the dialog closes while the request is out');

  answer.resolve({ success: false, message: 'Guest access is turned off' });
  await settle();
  await press('management.auth.authenticate');
  const [{ opened, children }] = draw(Modal);
  assert.equal(opened, true);
  assert.deepEqual(errorAlertsIn(children), []);
});
