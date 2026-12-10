import assert from 'node:assert/strict';
import test from 'node:test';
import { mountAuthWindow, signedInAnswer, unmountAuthWindow } from './auth-provider-window.mjs';
import { turn } from './component-hooks.mjs';
import {
  ApiKeyRotatedModal,
  ConfirmationModal,
  Modal,
  ROTATE_URL,
  SESSIONS_KEPT,
  mountCard,
  settle
} from './rotated-key-card.mjs';

/**
 * A key rotation that could not end every session answers with the new key and a key saying the
 * sessions were kept (`ApiKeysController.RegenerateApiKeyAsync`), so the owner's own session can
 * survive it. Closing the new-key dialog reads the status again; when that read still finds the
 * owner signed in, the window must not ask for the key with the "Authentication required" sign-in
 * dialog.
 */

test('closing the new key after a rotation that kept the sessions leaves a signed-in window without the sign-in dialog', async () => {
  try {
    const ownerAnswer = { ...signedInAnswer('owner-session', true), isMainAdmin: true };
    const tab = await mountAuthWindow(ownerAnswer, 400);
    assert.equal(tab.auth().authMode, 'authenticated', 'the window does not start signed in');

    const windowFetch = globalThis.fetch;
    globalThis.fetch = async (url, init) => {
      if (url.endsWith(ROTATE_URL))
        return {
          ok: true,
          status: 200,
          headers: new Headers(),
          json: async () => ({ apiKey: 'lm_rotated-key', stageKey: SESSIONS_KEPT })
        };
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
    // The owner's session was not ended, so every status read still finds it.
    await settle(tab, draw, () => rotateDialog.onConfirm(), ownerAnswer);

    const [keyDialog] = draw(ApiKeyRotatedModal);
    assert.ok(keyDialog, 'the Settings card draws no new-key dialog');
    assert.equal(keyDialog.opened, true, 'the rotation showed no new key');
    assert.equal(keyDialog.stageKey, SESSIONS_KEPT, 'the dialog lost the kept-sessions notice');

    await settle(tab, draw, () => keyDialog.onClose(), ownerAnswer);

    assert.equal(
      tab.auth().authMode,
      'authenticated',
      'the status read did not keep the window signed in'
    );
    assert.equal(
      draw(ApiKeyRotatedModal)[0].opened,
      false,
      'closing the new-key dialog left it open'
    );
    assert.equal(
      draw(Modal)[0].opened,
      false,
      'closing the new-key dialog opened the sign-in dialog over a window that is still signed in'
    );
  } finally {
    unmountAuthWindow();
  }
});
