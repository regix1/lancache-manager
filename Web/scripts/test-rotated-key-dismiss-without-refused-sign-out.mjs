import assert from 'node:assert/strict';
import test from 'node:test';
import {
  mountAuthWindow,
  signOutNotice,
  signedInAnswer,
  unmountAuthWindow
} from './auth-provider-window.mjs';
import { turn, turns } from './component-hooks.mjs';
import {
  ApiKeyRotatedModal,
  ConfirmationModal,
  Modal,
  ROTATE_URL,
  mountCard,
  settle
} from './rotated-key-card.mjs';

/**
 * With authentication on, the owner rotates the API key in Settings. The rotation ends every
 * session, the owner's own included (`ApiKeysController.RegenerateApiKeyAsync`), and issues no new antiforgery
 * token, so a sign-out sent after it finds no session and the antiforgery check refuses it with a
 * 400, as it does after "Delete every account" (`SignInPane.tsx`). Closing the
 * new-key dialog sent that sign-out, which raised "The sign-out did not finish" over the sign-in
 * dialog it opens, and the toast is false: the window is already signed out. Closing the dialog
 * after a rotation that succeeded must open the sign-in dialog with no sign-out toast.
 *
 * The shipped Settings card runs on a small hook store, following the one in
 * `test-delete-every-account-reloads-without-refused-sign-out.mjs`, over the shipped auth provider
 * and auth service from `auth-provider-window.mjs`, so the card's sign-out reaches the real service
 * and its toasts. The server answers the rotation 200 and a sign-out 400, and every status read after
 * the rotation finds no session.
 */

const LOGOUT_URL = '/api/auth/logout';

test('closing the new key after a rotation opens sign-in without a refused sign-out toast', async () => {
  try {
    const ownerAnswer = { ...signedInAnswer('owner-session', true), isMainAdmin: true };
    // Every session ended with the rotation, so the status read finds none.
    const endedAnswer = {
      ...signedInAnswer('owner-session', true),
      isAuthenticated: false,
      sessionType: null,
      sessionId: null,
      accountId: null
    };
    const tab = await mountAuthWindow(ownerAnswer, 400);
    assert.equal(tab.auth().authMode, 'authenticated', 'the window does not start signed in');

    const signOutStatuses = [];
    const windowFetch = globalThis.fetch;
    globalThis.fetch = async (url, init) => {
      if (url.endsWith(ROTATE_URL))
        return {
          ok: true,
          status: 200,
          headers: new Headers(),
          json: async () => ({ apiKey: 'lm_rotated-key' })
        };
      const answer = await windowFetch(url, init);
      if (url.endsWith(LOGOUT_URL)) signOutStatuses.push(answer.status);
      return answer;
    };

    const draw = mountCard(() => tab.auth());
    await settle(tab, draw, turn, ownerAnswer);
    for (let step = 0; draw(ApiKeyRotatedModal).length === 0 && step < 200; step += 1) {
      await turn();
      while (tab.statusReads.length > 0) tab.statusReads.shift()(ownerAnswer);
    }

    const [rotateDialog] = draw(ConfirmationModal).filter(
      (props) => props.title === 'management.auth.regenerateModal.title'
    );
    assert.ok(rotateDialog, 'the Settings card draws no rotate-key dialog');
    await settle(tab, draw, () => rotateDialog.onConfirm(), endedAnswer);

    const [keyDialog] = draw(ApiKeyRotatedModal);
    assert.ok(keyDialog, 'the Settings card draws no new-key dialog');
    assert.equal(keyDialog.opened, true, 'the rotation that succeeded showed no new key');
    assert.equal(keyDialog.apiKey, 'lm_rotated-key', 'the new-key dialog shows another key');

    await settle(tab, draw, () => keyDialog.onClose(), endedAnswer);

    assert.equal(
      draw(ApiKeyRotatedModal)[0].opened,
      false,
      'closing the new-key dialog left it open'
    );
    assert.equal(
      draw(Modal)[0].opened,
      true,
      'closing the new-key dialog after the rotation did not open the sign-in dialog'
    );
    assert.deepEqual(
      tab.toasts,
      [],
      `after a rotation that succeeded, closing the new key raised ${JSON.stringify(tab.toasts)} over the sign-in dialog (sign-out answered ${signOutStatuses.join(', ')}); the false "${signOutNotice('logoutUnconfirmed').message}" is what the owner sees`
    );
  } finally {
    unmountAuthWindow();
  }
});

for (const ending of ['UserSessionRevoked', '401 signed-out status']) {
  test(`rotation keeps authMode and shows the new key when ${ending} arrives before the answer`, async () => {
    try {
      const ownerAnswer = { ...signedInAnswer('owner-session', true), isMainAdmin: true };
      const endedAnswer = {
        ...signedInAnswer('owner-session', true),
        isAuthenticated: false,
        sessionType: null,
        sessionId: null,
        accountId: null
      };
      const tab = await mountAuthWindow(ownerAnswer, 400);
      let resolveRotate = null;
      const windowFetch = globalThis.fetch;
      globalThis.fetch = (url, init) => {
        if (url.endsWith(ROTATE_URL)) {
          return new Promise((resolve) => {
            resolveRotate = resolve;
          });
        }
        return windowFetch(url, init);
      };

      const draw = mountCard(() => tab.auth());
      await settle(tab, draw, turn, ownerAnswer);
      for (let step = 0; draw(ApiKeyRotatedModal).length === 0 && step < 200; step += 1) {
        await turn();
        while (tab.statusReads.length > 0) tab.statusReads.shift()(ownerAnswer);
      }

      const [rotateDialog] = draw(ConfirmationModal).filter(
        (props) => props.title === 'management.auth.regenerateModal.title'
      );
      assert.ok(rotateDialog, 'the Settings card draws no rotate-key dialog');
      const rotateRun = rotateDialog.onConfirm();
      await turn();

      if (ending === 'UserSessionRevoked') {
        tab.signalRHandlers.get('UserSessionRevoked')({
          sessionId: 'owner-session',
          sessionType: 'admin'
        });
        await turns(6);
      } else {
        // Ensure no stale status read from mount sits ahead of the 401 read.
        while (tab.statusReads.length > 0) tab.statusReads.shift()(ownerAnswer);
        await turns(4);
        globalThis.window.dispatchEvent(new globalThis.Event('auth-state-changed'));
        await turn();
        assert.ok(tab.statusReads.length > 0, '401 did not trigger a status read');
        while (tab.statusReads.length > 0) tab.statusReads.shift()(endedAnswer);
        await turns(6);
      }

      assert.equal(
        tab.auth().authMode,
        'authenticated',
        `${ending} changed authMode while the rotation request was in flight`
      );
      assert.equal(
        tab.auth().isMainAdmin,
        true,
        `${ending} cleared isMainAdmin while the rotation request was in flight`
      );

      resolveRotate({
        ok: true,
        status: 200,
        headers: new Headers(),
        json: async () => ({ apiKey: 'lm_rotated-key' })
      });
      await rotateRun;
      await turn();

      const [keyDialog] = draw(ApiKeyRotatedModal);
      assert.ok(keyDialog, 'the Settings card draws no new-key dialog');
      assert.equal(keyDialog.opened, true, 'the rotation did not show the new key');
      assert.equal(keyDialog.apiKey, 'lm_rotated-key');
      assert.equal(
        tab.auth().authMode,
        'authenticated',
        'authMode changed while the new key was still open'
      );

      await settle(tab, draw, () => keyDialog.onClose(), endedAnswer);
      assert.equal(draw(ApiKeyRotatedModal)[0].opened, false);
      assert.equal(draw(Modal)[0].opened, true, 'closing the key did not lead to sign-in');
      assert.equal(tab.auth().authMode, 'unauthenticated');
    } finally {
      unmountAuthWindow();
    }
  });
}
