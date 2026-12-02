import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { signOutNotice, signedInAnswer } from './auth-provider-window.mjs';
import { hookStore, quietConsole, turns } from './component-hooks.mjs';
import { inert as stub, withStubs } from './component-tree.mjs';
import { bareAnswer, loadAuthService, noAnswer, reply } from './sign-out-auth-service.mjs';
import { make } from './transpile-module.mjs';

/**
 * Signing out from a tab whose session already expired or was revoked receives HTTP 400 from the
 * antiforgery check on `POST /api/auth/logout`. `AuthProvider.logout` must verify `/api/auth/status`
 * before raising a toast: if the session is already unauthenticated on a reachable server, the
 * screen transitions to signed out with no error toast; if the session is still authenticated or
 * the server is unreachable, the error toast is raised and the session remains shown.
 */

const AUTH_CONTEXT = 'src/contexts/AuthContext.tsx';
const AUTH_STATE_CHANGED = 'auth-state-changed';
const AUTH_SESSION_UPDATED = 'auth-session-updated';
const SHOW_TOAST = 'show-toast';

const mountAuthOnHookStore = async ({ initialStatus, logoutResponse, postLogoutStatus }) => {
  const { hooks, draw, unmount } = hookStore();
  const toasts = [];
  const posted = [];
  let statusCallCount = 0;

  globalThis.window = {
    addEventListener: () => undefined,
    removeEventListener: () => undefined,
    dispatchEvent: (event) => {
      if (event.type === SHOW_TOAST) toasts.push(event.detail);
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
  globalThis.fetch = async (url) => {
    if (String(url).endsWith('/api/auth/logout')) {
      return logoutResponse();
    }
    statusCallCount += 1;
    if (statusCallCount === 1) {
      return reply(200, initialStatus);
    }
    return postLogoutStatus();
  };

  const authService = await loadAuthService('en');
  const AuthState = make(AUTH_CONTEXT, 'AuthProvider', {
    ...withStubs(AUTH_CONTEXT, {}),
    React: { ...React, ...hooks },
    ...hooks,
    authService,
    isAccountHolder: (sessionType) => sessionType === 'admin' || sessionType === 'user',
    useSignalR: () => ({
      on: () => undefined,
      off: () => undefined,
      invoke: async () => undefined,
      isConnected: false
    }),
    AuthContext: { Provider: stub('AuthContext') },
    APP_EVENTS: { AUTH_STATE_CHANGED, AUTH_SESSION_UPDATED, SHOW_TOAST },
    BroadcastChannel: class {
      postMessage = (message) => {
        posted.push(message);
      };
      close = () => undefined;
    }
  });

  const shown = () => draw(() => AuthState({ children: null })).props.value;
  await quietConsole(async () => {
    shown();
    await turns(5);
    shown();
  });

  return { authService, shown, toasts, posted, unmount };
};

test('signing out an already-expired session transitions to unauthenticated with no logoutUnconfirmed toast while real refusals still toast', async () => {
  const originalWindow = globalThis.window;
  const originalEvent = globalThis.Event;
  const originalCustomEvent = globalThis.CustomEvent;
  const originalFetch = globalThis.fetch;

  try {
    const expiredTab = await mountAuthOnHookStore({
      initialStatus: signedInAnswer('session-expired', true),
      logoutResponse: async () =>
        reply(400, {
          error: 'Antiforgery token mismatch',
          stageKey: 'errors.antiforgery.tokenMismatch'
        }),
      postLogoutStatus: async () =>
        reply(200, {
          ...signedInAnswer('session-expired', true),
          isAuthenticated: false,
          sessionType: null,
          sessionId: null,
          accountId: null
        })
    });
    try {
      assert.equal(expiredTab.shown().authMode, 'authenticated');
      await quietConsole(() => expiredTab.shown().logout());
      await turns(5);

      const afterLogout = expiredTab.shown();
      assert.deepEqual(
        expiredTab.toasts,
        [],
        'signing out an already-expired session must not raise auth.errors.logoutUnconfirmed'
      );
      assert.equal(
        afterLogout.authMode,
        'unauthenticated',
        'signing out an already-expired session must transition AuthContext to unauthenticated'
      );
      assert.equal(afterLogout.sessionId, null);
      assert.equal(expiredTab.authService.isAuthenticated, false);
    } finally {
      expiredTab.unmount();
    }

    const stillActiveTab = await mountAuthOnHookStore({
      initialStatus: signedInAnswer('session-live', true),
      logoutResponse: async () => bareAnswer(400),
      postLogoutStatus: async () => reply(200, signedInAnswer('session-live', true))
    });
    try {
      await quietConsole(() => stillActiveTab.shown().logout());
      await turns(5);

      assert.deepEqual(stillActiveTab.toasts, [signOutNotice('logoutUnconfirmed')]);
      assert.equal(stillActiveTab.shown().authMode, 'authenticated');
    } finally {
      stillActiveTab.unmount();
    }

    const unreachableTab = await mountAuthOnHookStore({
      initialStatus: signedInAnswer('session-offline', true),
      logoutResponse: async () => noAnswer(),
      postLogoutStatus: async () => noAnswer()
    });
    try {
      await quietConsole(() => unreachableTab.shown().logout());
      await turns(5);

      assert.deepEqual(unreachableTab.toasts, [signOutNotice('logoutUnreachable')]);
      assert.equal(unreachableTab.shown().authMode, 'authenticated');
    } finally {
      unreachableTab.unmount();
    }
  } finally {
    globalThis.window = originalWindow;
    globalThis.Event = originalEvent;
    globalThis.CustomEvent = originalCustomEvent;
    globalThis.fetch = originalFetch;
  }
});
