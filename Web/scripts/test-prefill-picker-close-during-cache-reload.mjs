import assert from 'node:assert/strict';
import test from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import { abortableHold, mountPanel } from './prefill-panel.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * A game finishing anywhere sends PrefillCacheChanged, and the open game picker reloads its library
 * and cached badges. When the person closes the picker while that reload runs and opens it again
 * soon after, the picker must show the badges of the reload, not the snapshot from before it.
 */

const LIBRARY = [
  { appId: '10', name: 'Portal 2' },
  { appId: '20', name: 'Half-Life 2' }
];

test('closing the game picker during a cache-change reload still shows the new cached badges when it opens again', async () => {
  const wrong = [];

  for (const order of ordersOf(['answerReload', 'closePicker'])) {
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
          // The second read is the reload PrefillCacheChanged starts; the test holds it.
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
      await panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
      await panel.settle();
      assert.equal(panel.propsOf('GameSelectionModal').opened, true, 'the picker opened');
      assert.deepEqual(panel.propsOf('GameSelectionModal').cachedAppIds, ['10']);

      cachedOnServer = [{ appId: '10' }, { appId: '20' }];
      await panel.broadcast('PrefillCacheChanged');
      await reloadHeld.promise;
      await panel.settle();

      for (const step of order) {
        if (step === 'answerReload') {
          heldReload.resolve(structuredClone(cachedOnServer));
        } else {
          panel.propsOf('GameSelectionModal').onClose();
        }
        await panel.settle();
      }

      await panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
      await panel.settle();
      const reopened = panel.propsOf('GameSelectionModal');
      const shown = [...reopened.cachedAppIds].sort();
      if (!reopened.opened || JSON.stringify(shown) !== JSON.stringify(['10', '20'])) {
        wrong.push(
          `${order.join(' -> ')}: the reopened picker (opened: ${reopened.opened}) shows cached ${JSON.stringify(shown)}`
        );
      }
    } finally {
      panel.unmount();
    }
  }

  assert.deepEqual(
    wrong,
    [],
    `after the cache-change reload, Half-Life 2 must show as cached when the picker opens again, but: ${wrong.join('; ')}`
  );
});
