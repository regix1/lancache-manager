import assert from 'node:assert/strict';
import test from 'node:test';
import { reactUrl } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { mountPanel } from './prefill-panel.mjs';
import { MemoryStorage, compileToUrl, compileTree, moduleUrl } from './transpile-module.mjs';

const PANEL = 'src/components/features/prefill/PrefillPanel.tsx';

const makeActiveSession = (id) => ({
  id,
  status: 'Active',
  expiresAt: new Date(Date.now() + 3_600_000).toISOString(),
  loginAttempt: null,
  maxConcurrentRuns: 1
});

/**
 * After a Prefill session ends (or changes to another session) on the same page, the new session
 * must start with no games selected instead of carrying over and submitting the old session's picks.
 */
test('ending a Prefill session and starting a new one clears the previously selected games', async () => {
  const transitions = [
    {
      name: 'end then start new session',
      switchToNext: async (panel) => {
        panel.signalR.session = null;
        panel.signalR.isLoggedIn = false;
        await panel.settle();
        panel.signalR.session = makeActiveSession('session-2');
        panel.signalR.isLoggedIn = true;
        await panel.settle();
      }
    },
    {
      name: 'replace session directly',
      switchToNext: async (panel) => {
        panel.signalR.session = makeActiveSession('session-2');
        await panel.settle();
      }
    }
  ];

  const failures = [];
  for (const transition of transitions) {
    const prefillCalls = [];
    const panel = await mountPanel({
      signalR: {
        session: makeActiveSession('session-1'),
        isLoggedIn: true,
        hubConnection: {
          current: {
            state: 'Connected',
            invoke: async () => ({
              totalDownloadSize: 100,
              apps: [
                { appId: '10', name: 'Portal 2', downloadSize: 50, isUpToDate: false },
                { appId: '20', name: 'Half-Life 2', downloadSize: 50, isUpToDate: false }
              ]
            })
          }
        },
        refreshRuns: async () => undefined
      },
      fetch: async (url) => {
        const text = String(url);
        if (text.endsWith('/prefill')) prefillCalls.push(text);
        return { ok: true, json: async () => ({}) };
      }
    });

    try {
      await panel.propsOf('GameSelectionModal').onSave(['10', '20']);
      await panel.settle();
      assert.deepEqual(
        panel.propsOf('GameSelectionModal').selectedAppIds,
        ['10', '20'],
        `${transition.name}: session-1 saved picks`
      );

      await transition.switchToNext(panel);

      const modalSelection = panel.propsOf('GameSelectionModal').selectedAppIds;
      const commandSelection = panel.propsOf('PrefillCommandButtons').selectedAppIds;
      if (modalSelection.length > 0 || commandSelection.length > 0) {
        failures.push(
          `${transition.name}: session-2 kept old picks (modal=${JSON.stringify(modalSelection)}, commands=${JSON.stringify(commandSelection)})`
        );
      }

      panel.propsOf('PrefillCommandButtons').onCommandClick('prefill');
      await panel.settle();
      const confirmModal = panel
        .drawn()
        .find((element) => element.type?.name === 'ConfirmationModal' && element.props.opened);
      if (confirmModal) {
        confirmModal.props.onConfirm();
        await panel.settle();
      }
      if (prefillCalls.length > 0) {
        failures.push(
          `${transition.name}: session-2 submitted prefill to ${JSON.stringify(prefillCalls)}`
        );
      }
    } finally {
      panel.unmount();
    }
  }

  assert.deepEqual(failures, [], failures.join('\n'));
});

/**
 * When a login-required Prefill session is not signed in, background cache events, database resets,
 * main hub reconnects, and the post-clear reload must not request the library or write
 * "Failed to load game library" to the Activity Log.
 */
test('signed-out Prefill page skips automatic library reloads and logs no library load failure', async () => {
  const triggers = [
    {
      name: 'PrefillCacheChanged',
      fire: (panel) => panel.broadcast('PrefillCacheChanged')
    },
    {
      name: 'DatabaseResetProgress for PrefillCachedApps',
      fire: (panel) =>
        panel.broadcast('DatabaseResetProgress', {
          status: 'failed',
          resetTables: ['PrefillCachedApps']
        })
    },
    {
      name: 'main hub reconnect',
      fire: (panel) => panel.reconnect()
    },
    {
      name: 'post-clear reload',
      fire: async (panel) => {
        await panel.propsOf('GameSelectionModal').onClearAllCache();
        await panel.settle();
      }
    }
  ];

  const failures = [];
  for (const serviceId of ['steam', 'epic', 'xbox']) {
    const cases = serviceId === 'steam' ? triggers : [triggers[0]];
    for (const trigger of cases) {
      const gamesRequests = [];
      const panel = await mountPanel({
        serviceId,
        signalR: {
          session: makeActiveSession('session-1'),
          isLoggedIn: false
        },
        api: {
          clearAllPrefillCache: async () => undefined
        },
        fetch: async (url) => {
          const text = String(url);
          if (text.endsWith('/games')) {
            gamesRequests.push(text);
            throw new Error('Login required');
          }
          return { ok: true, json: async () => ({}) };
        }
      });

      try {
        await trigger.fire(panel);
        const loadFailureLogs = panel.logs.filter(
          (entry) => entry.message === 'prefill.log.failedLoadLibrary'
        );
        if (gamesRequests.length > 0 || loadFailureLogs.length > 0) {
          failures.push(
            `${serviceId} ${trigger.name}: requested ${gamesRequests.length} /games call(s) and logged ${loadFailureLogs.length} failedLoadLibrary line(s)`
          );
        }
      } finally {
        panel.unmount();
      }
    }
  }

  // Signed-in sessions must still reload on PrefillCacheChanged so cached badges stay fresh.
  const signedInRequests = [];
  const signedInPanel = await mountPanel({
    serviceId: 'steam',
    signalR: {
      session: makeActiveSession('session-1'),
      isLoggedIn: true
    },
    api: {
      getPrefillCachedApps: async () => []
    },
    fetch: async (url) => {
      const text = String(url);
      if (text.endsWith('/games')) {
        signedInRequests.push(text);
        return { ok: true, json: async () => [] };
      }
      return { ok: true, json: async () => ({}) };
    }
  });
  try {
    await signedInPanel.broadcast('PrefillCacheChanged');
    assert.equal(
      signedInRequests.length,
      1,
      'signed-in Steam session must still reload /games on PrefillCacheChanged'
    );
  } finally {
    signedInPanel.unmount();
  }

  assert.deepEqual(failures, [], failures.join('\n'));
});

/**
 * Returning to the Prefill page more than 2 seconds later while the same sign-in prompt is still
 * waiting must reopen the auth dialog without writing the prompt's line to the Activity Log again.
 */
test('returning to the Prefill page while a sign-in prompt waits does not duplicate its Activity Log line', async (t) => {
  t.mock.timers.enable({ apis: ['Date'] });
  try {
    const promptCases = [
      { credentialType: 'username', expectedKey: 'prefill.log.credentialsRequired' },
      { credentialType: 'password', expectedKey: 'prefill.log.credentialsRequired' },
      { credentialType: '2fa', expectedKey: 'prefill.log.twoFactorRequired' },
      { credentialType: 'steamguard', expectedKey: 'prefill.log.steamGuardRequired' },
      {
        credentialType: 'device-confirmation',
        expectedKey: 'prefill.log.deviceConfirmationRequired'
      },
      { credentialType: 'authorization-url', expectedKey: 'prefill.log.authorizationUrlRequired' }
    ];

    const previousWindow = globalThis.window;
    const previousSessionStorage = globalThis.sessionStorage;
    const previousLocalStorage = globalThis.localStorage;
    globalThis.window = {
      addEventListener: () => undefined,
      removeEventListener: () => undefined
    };
    globalThis.sessionStorage = new MemoryStorage();
    globalThis.localStorage = new MemoryStorage();

    try {
      const storeUrl = await compileTree(
        '../src/components/features/management/schedules/scheduled-prefill/persistentLoginStore.ts',
        {
          react: reactUrl,
          '@services/api.service': moduleUrl('export default {};'),
          '@utils/storage': await compileToUrl('../src/utils/storage.ts')
        }
      );
      const loginStore = await import(storeUrl);
      // Reuse the shared stub helper to forward only the login store exports PrefillPanel imports.
      const loginStoreBindings = Object.fromEntries(
        Object.entries(
          withStubs(PANEL, {}, (local) =>
            Object.hasOwn(loginStore, local) ? loginStore[local] : undefined
          )
        ).filter(([, value]) => value !== undefined)
      );

      const failures = [];
      for (const [index, promptCase] of promptCases.entries()) {
        const sessionId = `session-prompt-${index + 1}`;
        const loginKey = `Steam:${sessionId}`;
        const challengeId = `challenge-${promptCase.credentialType}-${index + 1}`;
        const operationId = `op-${promptCase.credentialType}-${index + 1}`;
        const nowIso = new Date().toISOString();
        const expiresIso = new Date(Date.now() + 300_000).toISOString();

        loginStore.updatePersistentLoginState(loginKey, (current) => ({
          ...current,
          loading: true,
          dismissed: false,
          sessionId,
          loginAttempt: 1,
          pendingChallenge: {
            type: 'credential-challenge',
            challengeId,
            operationId,
            credentialType: promptCase.credentialType,
            serverPublicKey: '',
            createdAt: nowIso,
            expiresAt: expiresIso,
            loginAttempt: 1
          }
        }));

        const logs = [];
        const recent = new Map();
        const context = {
          logEntries: logs,
          addLog: (type, message) => {
            const logKey = `${type}:${message}`;
            const now = Date.now();
            const lastSeen = recent.get(logKey);
            if (lastSeen !== undefined && now - lastSeen < 2000) return;
            recent.set(logKey, now);
            logs.push({ type, message });
          },
          clearLogs: () => undefined,
          runCompletions: [],
          isRunCompletionDismissed: () => false,
          clearAllPrefillStorage: () => undefined
        };

        const panel = await mountPanel({
          serviceId: 'steam',
          signalR: {
            session: makeActiveSession(sessionId),
            isLoggedIn: false
          },
          bindings: {
            ...loginStoreBindings,
            usePrefillContext: () => context
          }
        });

        try {
          const authLines = () =>
            logs.filter(
              (entry) => entry.type === 'auth' && entry.message.startsWith(promptCase.expectedKey)
            );
          assert.equal(
            authLines().length,
            1,
            `${promptCase.credentialType}: first visit should log once`
          );
          assert.equal(
            panel.propsOf('SteamAuthModal').opened,
            true,
            `${promptCase.credentialType}: first visit opens the auth dialog`
          );

          // Advance past PrefillContext's 2000ms dedupe window before coming back to the page.
          t.mock.timers.tick(3000);
          await panel.revisit();

          if (authLines().length !== 1) {
            failures.push(
              `${promptCase.credentialType}: returning after 3s logged ${promptCase.expectedKey} ${authLines().length} times, expected 1`
            );
          }
          if (!panel.propsOf('SteamAuthModal').opened) {
            failures.push(
              `${promptCase.credentialType}: returning while prompt waits did not reopen SteamAuthModal`
            );
          }
        } finally {
          panel.unmount();
          loginStore.resetPersistentLoginState(loginKey);
        }
      }

      assert.deepEqual(failures, [], failures.join('\n'));
    } finally {
      globalThis.window = previousWindow;
      globalThis.sessionStorage = previousSessionStorage;
      globalThis.localStorage = previousLocalStorage;
    }
  } finally {
    t.mock.timers.reset();
  }
});
