import assert from 'node:assert/strict';
import test from 'node:test';
import { ApiError } from './failure-attempt.mjs';
import { flush, openPage } from './status-check-cancel.mjs';

/**
 * Status Check: the person cancels a running sweep, and the server answers 404 because the sweep had
 * already ended and left the operation tracker (`POST /api/operations/{id}/cancel`). Nothing failed:
 * the cancel ends, no "could not cancel" error shows, and the section reads the sweep's outcome.
 */

test('a Status Check cancel answered 404 because the sweep already ended shows no cancel error and reads the outcome', async () => {
  const { page, replies, handleCancel } = openPage();
  void handleCancel();
  await flush();
  assert.equal(page.canceling, true, 'Cancel must show busy while its request is out');

  replies[0].reject(
    new ApiError({ message: 'Operation not found', status: 404, kind: 'http', body: null })
  );
  await flush();

  const shown = page.runErrors.filter((error) => error !== null).map((error) => error.stageKey);
  assert.deepEqual(
    shown,
    [],
    `a cancel answered 404 for a sweep that already ended showed ${shown.join(', ')}`
  );
  assert.equal(page.canceling, false, 'the cancel must end once the 404 answers');
  assert.ok(page.reads > 0, "the section must read the ended sweep's outcome");
});
