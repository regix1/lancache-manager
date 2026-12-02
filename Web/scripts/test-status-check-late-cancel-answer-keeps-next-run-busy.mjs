import assert from 'node:assert/strict';
import test from 'node:test';
import { flush, openPage } from './status-check-cancel.mjs';

/**
 * Status Check: the person cancels sweep A, A ends before the cancel request answers, sweep B starts
 * and the person cancels B. However late A's cancel answer arrives, failed or "already finished",
 * it ends only A's cancel: B's Cancel stays busy, and a second click on it sends nothing more.
 *
 * The cancel, run and SignalR handlers are lifted from the shipped file and share one set of refs.
 * The steps of sweep B wait for the test, and A's cancel answer is released at every point among them.
 */

const ANSWERS = {
  failed: (reply) => reply.reject(new Error('the server could not be reached')),
  alreadyFinished: (reply) => reply.resolve({ alreadyFinished: true })
};

test("a late answer to one sweep's cancel leaves the next sweep's Cancel busy and guarded", async () => {
  const wrong = [];
  for (const [answer, send] of Object.entries(ANSWERS)) {
    for (let answerAt = 0; answerAt <= 3; answerAt += 1) {
      const { page, replies, handlers, handleCancel, handleRun } = openPage();
      void handleCancel();
      await flush();
      const steps = [
        () =>
          handlers.get('StatusCheckComplete')({
            operationId: 'run-a',
            success: false,
            canceled: true,
            stageKey: 'signalr.statusCheck.canceled'
          }),
        () => handleRun(),
        () => handleCancel()
      ];
      steps.splice(answerAt, 0, () => send(replies[0]));
      for (const step of steps) {
        void step();
        await flush();
      }
      const busy = page.canceling;
      void handleCancel();
      await flush();
      const cancelsOfB = page.cancels.filter((operationId) => operationId === 'run-b').length;
      if (!busy || cancelsOfB !== 1)
        wrong.push(
          `A's ${answer} answer as step ${answerAt + 1}: B's Cancel ${busy ? 'stayed' : 'stopped being'} busy and two clicks sent ${cancelsOfB} cancels for B`
        );
    }
  }
  assert.deepEqual(wrong, [], wrong.join('; '));
});
