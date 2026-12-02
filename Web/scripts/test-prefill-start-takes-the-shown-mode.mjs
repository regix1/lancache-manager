import assert from 'node:assert/strict';
import test from 'node:test';
import { mountPanel } from './prefill-panel.mjs';

/**
 * An admin switches Steam's download mode on the Prefill page and clicks Prefill. The mode's save
 * can still be out when the Start is sent, so the server still stores the old mode. The run has to
 * start in the mode the control shows, whether the save answered before the click or not. The
 * server runs a Start in the mode the Start names, and in its stored mode when the Start names none.
 */

const ORDERS = ['the save answers before the click', 'the click comes before the save answers'];

test('a Prefill started right after a mode switch runs in the mode the control shows', async () => {
  const wrong = [];
  for (const order of ORDERS) {
    // A live session on a connected hub, so the page sends the Start.
    const page = await mountPanel({
      stored: { mode: 'full' },
      signalR: {
        session: { id: 'session-1', status: 'Active', loginAttempt: null, maxConcurrentRuns: 1 },
        hubConnection: { current: {} }
      }
    });
    page.propsOf('PrefillCommandButtons').onModeChange('incremental');
    await page.settle();
    const shown = page.propsOf('PrefillCommandButtons').mode;
    if (order === ORDERS[0]) await page.answer(page.server.pending[0]);
    page.propsOf('PrefillCommandButtons').onCommandClick('prefill-all');
    await page.settle();
    page.propsOf('ConfirmationModal').onConfirm();
    await page.settle();
    // A page that holds the Start until the save answers sends it once the save is answered.
    for (const save of [...page.server.pending]) await page.answer(save);
    const start = page.server.requests.find((request) => request.body?.all === true);
    if (!start) {
      wrong.push(`${order}: no Start was sent`);
    } else {
      const runsIn = 'mode' in start.body ? start.body.mode : start.stored.mode;
      if (runsIn !== shown)
        wrong.push(
          `${order}: the control shows ${shown}, and the Start runs in ${runsIn}: it sent ` +
            `${JSON.stringify(start.body)} while the server stored ${start.stored.mode}`
        );
    }
    page.unmount();
  }
  assert.deepEqual(
    wrong,
    [],
    `a Prefill ran in a mode the control did not show: ${wrong.join('; ')}`
  );
});
