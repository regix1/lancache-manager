import assert from 'node:assert/strict';
import test from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import { mountPanel } from './prefill-panel.mjs';

/**
 * Each auth modal resets its form before invoking cancel and closes afterward. When the person
 * dismisses the dialog, opens it again, and starts another sign-in before the first cancel answers,
 * the late answer must leave the reopened dialog open and its form untouched.
 */

const SERVICES = [
  ['steam', 'SteamAuthModal'],
  ['epic', 'EpicAuthModal'],
  ['xbox', 'XboxAuthModal']
];

const clickLoginButton = async (panel) => {
  const button = panel
    .drawn()
    .find(
      (element) =>
        element.type?.name === 'Button' &&
        String(element.props.children).startsWith('prefill.auth.loginToService')
    );
  assert.ok(button, 'login button is drawn');
  button.props.onClick();
  await panel.settle();
};

for (const [serviceId, modal] of SERVICES) {
  test(`a late cancel answer keeps a reopened ${serviceId} sign-in dialog open and its prompt intact`, async () => {
    const heldCancel = deferred();
    const panel = await mountPanel({
      serviceId,
      signalR: {
        session: {
          id: 'session-1',
          status: 'Active',
          expiresAt: new Date(Date.now() + 3600000).toISOString(),
          loginAttempt: null,
          maxConcurrentRuns: 1
        },
        isLoggedIn: false
      },
      cancelLogin: () => heldCancel.promise
    });

    try {
      await clickLoginButton(panel);
      assert.equal(panel.propsOf(modal).opened, true, 'first open');

      panel.propsOf(modal).onCancelLogin();
      panel.propsOf(modal).onClose();
      await panel.settle();
      assert.equal(panel.propsOf(modal).opened, false, 'closed after dismiss');

      await clickLoginButton(panel);
      assert.equal(panel.propsOf(modal).opened, true, 'reopened before first cancel answers');
      const resetsBeforeLateAnswer = panel.authFormResets();

      heldCancel.resolve(true);
      await panel.settle();

      assert.deepEqual(panel.notified, []);
      assert.equal(
        panel.propsOf(modal).opened,
        true,
        'late cancel must not close the reopened dialog'
      );
      assert.equal(
        panel.authFormResets(),
        resetsBeforeLateAnswer,
        'late cancel must not reset the reopened form'
      );
      assert.deepEqual(panel.logs, [{ type: 'info', message: 'prefill.log.loginCanceled' }]);
    } finally {
      panel.unmount();
    }
  });
}
