import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { inert as stub, withStubs } from './component-tree.mjs';
import { bareAnswer, loadAuthService, noAnswer } from './sign-out-auth-service.mjs';
import { bindLifted, liftConstArrow, make, translator } from './transpile-module.mjs';

/**
 * One browser window running the shipped auth provider on a small hook store that keeps effect and
 * callback dependencies, so refs follow the state the way they do in the browser. The hook store
 * follows the one in `test-auth-newest-status-read-wins.mjs`. The provider drives the shipped auth
 * service over a stubbed `fetch`: every status read is held until the test answers it, so a test can
 * read what the window shows before the answer lands, and the sign-out gets the answer the test
 * mounted the window with. The window's events reach their listeners, among them the shipped
 * session-update handler of the live connection (`SignalRContext/index.tsx`) on a fake socket, and
 * the toasts and session notices the window sends are recorded.
 */

const AUTH_CONTEXT = 'src/contexts/AuthContext.tsx';
const SIGNALR_CONTEXT = 'src/contexts/SignalRContext/index.tsx';
const AUTH_STATE_CHANGED = 'auth-state-changed';
const AUTH_SESSION_UPDATED = 'auth-session-updated';
const SHOW_TOAST = 'show-toast';

/**
 * The error toast the sign-out raises with the shipped English text of `key`.
 *
 * @param {string} key The `auth.errors` key, e.g. `logoutUnconfirmed`.
 * @returns {{ type: string, message: string }} The toast detail.
 */
export const signOutNotice = (key) => ({
  type: 'error',
  message: translator('en')(`auth.errors.${key}`)
});

/**
 * The status answer for an admin signed in on `sessionId`.
 *
 * @param {string} sessionId The session the cookie names.
 * @param {boolean} authenticationEnabled False for an install running with authentication off.
 * @returns {Record<string, unknown>} The answer `authService.checkAuth` resolves.
 */
export const signedInAnswer = (sessionId, authenticationEnabled) => ({
  reachable: true,
  isAuthenticated: true,
  authenticationEnabled,
  accountMode: authenticationEnabled ? 'apiKeyPassword' : 'unauthenticated',
  sessionType: 'admin',
  sessionId,
  accountId: authenticationEnabled ? `account-of-${sessionId}` : null,
  isMainAdmin: false,
  expiresAt: null,
  prefillEnabled: false,
  prefillExpiresAt: null,
  epicPrefillEnabled: false,
  battlenetPrefillEnabled: false,
  riotPrefillEnabled: false,
  xboxPrefillEnabled: false,
  incompleteLoginServices: []
});

/** The status answer for the main admin, signed in with authentication on. */
export const ownerAnswer = { ...signedInAnswer('owner-session', true), isMainAdmin: true };

/** The status answer once the window's session no longer exists. */
export const signedOutAnswer = {
  ...signedInAnswer('ended-session', true),
  isAuthenticated: false,
  sessionType: null,
  sessionId: null,
  accountId: null
};

export const SERVICES = ['steam', 'epic', 'battlenet', 'riot', 'xbox'];
export const SESSION = 'guest-session';

/**
 * The status answer for the guest when only `service` may prefill, until `expiresAt`.
 *
 * @param {string} service The granted service.
 * @param {string | null} expiresAt The grant's end, or null once it has passed (the server then
 *   answers the service as not granted, `AuthController.cs` status read).
 * @returns {Record<string, unknown>} The answer `authService.checkAuth` resolves.
 */
export const guestAnswer = (service, expiresAt) => {
  const granted = expiresAt !== null;
  const answer = {
    ...signedInAnswer(SESSION, true),
    sessionType: 'guest',
    accountId: null,
    prefillEnabled: granted,
    prefillExpiresAt: expiresAt
  };
  for (const each of SERVICES) {
    answer[`${each}PrefillEnabled`] = each === service && granted;
    answer[`${each}PrefillExpiresAt`] = each === service ? expiresAt : null;
  }
  return answer;
};

const consoleError = console.error;
const consoleWarn = console.warn;
let unmountStore = null;

/**
 * Mounts the provider and answers its first status read with `firstAnswer`.
 *
 * @param {Record<string, unknown>} firstAnswer The answer to the first status read. A held read is
 *   answered with a status answer, an HTTP status with no JSON body, or null for no answer.
 * @param {number | null} signOutStatus The HTTP status the sign-out is answered with, or null for a
 *   sign-out that gets no answer at all.
 * @returns {Promise<{ auth: () => Record<string, unknown>, statusReads: Function[], toasts: object[],
 *   posted: unknown[], signalRHandlers: Map<string, Function>, socketOpen: () => boolean }>} Draws the
 *   provider and returns what it hands the app; the status reads still held, each answered with a
 *   status answer or null for no answer; the toasts raised and the session notices posted so far; the
 *   server event handlers the provider registered, by event name; whether the live connection is open.
 */
export const mountAuthWindow = async (firstAnswer, signOutStatus) => {
  const listeners = new Map();
  const toasts = [];
  globalThis.window = {
    addEventListener: (type, listener) => {
      listeners.set(type, [...(listeners.get(type) ?? []), listener]);
    },
    removeEventListener: (type, listener) => {
      listeners.set(
        type,
        (listeners.get(type) ?? []).filter((registered) => registered !== listener)
      );
    },
    dispatchEvent: (event) => {
      if (event.type === SHOW_TOAST) toasts.push(event.detail);
      for (const listener of listeners.get(event.type) ?? []) listener(event);
      return true;
    }
  };
  globalThis.Event = class {
    constructor(type) {
      this.type = type;
    }
  };
  globalThis.CustomEvent = class {
    constructor(type, init) {
      this.type = type;
      this.detail = init?.detail;
    }
  };
  // A refused sign-out and an unanswered read log on purpose.
  console.error = () => undefined;
  console.warn = () => undefined;

  const statusReads = [];
  globalThis.fetch = async (url) => {
    if (url.endsWith('/api/auth/logout'))
      return signOutStatus === null ? noAnswer() : bareAnswer(signOutStatus);
    return new Promise((resolve) => {
      statusReads.push((answer) =>
        resolve(
          answer === null
            ? Promise.resolve().then(noAnswer)
            : typeof answer === 'number'
              ? bareAnswer(answer)
              : { ...bareAnswer(200), json: async () => answer }
        )
      );
    });
  };
  const authService = await loadAuthService('en');

  // The live connection: the shipped session-update handler on a socket that opens when started.
  const connectionRef = { current: null };
  const handleAuthSessionUpdated = bindLifted(
    liftConstArrow(SIGNALR_CONTEXT, 'handleAuthSessionUpdated'),
    {
      authService,
      reconnectTimeoutRef: { current: null },
      connectionRef,
      isMountedRef: { current: true },
      isPageVisibleRef: { current: true },
      setConnectionState: () => undefined,
      setIsConnected: () => undefined,
      setConnectionId: () => undefined,
      setupConnection: () => {
        connectionRef.current ??= { stop: async () => undefined };
      }
    }
  );
  globalThis.window.addEventListener(AUTH_SESSION_UPDATED, handleAuthSessionUpdated);

  const posted = [];
  const signalRHandlers = new Map();
  const signalR = {
    on: (eventName, handler) => {
      signalRHandlers.set(eventName, handler);
    },
    off: (eventName, handler) => {
      if (signalRHandlers.get(eventName) === handler) signalRHandlers.delete(eventName);
    },
    invoke: async () => undefined,
    isConnected: false
  };

  const { hooks, draw, unmount } = hookStore();
  unmountStore = unmount;
  const AuthState = make(AUTH_CONTEXT, 'AuthProvider', {
    ...withStubs(AUTH_CONTEXT, {}),
    React: { ...React, ...hooks },
    ...hooks,
    authService,
    isAccountHolder: (sessionType) => sessionType === 'admin' || sessionType === 'user',
    useSignalR: () => signalR,
    // The shipped hook on this store, so an end time the provider follows fires as it does in the app.
    useActiveExpiry: make('src/hooks/useActiveExpiry.ts', 'useActiveExpiry', hooks),
    AuthContext: { Provider: stub('AuthContext') },
    APP_EVENTS: { AUTH_STATE_CHANGED, AUTH_SESSION_UPDATED, SHOW_TOAST },
    // One window, so nothing hears its session notices, which are recorded instead; Node's own
    // channel would keep the run alive.
    BroadcastChannel: class {
      postMessage = (message) => {
        posted.push(message);
      };
      close = () => undefined;
    }
  });

  const auth = () => draw(() => AuthState({ children: null })).props.value;

  auth();
  await turn();
  statusReads.shift()(firstAnswer);
  await turn();
  await turn();
  return {
    auth,
    statusReads,
    toasts,
    posted,
    signalRHandlers,
    socketOpen: () => connectionRef.current !== null
  };
};

/**
 * Clicks Log Out in Settings, which signs out and then reads the status again
 * (`handleLogout` in `AuthenticationManager.tsx`). Every status read the provider starts, inside the sign-out
 * or after it, is answered with `readAnswer`, and only after the auth mode the window shows has been
 * read.
 *
 * @param {{ auth: () => Record<string, unknown>, statusReads: Function[] }} tab The mounted window.
 * @param {Record<string, unknown> | number | null} readAnswer The answer to every status read from
 *   here on: a status answer, an HTTP status with no JSON body, or null for reads that get no answer.
 * @param {{ reread?: boolean }} [options] `reread: false` stops after the sign-out's own status
 *   check, without the Settings page's read that follows it.
 * @returns {Promise<string[]>} The auth mode the window showed at each step, the last one at the end.
 */
export const logOutAndWatch = async (tab, readAnswer, { reread = true } = {}) => {
  let done = false;
  const click = (async () => {
    await tab.auth().logout();
    if (reread) await tab.auth().refreshAuth();
  })().finally(() => {
    done = true;
  });

  const shown = [];
  for (let step = 0; !done && step < 200; step += 1) {
    await turn();
    shown.push(tab.auth().authMode);
    while (tab.statusReads.length > 0) tab.statusReads.shift()(readAnswer);
  }
  await click;
  shown.push(tab.auth().authMode);
  return shown;
};

/** Removes the browser globals `mountAuthWindow` set and gives the console back. */
export const unmountAuthWindow = () => {
  unmountStore?.();
  unmountStore = null;
  delete globalThis.window;
  delete globalThis.Event;
  delete globalThis.CustomEvent;
  delete globalThis.fetch;
  console.error = consoleError;
  console.warn = consoleWarn;
};
