import assert from 'node:assert/strict';
import test from 'node:test';
import { startWizard } from './log-processing-step.mjs';

/**
 * The setup wizard's log step opens while a log position reset holds the processor; the processing
 * status says processing but names no pass. When the reset ends the status says idle. No pass of
 * this step ran, so the step must not say processing ended while the page was away; it shows its
 * idle controls.
 */

test('opening during a log position reset shows idle controls when the reset ends', async () => {
  const wizard = await startWizard({ processing: true, operationId: null });
  try {
    wizard.server.processing = false;
    await wizard.advanceTo(40);

    const view = wizard.view();
    assert.ok(
      !view.texts.includes('initialization.logProcessing.outcomeUnknown'),
      `the step must not report an unknown outcome (lines drawn: ${JSON.stringify(view.texts)})`
    );
    assert.equal(view.processAllButton, true, 'the step shows its idle controls after the reset');
    assert.deepEqual(wizard.server.asked, [], 'the step read no run, since no pass was named');
  } finally {
    wizard.dispose();
  }
});
