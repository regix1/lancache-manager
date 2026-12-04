import assert from 'node:assert/strict';
import test from 'node:test';
import { turn } from './component-hooks.mjs';
import { ApiError, createDialogHarness, namedGame } from './count-dialog-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * A Count in background request belongs to the dialog that sent it. When it fails after that
 * dialog closed and the next Remove dialog opened, the next dialog must not show its failure or
 * the file count of the earlier dialog's count.
 *
 * Each case runs the shipped count effect, background handler and remove dialog of the game and
 * the service removal against controlled mocks.
 */

const DIALOGS = ['game', 'service'];

/** The row the second dialog opens on: another game, or another service. */
const NEXT_ROW = {
  game: { ...namedGame, game_name: 'League of Legends' },
  service: { service_name: 'blizzard', cache_files_found: 3, total_size_bytes: 300 }
};

/**
 * The ways the background request fails: a server error, and the answer that the count already
 * ended, which makes the handler read the count's result.
 */
const FAILURES = {
  serverError: () =>
    new ApiError({
      status: 500,
      kind: 'http',
      body: { error: 'Server error' },
      message: 'Server error'
    }),
  countNotRunning: () =>
    new ApiError({
      status: 409,
      kind: 'http',
      body: { stageKey: 'errors.cache.countNotRunning' },
      message: 'errors.cache.countNotRunning'
    })
};

/** The target slot a dialog's close clears: the game row or the service row. */
const targetOf = (harness, dialog) =>
  dialog === 'service' ? harness.state.service : harness.state.game;

/** Every order of the three steps in which the first dialog closes before the next one opens. */
const ORDERS = ordersOf(['fail', 'close', 'open']).filter(
  (order) => order.indexOf('close') < order.indexOf('open')
);

test('a failed Count in background request never shows in the Remove dialog opened after its own closed, in every order', async () => {
  assert.ok(ORDERS.length > 0);
  const broken = [];
  for (const dialog of DIALOGS) {
    for (const [failureName, failure] of Object.entries(FAILURES)) {
      for (const order of ORDERS) {
        const post = deferred();
        let starts = 0;
        // The first dialog's count walks until its background request fails; the 409 answer says it
        // has ended by then, with its own file total.
        let firstCountEnded = false;
        const start = () => {
          starts += 1;
          return Promise.resolve({ operationId: `count-${starts}`, status: 'running' });
        };
        const api = {
          startNamedGameCacheFileCount: start,
          startServiceCacheFileCount: start,
          getCacheFileCountStatus: (operationId) =>
            Promise.resolve(
              operationId === 'count-1' && firstCountEnded
                ? { operationId, isProcessing: false, cacheFilesFound: 111, bytesFound: 999 }
                : {
                    operationId,
                    isProcessing: true,
                    stageKey:
                      dialog === 'service'
                        ? 'signalr.serviceRemove.cache.sweeping'
                        : 'signalr.gameRemove.cache.sweeping'
                  }
            ),
          keepCacheFileCountInBackground: () => post.promise,
          stopCacheFileCount: () => Promise.resolve()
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
          let nextOpen = false;
          const steps = {
            fail: async () => {
              firstCountEnded = failureName === 'countNotRunning';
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
              nextOpen = true;
            }
          };
          for (const step of order) {
            await steps[step]();
            await turn();
            await turn();
          }
          assert.ok(nextOpen);

          const shown = harness.modalProps();
          if (shown.error != null || shown.fileCount != null) {
            broken.push(
              `${dialog} dialog, ${failureName}, ${order.join(' then ')}: the next dialog shows ` +
                `error ${JSON.stringify(shown.error ?? null)} and file count ${JSON.stringify(shown.fileCount ?? null)}`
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
    'A Remove dialog showed the failure or the file count of a background request sent by the dialog closed before it'
  );
});
