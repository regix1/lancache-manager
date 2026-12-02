import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { mountImageCache, OPERATION } from './reset-readers.mjs';

/**
 * A database reset reports the artwork table cleared before its commit, and the banners read again
 * at the reset's end. A page loaded while the reset runs missed that report, so it asks the server
 * whether a reset is running (`GET /api/database/reset-status`): when one is, that reset's end moves
 * the image version once; when none is, the end of a later reset that reported no artwork clear
 * moves nothing.
 */

/** The end of a reset that sent no cleared report for the artwork table on this page. */
const finished = {
  operationId: OPERATION,
  isProcessing: false,
  percentComplete: 100,
  status: 'completed',
  stageKey: 'signalr.dbReset.completed',
  context: {},
  resetTables: null
};

for (const isProcessing of [true, false]) {
  test(`a reset end after a page load ${isProcessing ? 'during' : 'with no'} reset ${isProcessing ? 'moves the image version once' : 'moves nothing'}`, async () => {
    const page = mountImageCache();
    assert.equal(page.version(), 0);
    page.resetStatus.resolve({ ok: true, json: async () => ({ isProcessing }) });
    await turns(4);

    page.socket.deliver('DatabaseResetProgress', finished);
    assert.equal(page.version(), isProcessing ? 1 : 0);
    page.socket.deliver('DatabaseResetProgress', finished);
    assert.equal(page.version(), isProcessing ? 1 : 0, 'a second reset end moved it again');
  });
}
