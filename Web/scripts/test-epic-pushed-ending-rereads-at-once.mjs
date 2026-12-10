import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import { epicEnding } from './sign-in-ending.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * The Epic sign-in dialog lost its code's answer and waits for the attempt's ending. The server
 * saves the sign-in and announces the attempt's end; on that push the dialog reads its status (A)
 * and makes its final ending read (B), which fails. The push already said the attempt is over, so
 * the dialog must not leave "the sign-in attempt expired" on screen for the rest of the attempt's
 * window: with no time passing, it shows what the server holds, a saved sign-in. Both orders of the
 * two answers are run.
 */

for (const order of ordersOf(['A', 'B'])) {
  test(`a pushed Epic ending whose final read fails shows the saved sign-in without waiting for the window (${order.join(', ')})`, async (t) => {
    const wrong = await quietConsole(() => epicEnding(t, order, 0));
    t.mock.timers.reset();
    assert.equal(wrong, null, wrong);
  });
}
