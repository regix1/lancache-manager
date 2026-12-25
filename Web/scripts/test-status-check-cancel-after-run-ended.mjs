import assert from 'node:assert/strict';
import test from 'node:test';
import { ApiError } from './failure-attempt.mjs';
import { flush, openPage } from './status-check-cancel.mjs';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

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

/** The errors a status read answering `now` stores while the page shows run `shownRun`. */
const errorsStoredByRead = async (shownRun, now) => {
  const stored = [];
  const ignore = () => undefined;
  const loadAll = bindLifted(
    liftHookCallback(
      'src/components/features/management/status-check/StatusCheckSection.tsx',
      'useCallback',
      'getCacheDomains(signal)'
    ),
    {
      mockMode: false,
      ApiService: {
        getStatusCheck: async () => ({
          lastResult: null,
          domainsSource: null,
          resolverMode: 'auto',
          ...now
        }),
        getCacheDomains: async () => ({ services: [] })
      },
      currentOperationRef: { current: shownRun },
      finishedOperationIdsRef: { current: new Set() },
      statusVersionRef: { current: 0 },
      domainsRequestRef: { current: 0 },
      domainsShownRef: { current: 0 },
      savedModeRef: { current: { mode: 'auto' } },
      savingModeRef: { current: null },
      keepPickedMode: (current) => current,
      setRunError: (value) => stored.push(value),
      setStatus: ignore,
      setIsRunning: ignore,
      setStatusError: ignore,
      setDomainGroups: ignore,
      setReloadError: ignore,
      setIsLoading: ignore,
      clearCancel: ignore
    }
  );
  await loadAll();
  return stored;
};

/** The errors a progress event for `operationId` stores while the page shows run `shownRun`. */
const errorsStoredByProgress = (shownRun, operationId) => {
  const stored = [];
  const ignore = () => undefined;
  const handlers = new Map();
  bindLifted(
    liftHookCallback(
      'src/components/features/management/status-check/StatusCheckSection.tsx',
      'useEffect',
      'handleComplete'
    ),
    {
      on: (name, handler) => handlers.set(name, handler),
      off: ignore,
      currentOperationRef: { current: shownRun },
      finishedOperationIdsRef: { current: new Set() },
      lastFinishedOperationRef: { current: null },
      statusVersionRef: { current: 0 },
      setRunError: (value) => stored.push(value),
      setIsRunning: ignore,
      setProgress: ignore,
      setStatus: ignore,
      reloadDomains: ignore,
      clearCancel: ignore
    }
  )();
  handlers.get('StatusCheckProgress')({ operationId });
  return stored;
};

test('a Status Check read after a reconnect drops the cancel error of a sweep that ended meanwhile', async () => {
  assert.deepEqual(await errorsStoredByRead('run-a', { isRunning: false, operationId: null }), [
    null
  ]);
});

test('a Status Check read drops the cancel error when another sweep is already running', async () => {
  assert.deepEqual(await errorsStoredByRead('run-a', { isRunning: true, operationId: 'run-b' }), [
    null
  ]);
});

test('a Status Check read keeps the error of a sweep that still runs or whose end was already shown', async () => {
  assert.deepEqual(
    await errorsStoredByRead('run-a', { isRunning: true, operationId: 'run-a' }),
    []
  );
  assert.deepEqual(await errorsStoredByRead(null, { isRunning: false, operationId: null }), []);
});

test('a progress event for another sweep drops the cancel error of the shown sweep', () => {
  assert.deepEqual(errorsStoredByProgress('run-a', 'run-b'), [null]);
  assert.deepEqual(errorsStoredByProgress('run-a', 'run-a'), []);
  assert.deepEqual(errorsStoredByProgress(null, 'run-b'), [null]);
});
