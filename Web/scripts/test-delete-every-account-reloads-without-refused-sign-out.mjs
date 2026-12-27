import assert from 'node:assert/strict';
import test from 'node:test';
import {
  mountAuthWindow,
  signOutNotice,
  signedInAnswer,
  unmountAuthWindow
} from './auth-provider-window.mjs';
import { turn, turns } from './component-hooks.mjs';
import { elementsIn, inert as stub } from './component-tree.mjs';
import { mountSignInPane } from './sign-in-pane.mjs';
import { translator } from './transpile-module.mjs';

/**
 * With authentication on, the owner deletes every account from the Sign-in pane. The delete ends
 * every session, the owner's own included (`AccountsController.WipeAccountsAsync`,
 * `SessionService.RevokeAllSessionsAsync`),
 * so the sign-out the pane used to send next finds no session and the antiforgery check refuses it
 * with a 400. That refusal raises "The sign-out did not finish" just before the page reloads, and
 * the toast is false: after the reload the window is signed out. A delete that succeeded must reload
 * the page with no refused sign-out and no sign-out toast.
 *
 * The shipped pane runs on the shared hook store (`sign-in-pane.mjs`), over the shipped auth
 * provider and auth service from `auth-provider-window.mjs`, so the pane's sign-out reaches the
 * real service and its toasts. The server answers the delete 200 and a sign-out 400, as it does
 * after the delete.
 */

const WIPE_URL = '/api/accounts/wipe';
const LOGOUT_URL = '/api/auth/logout';

const ConfirmationModal = stub('ConfirmationModal');
const Alert = stub('Alert');

const ownerStatus = () => ({ ...signedInAnswer('owner-session', true), isMainAdmin: true });
const signedOutStatus = () => ({
  ...signedInAnswer('owner-session', true),
  isAuthenticated: false,
  sessionType: null,
  sessionId: null,
  accountId: null
});

/**
 * The shipped pane, reading the provider through `auth`.
 *
 * @param {() => Record<string, unknown>} auth What the provider hands the app now.
 * @returns {{ wipeDialog: () => Record<string, unknown>, unmount: () => void }} The props of the
 *   delete-every-account dialog as the pane draws it now, and an unmount helper.
 */
const mountPane = (auth) => {
  const { drawOnce, unmount } = mountSignInPane(auth, {
    ConfirmationModal,
    Alert,
    useTranslation: () => ({ t: translator('en') }),
    ApiService: {
      getJsonFetchOptions: (_body, init) => init,
      handleResponse: async (response) => {
        if (!response.ok) throw new Error(`answered ${response.status}`);
        return response.json();
      }
    }
  });

  const wipeDialog = () => {
    const title = translator('en')('user.accounts.confirm.wipeTitle');
    const found = elementsIn(drawOnce())
      .filter((element) => element.type === ConfirmationModal && element.props.title === title)
      .map((element) => element.props);
    assert.equal(found.length, 1, 'the Sign-in pane draws no delete-every-account dialog');
    return found[0];
  };
  return { wipeDialog, unmount };
};

const alertTexts = (dialog) =>
  elementsIn(dialog.children)
    .filter((element) => element.type === Alert)
    .map((element) => element.props.children);

test('deleting every account with authentication on reloads the page without a refused sign-out toast', async () => {
  try {
    const tab = await mountAuthWindow(
      { ...signedInAnswer('owner-session', true), isMainAdmin: true },
      400
    );
    assert.equal(tab.auth().authMode, 'authenticated', 'the window does not start signed in');

    const requests = [];
    const signOutStatuses = [];
    const windowFetch = globalThis.fetch;
    globalThis.fetch = async (url, init) => {
      requests.push(url);
      if (url.endsWith(WIPE_URL))
        return {
          ok: true,
          status: 200,
          headers: new Headers(),
          json: async () => ({ message: 'Every account was deleted.' })
        };
      const answer = await windowFetch(url, init);
      if (url.endsWith(LOGOUT_URL)) signOutStatuses.push(answer.status);
      return answer;
    };
    let reloads = 0;
    globalThis.window.location = {
      reload: () => {
        reloads += 1;
      }
    };

    const pane = mountPane(() => tab.auth());
    await pane.wipeDialog().onConfirm();

    assert.ok(
      requests.some((url) => url.endsWith(WIPE_URL)),
      'confirming the dialog sent no delete-every-account request'
    );
    assert.equal(reloads, 1, `the page reloaded ${reloads} times after the delete, not once`);
    assert.deepEqual(
      tab.toasts,
      [],
      `after a delete that succeeded, the page raised ${JSON.stringify(tab.toasts)} just before it reloaded (sign-out answered ${signOutStatuses.join(', ')}); the false "${signOutNotice('logoutUnconfirmed').message}" is what the owner sees`
    );
  } finally {
    unmountAuthWindow();
  }
});

for (const ending of ['UserSessionRevoked', '401 signed-out status']) {
  test(`wipe keeps the signed-in view and shows kept sessions and failed services when ${ending} arrives before the answer`, async () => {
    let pane = null;
    try {
      const tab = await mountAuthWindow(ownerStatus(), 400);
      let resolveWipe = null;
      const windowFetch = globalThis.fetch;
      globalThis.fetch = (url, init) => {
        if (url.endsWith(WIPE_URL)) {
          return new Promise((resolve) => {
            resolveWipe = resolve;
          });
        }
        return windowFetch(url, init);
      };
      let reloads = 0;
      globalThis.window.location = {
        reload: () => {
          reloads += 1;
        }
      };

      pane = mountPane(() => tab.auth());
      const confirmRun = pane.wipeDialog().onConfirm();
      await turn();

      if (ending === 'UserSessionRevoked') {
        tab.signalRHandlers.get('UserSessionRevoked')({
          sessionId: 'owner-session',
          sessionType: 'admin'
        });
        await turns(6);
      } else {
        while (tab.statusReads.length > 0) tab.statusReads.shift()(ownerStatus());
        await turns(4);
        globalThis.window.dispatchEvent(new globalThis.Event('auth-state-changed'));
        await turn();
        assert.ok(tab.statusReads.length > 0, '401 did not trigger a status read');
        while (tab.statusReads.length > 0) tab.statusReads.shift()(signedOutStatus());
        await turns(6);
      }

      assert.equal(
        tab.auth().authMode,
        'authenticated',
        `${ending} signed the window out while the wipe request was in flight`
      );
      assert.equal(
        tab.auth().isMainAdmin,
        true,
        `${ending} cleared isMainAdmin while the wipe request was in flight`
      );
      assert.equal(reloads, 0, 'the page reloaded before the wipe answered');

      resolveWipe({
        ok: true,
        status: 200,
        headers: new Headers(),
        json: async () => ({
          message: 'Every account was deleted.',
          stageKey: 'management.auth.wipe.sessionsKept',
          failedLoginServices: ['Steam', 'Xbox']
        })
      });
      await confirmRun;
      await turn();

      const dialog = pane.wipeDialog();
      assert.equal(dialog.confirmDisabled, true, 'confirm stayed enabled after kept items');
      assert.equal(reloads, 0, 'the page reloaded over the kept-items alerts');
      const alerts = alertTexts(dialog);
      assert.equal(alerts.length, 2, `expected two alerts, got ${JSON.stringify(alerts)}`);
      assert.equal(alerts[0], translator('en')('management.auth.wipe.sessionsKept'));
      assert.ok(
        alerts[1].includes('Steam') && alerts[1].includes('Xbox'),
        `failed services alert does not name Steam and Xbox: ${alerts[1]}`
      );

      dialog.onClose();
      assert.equal(reloads, 1, 'closing the wipe dialog after kept items did not reload once');
    } finally {
      pane?.unmount();
      await turns(4);
      unmountAuthWindow();
    }
  });
}

test('a failed wipe releases the hold and reads status again', async () => {
  let pane = null;
  try {
    const tab = await mountAuthWindow(ownerStatus(), 400);
    const windowFetch = globalThis.fetch;
    globalThis.fetch = async (url, init) => {
      if (url.endsWith(WIPE_URL)) {
        return {
          ok: false,
          status: 500,
          headers: new Headers(),
          json: async () => ({ error: 'wipe failed' })
        };
      }
      return windowFetch(url, init);
    };

    pane = mountPane(() => tab.auth());
    await pane.wipeDialog().onConfirm();
    await turn();
    assert.ok(tab.statusReads.length > 0, 'a failed wipe did not read status again');
    while (tab.statusReads.length > 0) tab.statusReads.shift()(signedOutStatus());
    await turns(6);

    assert.equal(
      tab.auth().authMode,
      'unauthenticated',
      'a failed wipe left the signed-in view held'
    );
  } finally {
    pane?.unmount();
    await turns(4);
    unmountAuthWindow();
  }
});
