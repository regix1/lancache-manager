import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { signedInAnswer } from './auth-provider-window.mjs';
import { eventHub, hookStore, turn } from './component-hooks.mjs';
import { inert as stub, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * When a GuestPrefillPermissionChanged push updates guest prefill access while a GET /api/auth/status
 * read is already in flight, the older status answer must not overwrite the pushed permission.
 */

const AUTH_CONTEXT = 'src/contexts/AuthContext.tsx';
const AUTH_STATE_CHANGED = 'auth-state-changed';
const AUTH_SESSION_UPDATED = 'auth-session-updated';

const guestStatusAnswer = (steamPrefillEnabled) => ({
  ...signedInAnswer('guest-session', true),
  sessionType: 'guest',
  accountId: null,
  prefillEnabled: steamPrefillEnabled,
  steamPrefillEnabled,
  steamPrefillExpiresAt: null
});

test('GuestPrefillPermissionChanged is not overwritten by an overlapping older auth status read', async () => {
  const hub = eventHub();
  globalThis.window = {
    addEventListener: () => undefined,
    removeEventListener: () => undefined,
    dispatchEvent: () => true
  };
  globalThis.Event = class {
    constructor(type) {
      this.type = type;
    }
  };

  const statusReads = [];
  const authService = {
    checkAuth: () =>
      new Promise((resolve) => {
        statusReads.push({ answer: resolve });
      }),
    login: async () => ({ success: false }),
    startGuestSession: async () => ({ success: false }),
    logout: async () => undefined
  };

  const { hooks, draw } = hookStore();
  const AuthState = make(AUTH_CONTEXT, 'AuthProvider', {
    ...withStubs(AUTH_CONTEXT, {}),
    React: { ...React, ...hooks },
    ...hooks,
    authService,
    isAccountHolder: (sessionType) => sessionType === 'admin' || sessionType === 'user',
    useSignalR: () => ({
      on: hub.on,
      off: hub.off,
      invoke: async () => undefined,
      isConnected: false
    }),
    AuthContext: { Provider: stub('AuthContext') },
    APP_EVENTS: { AUTH_STATE_CHANGED, AUTH_SESSION_UPDATED },
    BroadcastChannel: class {
      postMessage = () => undefined;
      close = () => undefined;
    }
  });

  const auth = () => draw(() => AuthState({ children: null })).props.value;

  // Initial mount: guest signed in with Steam prefill disabled.
  auth();
  await turn();
  statusReads.shift().answer(guestStatusAnswer(false));
  await turn();
  await turn();
  assert.equal(auth().steamPrefillEnabled, false);

  // Start an overlapping GET /api/auth/status read.
  const refreshPromise = auth().refreshAuth();
  await turn();
  assert.equal(statusReads.length, 1);

  // Server pushes GuestPrefillPermissionChanged granting Steam prefill while the read is in flight.
  hub.deliver('GuestPrefillPermissionChanged', {
    sessionId: 'guest-session',
    enabled: true,
    prefillExpiresAt: new Date(Date.now() + 60 * 60 * 1000).toISOString(),
    service: 'steam'
  });
  await turn();
  assert.equal(auth().steamPrefillEnabled, true);

  // Now the older status read resolves with the pre-change value (false).
  statusReads.shift().answer(guestStatusAnswer(false));
  await refreshPromise;
  await turn();

  assert.equal(
    auth().steamPrefillEnabled,
    true,
    'older in-flight auth status read overwrote GuestPrefillPermissionChanged back to false'
  );
});
