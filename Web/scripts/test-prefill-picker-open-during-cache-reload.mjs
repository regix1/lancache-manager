import assert from 'node:assert/strict';
import test from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import { abortableHold, mountPanel } from './prefill-panel.mjs';
import { failedReset } from './reset-readers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * The prefill page re-reads its library and cached badges on its own when the cached games may
 * have changed: a PrefillCacheChanged broadcast, a database reset of the prefill cache tables that
 * failed, and the main hub coming back after a drop. When the person opens the game picker while
 * that re-read runs, the picker must show the badges the server holds now, not the snapshot from
 * before the change.
 */

const LIBRARY = [
  { appId: '10', name: 'Portal 2' },
  { appId: '20', name: 'Half-Life 2' }
];

const [[, FAILED_PREFILL_RESET]] = failedReset(['PrefillCachedApps']);

const RELOADS = {
  'PrefillCacheChanged broadcast': (panel) => panel.broadcast('PrefillCacheChanged'),
  'failed reset of the prefill cache tables': (panel) =>
    panel.broadcast('DatabaseResetProgress', FAILED_PREFILL_RESET),
  'main hub reconnect': (panel) => panel.reconnect()
};

test('opening the game picker during a cache re-read shows the new cached badges', async () => {
  const wrong = [];

  for (const [reload, start] of Object.entries(RELOADS)) {
    for (const order of ordersOf(['answerReload', 'openPicker'])) {
      // What the server reports as cached: Portal 2 at first, then Half-Life 2 finishes too.
      let cachedOnServer = [{ appId: '10' }];
      let cachedReads = 0;
      let heldReload = null;
      const reloadHeld = deferred();
      const panel = await mountPanel({
        signalR: {
          session: {
            id: 'session-1',
            status: 'Active',
            expiresAt: new Date(Date.now() + 3600000).toISOString(),
            loginAttempt: null,
            maxConcurrentRuns: 1
          },
          hubConnection: { current: { invoke: async () => undefined } }
        },
        fetch: async (url) => {
          if (String(url).endsWith('/games')) {
            return { ok: true, json: async () => LIBRARY };
          }
          return { ok: true, json: async () => ({}) };
        },
        api: {
          getPrefillCachedApps: (_serviceId, signal) => {
            cachedReads += 1;
            // The second read is the re-read the change starts; the test holds it.
            if (cachedReads === 2) {
              heldReload = abortableHold(signal);
              reloadHeld.resolve();
              return heldReload.promise;
            }
            return Promise.resolve(structuredClone(cachedOnServer));
          },
          getPrefillCacheStatus: () => Promise.resolve({ outdatedAppIds: [], unknownAppIds: [] })
        }
      });

      try {
        // The picker was opened and closed once, so the page holds a snapshot with Portal 2 cached.
        await panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
        await panel.settle();
        assert.deepEqual(panel.propsOf('GameSelectionModal').cachedAppIds, ['10']);
        panel.propsOf('GameSelectionModal').onClose();
        await panel.settle();
        assert.equal(panel.propsOf('GameSelectionModal').opened, false, 'the picker closed');

        cachedOnServer = [{ appId: '10' }, { appId: '20' }];
        await start(panel);
        await reloadHeld.promise;
        await panel.settle();

        for (const step of order) {
          if (step === 'answerReload') {
            heldReload.resolve(structuredClone(cachedOnServer));
          } else {
            await panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
          }
          await panel.settle();
        }

        const picker = panel.propsOf('GameSelectionModal');
        const shown = [...picker.cachedAppIds].sort();
        if (!picker.opened || JSON.stringify(shown) !== JSON.stringify(['10', '20'])) {
          wrong.push(
            `${reload}, ${order.join(' -> ')}: the picker (opened: ${picker.opened}) shows cached ${JSON.stringify(shown)}`
          );
        }
      } finally {
        panel.unmount();
      }
    }
  }

  assert.deepEqual(
    wrong,
    [],
    `after a cache re-read, Half-Life 2 must show as cached in the opened picker, but: ${wrong.join('; ')}`
  );
});
