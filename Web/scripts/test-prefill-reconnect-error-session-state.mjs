import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * When the prefill hub reconnects and GetMySessions returns the held session in Failed state,
 * the hook must update isLoggedIn and clear/rehydrate active runs instead of leaving the page
 * showing Signed in.
 */

const PREFILL_HOOK = 'src/components/features/prefill/hooks/usePrefillSignalR.ts';

const ACTIVE_SESSION = {
  id: 'held-session',
  status: 'Active',
  authState: 'Authenticated',
  containerName: 'steam-prefill',
  expiresAt: new Date(Date.now() + 3_600_000).toISOString()
};

const ERROR_SESSION = {
  ...ACTIVE_SESSION,
  status: 'Failed',
  authState: 'NotAuthenticated'
};

test('reconnect returning held session in Failed state clears isLoggedIn', async () => {
  globalThis.window = {
    addEventListener: () => undefined,
    removeEventListener: () => undefined
  };
  globalThis.document = {
    addEventListener: () => undefined,
    removeEventListener: () => undefined,
    visibilityState: 'visible'
  };
  const store = hookStore();
  let sessionsToReturn = [ACTIVE_SESSION];
  let closeCallback = null;
  const scheduled = [];
  const origSetTimeout = globalThis.setTimeout;
  const origClearTimeout = globalThis.clearTimeout;
  globalThis.setTimeout = (fn) => {
    const id = scheduled.length + 1;
    scheduled.push({ id, fn, cleared: false });
    return id;
  };
  globalThis.clearTimeout = (id) => {
    const entry = scheduled.find((item) => item.id === id);
    if (entry) entry.cleared = true;
  };

  try {
    const hub = {
      state: 'Disconnected',
      start: async () => {
        hub.state = 'Connected';
      },
      stop: async () => {
        hub.state = 'Disconnected';
      },
      invoke: async (method) => {
        if (method === 'GetMySessions') return sessionsToReturn;
        if (method === 'GetPrefillStatus') return { runs: [] };
        return undefined;
      },
      on: () => undefined,
      off: () => undefined,
      onreconnecting: () => undefined,
      onreconnected: () => undefined,
      onclose: (cb) => {
        closeCallback = cb;
      }
    };

    class HubSetup {
      withUrl() {
        return this;
      }
      withAutomaticReconnect() {
        return this;
      }
      configureLogging() {
        return this;
      }
      build() {
        return hub;
      }
    }

    const usePrefillSignalR = make(PREFILL_HOOK, 'usePrefillSignalR', {
      ...withStubs(PREFILL_HOOK, {}),
      React: { ...React, ...store.hooks },
      ...store.hooks,
      HubConnectionBuilder: HubSetup,
      HubConnectionState: { Connected: 'Connected', Disconnected: 'Disconnected' },
      LogLevel: { Information: 2 },
      SIGNALR_BASE: '/hubs',
      STORAGE_KEYS: { PREFILL_SESSION_ID: 'prefill-session' },
      APP_EVENTS: { AUTH_SESSION_UPDATED: 'auth-session-updated' },
      sessionStore: { getItem: () => null, setItem: () => undefined, removeItem: () => undefined },
      i18n: { t: (key) => key },
      getErrorMessage: (error) => error.message,
      formatTimeRemaining: (seconds) => `${seconds} s`,
      prefillServiceConfig: () => ({ serviceNameKey: 'steam', requiresLogin: true }),
      registerPrefillEventHandlers: () => undefined,
      InfiniteBackoffRetryPolicy: class InfiniteBackoffRetryPolicy {},
      useReconnectRefetch: () => undefined,
      useErrorHandler: () => ({ notifyError: () => undefined }),
      canStartPrefill: () => false,
      isPrefillRunActive: () => false,
      mergePrefillRuns: (_current, incoming) => incoming,
      supportsConcurrentPrefill: () => false
    });

    const options = {
      addLog: () => undefined,
      onAuthStateChanged: () => undefined,
      clearAllPrefillStorage: () => undefined
    };
    const page = () => store.draw(() => usePrefillSignalR(options));
    const settle = async () => {
      for (let step = 0; step < 8; step += 1) {
        await turn();
        page();
      }
    };

    // Mount: server returns ACTIVE_SESSION (Authenticated).
    page();
    await settle();
    assert.equal(page().session?.status, 'Active');
    assert.equal(page().isLoggedIn, true);

    // Server closes the connection; while disconnected, the session transitions to Failed.
    sessionsToReturn = [ERROR_SESSION];
    assert.ok(closeCallback, 'expected onclose handler to be registered');
    hub.state = 'Disconnected';
    closeCallback();
    await settle();

    // Fire the scheduled rebuild timer so initializeSession runs again and queries GetMySessions.
    const rebuildTimer = scheduled.find((item) => !item.cleared);
    assert.ok(rebuildTimer, 'expected a rebuild timer after server close');
    rebuildTimer.fn();
    await settle();

    assert.equal(page().session?.status, 'Failed');
    assert.equal(
      page().isLoggedIn,
      false,
      'expected isLoggedIn to become false when reconnect returns held session in Failed state'
    );
  } finally {
    globalThis.setTimeout = origSetTimeout;
    globalThis.clearTimeout = origClearTimeout;
  }
});
