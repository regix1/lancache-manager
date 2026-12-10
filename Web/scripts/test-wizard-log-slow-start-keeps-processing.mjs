import assert from 'node:assert/strict';
import test from 'node:test';
import { startWizard } from './log-processing-step.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * The setup wizard's log step: the person clicks Process All while another job holds the log step,
 * so the server takes more than 30 seconds to answer the start, and the processing status says
 * idle meanwhile. The step has no pass of its own yet, so nothing has ended: it must keep showing
 * the pass as running, offer no second Process All, and never say "Processing ended while this
 * page was away". Both orders of the watchdog's 30 second check and the start's answer are run.
 */

const UNKNOWN_OUTCOME = 'initialization.logProcessing.outcomeUnknown';
const QUEUED_PASS = 'op-queued';

for (const order of ordersOf(['watchdog', 'start'])) {
  test(`a start answered after the watchdog's quiet limit keeps the pass running (${order.join(' then ')})`, async () => {
    const wizard = await startWizard({ processing: false });
    try {
      const start = Promise.withResolvers();
      wizard.server.startAnswer = start.promise;
      // The pass waits behind the other job, so its own run reads as queued.
      wizard.server.runs.set(QUEUED_PASS, { status: 'queued', endedAt: 0 });
      await wizard.processAll();
      assert.equal(wizard.view().spinner, true, 'the click shows the pass as running');

      // Seconds since the click. The start's answer takes one more second to arrive, which no
      // watchdog tick falls on.
      let seconds = 0;
      for (const step of order) {
        if (step === 'watchdog') {
          seconds += 35;
        } else {
          start.resolve({ operationId: QUEUED_PASS, status: 'queued' });
          seconds += 1;
        }
        await wizard.advanceTo(seconds);
      }

      const shown = wizard.view();
      assert.ok(
        !shown.texts.includes(UNKNOWN_OUTCOME),
        `the step says processing ended while the page was away, though its pass has not ended: ${JSON.stringify(shown.texts)}`
      );
      assert.equal(shown.spinner, true, 'the step stopped showing its pass as running');
      assert.equal(
        shown.processAllButton,
        false,
        'the step offers Process All again while its pass waits to start'
      );
    } finally {
      wizard.dispose();
    }
  });
}
