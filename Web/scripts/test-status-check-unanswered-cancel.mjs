import assert from 'node:assert/strict';
import test from 'node:test';
import { flush, openPage } from './status-check-cancel.mjs';

/**
 * Status Check: a cancel that gets no answer in time gives Cancel back with the "no answer" text, so
 * the cancel can be sent again. The text goes once a cancel is answered or the sweep ends.
 */

const timeoutError = () => new DOMException('The operation timed out.', 'TimeoutError');

/** Presses Cancel on the running sweep and lets that cancel run out of time. */
const cancelWithoutAnswer = async () => {
  const opened = openPage();
  void opened.handleCancel();
  await flush();
  opened.replies[0].reject(timeoutError());
  await flush();
  assert.equal(opened.page.canceling, false, 'Cancel stayed busy after no answer');
  assert.equal(opened.page.runError?.stageKey, 'common.errors.changeNoAnswer');
  return opened;
};

test('an unanswered cancel can be sent again, and its text goes with the answer', async () => {
  const { page, replies, handleCancel } = await cancelWithoutAnswer();
  void handleCancel();
  await flush();
  assert.deepEqual(page.cancels, ['run-a', 'run-a'], 'the second press sent nothing');
  assert.equal(page.canceling, true);

  replies[1].resolve({});
  await flush();
  assert.equal(page.canceling, true, 'Cancel went idle after the server took the cancel');
  assert.equal(page.runError, null, 'the no-answer text stayed beside an answered cancel');
});

test('a cancel that arrived although its answer was lost still ends the sweep', async () => {
  const { page, handlers } = await cancelWithoutAnswer();
  handlers.get('StatusCheckComplete')({
    operationId: 'run-a',
    success: false,
    canceled: true,
    stageKey: 'signalr.statusCheck.canceled'
  });
  assert.equal(page.isRunning, false);
  assert.equal(page.canceling, false);
});
