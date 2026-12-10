import assert from 'node:assert/strict';
import test from 'node:test';
import { startWizard } from './log-processing-step.mjs';

/**
 * The setup wizard's log step loses the pass's completion event while the laptop sleeps or the network is down. When
 * the page wakes, the step reads how the pass ended. Two answers tell it nothing: the server has dropped the finished
 * pass and its kept ending has also expired, or the step never learned the pass's id and has no run to read. Either
 * way the step must still say how processing ended, or say it cannot tell and offer a way on. Going back to its idle
 * controls with neither leaves the person thinking the import never finished.
 */

/** The lines a step that never started a pass draws, which say nothing about a pass. */
const neverStartedLines = async () => {
  const neverStarted = await startWizard({ processing: false });
  const lines = neverStarted.view().texts;
  neverStarted.dispose();
  return lines;
};

/** Fails when the step shows neither Continue nor any line a never-started step lacks. */
const assertNotSilentIdle = (wizard, idleLines, read) => {
  const view = wizard.view();
  const outcome = view.texts.filter((text) => !idleLines.includes(text));
  assert.ok(
    view.continueButton || outcome.length > 0,
    `after ${read} the step shows ${
      view.processAllButton ? 'its idle controls' : 'no outcome'
    } with no completion and no message (lines drawn: ${JSON.stringify(view.texts)})`
  );
};

test('a pass forgotten by the server while the page slept does not leave the step silently idle', async () => {
  const idleLines = await neverStartedLines();
  const wizard = await startWizard({});
  assert.equal(wizard.view().spinner, true, 'the step shows its pass running before the sleep');

  // The pass finished more than 5 minutes 10 seconds before the step's first read after the sleep: the server reaped
  // it 10 seconds after its end and stopped answering its ending 5 minutes after that.
  wizard.server.processing = false;
  wizard.server.runs.set('op', { status: 'completed', endedAt: -310000 });
  await wizard.advanceTo(40);

  assert.deepEqual(wizard.server.asked, ['op'], "the step read the pass's own run");
  assertNotSilentIdle(wizard, idleLines, 'the forgotten pass was read');
  wizard.dispose();
});

test('a pass whose id the step never learned does not leave the step silently idle', async () => {
  const idleLines = await neverStartedLines();
  // The start answer names no pass, and by the time the step asks the processing status the pass has already ended,
  // so that answer names none either (LogProcessingStep.tsx handleProcessAll).
  const wizard = await startWizard({ processing: false, operationId: null, startAnswer: {} });
  await wizard.processAll();
  assert.equal(wizard.view().spinner, true, 'the step shows processing after the start');

  await wizard.advanceTo(40);

  assert.deepEqual(wizard.server.asked, [], 'the step had no pass id to read a run by');
  assertNotSilentIdle(wizard, idleLines, 'the read that found no pass');
  wizard.dispose();
});
