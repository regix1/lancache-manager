import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { mountImageCache, OPERATION } from './reset-readers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * When a page loads while a database reset (`OPERATION`) is already running, the completed
 * `DatabaseResetProgress` push and the mount `GET /api/database/reset-status` (`isProcessing: true`,
 * `operationId: OPERATION`) can arrive in either order. In both orders, that reset's completion must
 * bump `imageCacheVersion` once, and a later unrelated reset (`LATER_RESET`) that cleared no
 * `GameImages` table must NOT bump `imageCacheVersion` again.
 */

const LATER_RESET = '9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d';

const completedEvent = (operationId) => ({
  operationId,
  isProcessing: false,
  percentComplete: 100,
  status: 'completed',
  stageKey: 'signalr.dbReset.complete',
  context: {},
  resetTables: null
});

test('a running reset bumps imageCacheVersion once and leaves no stale clear flag for a later reset in every arrival order', async () => {
  const wrong = [];

  for (const order of ordersOf(['completedPush', 'statusAnswer'])) {
    const page = mountImageCache();
    assert.equal(page.version(), 0);

    for (const step of order) {
      if (step === 'completedPush') {
        page.socket.deliver('DatabaseResetProgress', completedEvent(OPERATION));
      } else {
        page.resetStatus.resolve({
          ok: true,
          json: async () => ({ isProcessing: true, operationId: OPERATION })
        });
      }
      await turns(4);
    }

    const afterRunningReset = page.version();
    if (afterRunningReset !== 1) {
      wrong.push(
        `${order.join(' -> ')}: after reset ${OPERATION} completed and reset-status answered, imageCacheVersion=${afterRunningReset} (expected 1)`
      );
    }

    // Later unrelated reset that did NOT clear GameImages finishes.
    page.socket.deliver('DatabaseResetProgress', completedEvent(LATER_RESET));
    await turns(4);
    const afterUnrelatedReset = page.version();
    if (afterUnrelatedReset !== 1) {
      wrong.push(
        `${order.join(' -> ')}: unrelated reset ${LATER_RESET} without GameImages bumped imageCacheVersion to ${afterUnrelatedReset} (expected 1)`
      );
    }
  }

  assert.deepEqual(
    wrong,
    [],
    `completed DatabaseResetProgress racing mount reset-status missed the active reset or armed gameImagesCleared for a later reset: ${wrong.join('; ')}`
  );
});
