import assert from 'node:assert/strict';
import test from 'node:test';
import { turn } from './component-hooks.mjs';
import { createDialogHarness } from './count-dialog-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * A removal dialog's count can be sent to the background whenever it is walking the cache: also
 * when it first waited in the queue, and also when the dialog closes before the server has
 * answered the background request.
 *
 * Each case runs the shipped count effect, background handler and remove dialog of the game and
 * the service removal against controlled mocks.
 */

const DIALOGS = ['game', 'service'];

const sweepingKey = (dialog) =>
  dialog === 'service'
    ? 'signalr.serviceRemove.cache.sweeping'
    : 'signalr.gameRemove.cache.sweeping';

/** The target slot a dialog's close clears: the game row or the service row. */
const targetOf = (harness, dialog) =>
  dialog === 'service' ? harness.state.service : harness.state.game;

test('a count that started queued offers Count in background once the queue starts it, and sending it there keeps it running', async () => {
  const broken = [];
  for (const dialog of DIALOGS) {
    const backgrounds = [];
    const cancels = [];
    const start = () => Promise.resolve({ operationId: 'count-queued-1', status: 'waiting' });
    const api = {
      startNamedGameCacheFileCount: start,
      startServiceCacheFileCount: start,
      // The queue has started the count: the server answers its walk's progress.
      getCacheFileCountStatus: (operationId) =>
        Promise.resolve({
          operationId,
          isProcessing: true,
          percentComplete: 12,
          stageKey: sweepingKey(dialog),
          context: { count: 40 }
        }),
      keepCacheFileCountInBackground: (operationId) => {
        backgrounds.push(operationId);
        return Promise.resolve();
      },
      stopCacheFileCount: (operationId) => {
        cancels.push(operationId);
        return Promise.resolve();
      }
    };

    const harness = createDialogHarness(api, { dialog });
    const cleanup = harness.open();
    let closed = false;
    try {
      await turn();
      await turn();

      const [secondary] = harness.renderFooterButtons();
      if (
        typeof harness.modalProps().onBackground !== 'function' ||
        /\binvisible\b/.test(secondary)
      ) {
        broken.push(`${dialog} dialog shows no Count in background while its promoted count walks`);
        continue;
      }

      await harness.clickBackground();
      if (targetOf(harness, dialog).value === null) {
        cleanup();
        closed = true;
      }
      await turn();
      if (backgrounds.join() !== 'count-queued-1' || cancels.length > 0) {
        broken.push(
          `${dialog} dialog sent background ${JSON.stringify(backgrounds)} and cancel ${JSON.stringify(cancels)}`
        );
      }
    } finally {
      if (!closed) cleanup();
    }
  }

  assert.deepEqual(
    broken,
    [],
    'A count that started queued must offer Count in background once it runs, and keep running after it'
  );
});

test('closing the dialog while the Count in background request is in flight never cancels the count, in every order', async () => {
  const broken = [];
  for (const dialog of DIALOGS) {
    for (const order of ordersOf(['answer', 'close'])) {
      const post = deferred();
      const cancels = [];
      const start = () => Promise.resolve({ operationId: 'count-bg-1', status: 'running' });
      const api = {
        startNamedGameCacheFileCount: start,
        startServiceCacheFileCount: start,
        getCacheFileCountStatus: (operationId) =>
          Promise.resolve({ operationId, isProcessing: true, stageKey: sweepingKey(dialog) }),
        keepCacheFileCountInBackground: () => post.promise,
        stopCacheFileCount: (operationId) => {
          cancels.push(operationId);
          return Promise.resolve();
        }
      };

      const harness = createDialogHarness(api, { dialog });
      const cleanup = harness.open();
      let closed = false;
      // React runs the count effect's cleanup once the dialog's target clears.
      const rerunWhenClosed = () => {
        if (!closed && targetOf(harness, dialog).value === null) {
          closed = true;
          cleanup();
        }
      };

      try {
        await turn();
        await turn();
        assert.equal(
          typeof harness.modalProps().onBackground,
          'function',
          `${dialog} dialog offers Count in background while its count runs`
        );

        const click = harness.clickBackground();
        const steps = {
          // The server keeps the count in the background and answers 204.
          answer: async () => {
            post.resolve();
            await click;
          },
          // Cancel, X, Escape and the backdrop all close through the dialog's onClose.
          close: async () => {
            if (targetOf(harness, dialog).value !== null) {
              harness.modalProps().onClose();
            }
          }
        };
        for (const step of order) {
          await steps[step]();
          rerunWhenClosed();
          await turn();
        }

        if (cancels.length > 0) {
          broken.push(
            `${dialog} dialog, ${order.join(' then ')}: canceled ${JSON.stringify(cancels)}`
          );
        }
      } finally {
        if (!closed) cleanup();
      }
    }
  }

  assert.deepEqual(
    broken,
    [],
    'Closing the dialog canceled a count the server keeps in the background'
  );
});
