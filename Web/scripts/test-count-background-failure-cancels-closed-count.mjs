import assert from 'node:assert/strict';
import test from 'node:test';
import { turn } from './component-hooks.mjs';
import { ApiError, createDialogHarness, namedGame } from './count-dialog-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * A dialog that closes while its Count in background request is out leaves its count to the
 * server. When that request fails, the count was never kept, so the dialog code must cancel it:
 * otherwise it walks the cache, holding back removals, until the server's unpolled watch ends it.
 *
 * Each case runs the shipped count effect, background handler and remove dialog of the game and
 * the service removal against controlled mocks.
 */

const DIALOGS = ['game', 'service'];

/** The row the next dialog opens on: another game, or another service. */
const NEXT_ROW = {
  game: { ...namedGame, game_name: 'League of Legends' },
  service: { service_name: 'blizzard', cache_files_found: 3, total_size_bytes: 300 }
};

/** The ways the background request fails without the server keeping the count. */
const FAILURES = {
  serverError: () =>
    new ApiError({
      status: 500,
      kind: 'http',
      body: { error: 'Server error' },
      message: 'Server error'
    }),
  networkDrop: () => new ApiError({ status: 0, kind: 'network', message: 'Failed to fetch' })
};

/** The target slot a dialog's close clears: the game row or the service row. */
const targetOf = (harness, dialog) =>
  dialog === 'service' ? harness.state.service : harness.state.game;

/**
 * Every order of the failure and the close, with and without the next dialog opening after the
 * close.
 */
const ORDERS = [
  ...ordersOf(['fail', 'close']),
  ...ordersOf(['fail', 'close', 'open']).filter(
    (order) => order.indexOf('close') < order.indexOf('open')
  )
];

test('a closed dialog whose Count in background request failed cancels its count, in every order', async () => {
  assert.ok(ORDERS.length > 0);
  const broken = [];
  for (const dialog of DIALOGS) {
    for (const [failureName, failure] of Object.entries(FAILURES)) {
      for (const order of ORDERS) {
        const post = deferred();
        const cancels = [];
        let starts = 0;
        const start = () => {
          starts += 1;
          return Promise.resolve({ operationId: `count-${starts}`, status: 'running' });
        };
        const api = {
          startNamedGameCacheFileCount: start,
          startServiceCacheFileCount: start,
          getCacheFileCountStatus: (operationId) =>
            Promise.resolve({
              operationId,
              isProcessing: true,
              stageKey:
                dialog === 'service'
                  ? 'signalr.serviceRemove.cache.sweeping'
                  : 'signalr.gameRemove.cache.sweeping'
            }),
          keepCacheFileCountInBackground: () => post.promise,
          stopCacheFileCount: (operationId) => {
            cancels.push(operationId);
            return Promise.resolve();
          }
        };

        const harness = createDialogHarness(api, { dialog });
        const cleanups = [harness.open()];
        try {
          await turn();
          await turn();
          assert.equal(
            harness.state.backgroundableId.value,
            'count-1',
            `${dialog} dialog offers Count in background while its count runs`
          );

          const click = harness.clickBackground();
          const steps = {
            fail: async () => {
              post.reject(failure());
              await click;
            },
            // Cancel, X, Escape and the backdrop all close through the dialog's onClose; React then
            // runs the count effect's cleanup.
            close: async () => {
              harness.modalProps().onClose();
              cleanups.shift()();
            },
            // Remove on the next row clears the shown error and opens that row's dialog.
            open: async () => {
              harness.state.removalError.set(null);
              targetOf(harness, dialog).set(NEXT_ROW[dialog]);
              cleanups.push(harness.open());
            }
          };
          for (const step of order) {
            await steps[step]();
            await turn();
            await turn();
          }

          const nextOpen = order.includes('open');
          if (!cancels.includes('count-1') || (nextOpen && cancels.includes('count-2'))) {
            broken.push(
              `${dialog} dialog, ${failureName}, ${order.join(' then ')}: canceled ${JSON.stringify(cancels)}`
            );
          }
        } finally {
          for (const cleanup of cleanups) cleanup();
        }
      }
    }
  }

  assert.deepEqual(
    broken,
    [],
    'A count whose Count in background request failed after its dialog closed was left running with nobody to stop it'
  );
});
