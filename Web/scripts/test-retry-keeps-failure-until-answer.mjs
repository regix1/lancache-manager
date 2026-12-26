import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import { slot } from './failure-attempt.mjs';
import { deferred, permissions } from './login-hook-drivers.mjs';
import {
  bindLifted,
  findSoleNode,
  liftConstArrow,
  liftHookCallback,
  parseSource
} from './transpile-module.mjs';

/**
 * A screen shows the failure of its last attempt next to the control that retries it. A retry keeps
 * that failure on screen until its own answer: a success replaces it, and a second failure leaves a
 * failure in its place, so the screen never drops the failure at the click and draws it again. Each
 * case runs the shipped handler against a request the test holds open, reads what the handler wrote
 * before the answer, then answers with a success or a failure.
 */

const flush = () => new Promise((resolve) => setTimeout(resolve, 20));

const detectorPath = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
const countEffect = liftHookCallback(
  detectorPath,
  'useEffect',
  'Could not start the cache file count'
);

/** The removal dialogs' count effect for an open unmapped dialog, its start held by the test. */
const runCount = (start, state, open = true) =>
  bindLifted(countEffect, {
    gameToRemove: null,
    serviceToRemove: null,
    unmappedRemovalOpen: open,
    bulkNeedsUnmappedCount: false,
    ApiService: {
      startUnmappedCacheFileCount: () => start.promise,
      getCacheFileCountStatus: () => new Promise(() => undefined),
      stopCacheFileCount: () => Promise.resolve()
    },
    classifyGameFromCacheInfo: () => {
      throw new Error('only the unmapped count runs here');
    },
    setCacheFileCount: () => undefined,
    setCountStage: state.stage.set,
    setCountPercent: () => undefined,
    setCountFailed: state.failed.set,
    setCountFailures: () => undefined,
    setCountStarting: state.starting.set,
    setCacheFileBytes: () => undefined,
    setCountRemovalPath: () => undefined,
    setCountExpiryByTarget: () => undefined,
    setBulkCountExpiresAt: () => undefined,
    targetScopeOf: () => null,
    setCountedUnmappedServices: () => undefined,
    setUnmappedRemovalError: () => undefined,
    setBackgroundableCountId: () => undefined,
    backgroundedCountRef: { current: null },
    pollCountRef: { current: null },
    COUNT_POLL_INTERVAL_MS: 5,
    COUNT_CANCEL_RETRY_MS: 60
  })();

const failedCount = () => ({
  failed: slot(true),
  stage: slot({ key: 'errors.cache.countFailed', context: {} }),
  starting: slot(false)
});

for (const ending of ['answers', 'fails']) {
  test(`a count Retry keeps the failure until its start ${ending}, and Retry shows the run`, async () => {
    const state = failedCount();
    const start = deferred();
    const stop = runCount(start, state);
    try {
      assert.deepEqual(state.failed.writes, [], 'the Retry click hid the count failure');
      assert.notEqual(state.stage.value, null, 'the Retry click dropped the failure reason');
      assert.equal(state.starting.value, true, 'Retry does not show the start it is waiting on');

      if (ending === 'answers') start.resolve({ operationId: 'count-2' });
      else start.reject(new Error('start refused'));
      await flush();

      assert.equal(state.starting.value, false, 'Retry stays busy after the start answered');
      if (ending === 'answers') {
        assert.equal(state.failed.value, false, 'an answered start left the old failure shown');
        assert.equal(state.stage.value, null);
      } else {
        assert.deepEqual(state.failed.writes, [true], 'a failed retry hid its failure on the way');
      }
    } finally {
      stop();
    }
  });
}

test('a closed removal dialog drops the count failure, so the next dialog opens without it', () => {
  const state = failedCount();
  runCount(deferred(), state, false);
  assert.equal(state.failed.value, false);
  assert.equal(state.stage.value, null);
  assert.equal(state.starting.value, false);
});

const logStepPath = 'src/components/initialization/steps/LogProcessingStep.tsx';

/** A Process click of the log step, its start request held by the test. */
const processClick = (handler, start, notice, refs) => {
  const bindings = {
    processing: false,
    notice: notice.value,
    setNotice: notice.set,
    setProcessing: () => undefined,
    setComplete: () => undefined,
    setProgress: () => undefined,
    setForceStopConfirmOpen: () => undefined,
    setActionLoading: () => undefined,
    setActiveOperationId: () => undefined,
    setLastEventAt: () => undefined,
    completionHandledRef: refs.completion,
    endingPendingRef: refs.ending,
    sessionStartedRef: refs.session,
    ApiService: {
      resetLogPosition: async () => undefined,
      resetDatasourceLogPosition: async () => undefined,
      processAllLogs: () => start.promise,
      processDatasourceLogs: () => start.promise,
      getProcessingStatus: async () => ({ operationId: null })
    },
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message
  };
  return bindLifted(liftConstArrow(logStepPath, handler), bindings)('cache');
};

for (const handler of ['handleProcessAll', 'handleProcessDatasource'])
  for (const ending of ['answers', 'fails'])
    test(`log step ${handler}: the last outcome stays until the start ${ending}`, async () => {
      const shown = { tone: 'error', message: 'the last pass failed' };
      const notice = slot(shown);
      const refs = {
        completion: { current: true },
        ending: { current: true },
        session: { current: false }
      };
      const start = deferred();
      const running = processClick(handler, start, notice, refs);
      await flush();
      assert.equal(notice.value, shown, 'the Process click hid the last outcome');
      assert.equal(refs.completion.current, false, 'a second attempt keeps the first one ending');

      if (ending === 'answers') start.resolve({ operationId: 'pass-2' });
      else start.reject(new Error('start refused'));
      await running;

      if (ending === 'answers') assert.equal(notice.value, null);
      else {
        assert.deepEqual(notice.value, { tone: 'error', message: 'start refused' });
        assert.ok(!notice.writes.includes(null), 'a failed start hid the outcome on the way');
      }
    });

test('log step: a notice the new pass writes before its start answers stays', async () => {
  const notice = slot({ tone: 'error', message: 'the last pass failed' });
  const refs = { completion: { current: false }, ending: { current: false }, session: {} };
  const start = deferred();
  const running = processClick('handleProcessAll', start, notice, refs);
  await flush();
  const fromEvent = { tone: 'info', message: 'initialization.logProcessing.canceled' };
  notice.set(fromEvent);
  start.resolve({ operationId: 'pass-2' });
  await running;
  assert.equal(notice.value, fromEvent);
});

/** The Steam Web API key Test, its request held by the test. */
const keyTest = (request, result) => {
  const handler = bindLifted(liftConstArrow('src/hooks/useSteamApiKey.ts', 'handleTest'), {
    identity: 'a',
    identityRef: { current: 'a' },
    canManage: true,
    busyRef: { current: false },
    requestRef: { current: 0 },
    apiKey: 'key',
    setTesting: () => undefined,
    setTestResult: result.set,
    upsertWebApiCard: () => undefined,
    settleWebApiCard: () => undefined,
    ApiService: { testSteamApiKey: () => request.promise },
    t: (key) => key,
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message
  });
  return handler('enter a key');
};

for (const ending of ['answers', 'fails'])
  test(`Steam key Test keeps the last failure until the retry ${ending}`, async () => {
    const shown = { valid: false, title: 'signalr.steamWebApi.testFailed', message: 'timeout' };
    const result = slot(shown);
    const request = deferred();
    const running = keyTest(request, result);
    await flush();
    assert.equal(result.value, shown, 'the Test click hid the last failure');
    if (ending === 'answers') request.resolve({ valid: true });
    else request.reject(new Error('timeout'));
    await running;
    assert.ok(!result.writes.includes(null), 'the failure left the dialog on the way');
    assert.equal(result.value.valid, ending === 'answers');
  });

const importPath = 'src/components/features/management/data/DatabaseImportForm.tsx';

for (const ending of ['answers', 'fails'])
  test(`database import Validate keeps the last result until the check ${ending}`, async () => {
    const shown = { valid: false, message: 'refused', stageKey: 'connectionFailed' };
    const result = slot(shown);
    const request = deferred();
    const running = bindLifted(liftConstArrow(importPath, 'handleValidate'), {
      getEffectiveConnectionString: () => 'Host=db',
      pgConfig: { port: '5432' },
      showRawConnectionString: false,
      validationRequestRef: { current: 0 },
      setValidationResult: result.set,
      setValidating: () => undefined,
      ApiService: { validateMigrationConnection: () => request.promise },
      getErrorMessage: (error) => error.message,
      getChangeErrorMessage: (error) => error.message
    })();
    await flush();
    assert.equal(result.value, shown, 'the Validate click hid the last result');
    if (ending === 'answers') request.resolve({ valid: true, message: '', stageKey: 'ok' });
    else request.reject(new Error('refused'));
    await running;
    assert.ok(!result.writes.includes(null));
    assert.equal(result.value.valid, ending === 'answers');
  });

test('database import: Import waits while a check of a valid connection runs', () => {
  const sourceFile = parseSource(importPath, typescript.ScriptKind.TSX);
  const button = findSoleNode(
    sourceFile,
    'Import button',
    (node) =>
      typescript.isJsxOpeningElement(node) &&
      node.attributes.properties.some(
        (attribute) =>
          typescript.isJsxAttribute(attribute) &&
          attribute.name.getText(sourceFile) === 'onClick' &&
          attribute.initializer?.getText(sourceFile) === '{handleImport}'
      )
  );
  const disabled = button.attributes.properties.find(
    (attribute) =>
      typescript.isJsxAttribute(attribute) && attribute.name.getText(sourceFile) === 'disabled'
  );
  const isDisabled = (validating) =>
    bindLifted(`() => (${disabled.initializer.expression.getText(sourceFile)})`, {
      validationResult: { valid: true },
      importing: false,
      disabled: false,
      validating
    })();
  assert.equal(isDisabled(true), true, 'Import starts while the connection is being checked');
  assert.equal(isDisabled(false), false);
});

const permissionsCheck = liftHookCallback(
  'src/hooks/useDirectoryPermissions.ts',
  'useCallback',
  'api/system/permissions'
);

/** One permissions check, its request held by the test, with the step's last failure shown. */
const checkPermissions = (request, error, timedOut, cacheDiskFull) =>
  bindLifted(permissionsCheck, {
    setCheckingPermissions: () => undefined,
    setTimedOut: timedOut.set,
    setError: error.set,
    fetch: () => request.promise,
    ApiService: { getFetchOptions: (options) => options },
    assertOk: async (response) => {
      if (!response.ok) throw new Error('refused');
    },
    i18n: { t: (key) => key },
    setLogsReadOnly: () => undefined,
    setCacheReadOnly: () => undefined,
    setLogsDiskFull: () => undefined,
    setCacheDiskFull: cacheDiskFull.set,
    setLogsExist: () => undefined,
    setCacheExist: () => undefined,
    setCacheWritable: () => undefined,
    setLogsWritable: () => undefined,
    setCachePath: () => undefined,
    setLogsPath: () => undefined,
    setDockerSocketAvailable: () => undefined,
    permissionsRequestRef: { current: 0 },
    console: { error: () => undefined }
  })();

for (const ending of ['answers', 'fails'])
  test(`permissions Recheck keeps the timeout shown until the check ${ending}`, async () => {
    const error = slot('initialization.permissionsCheck.timedOut');
    const timedOut = slot(true);
    // The check before the timeout found the cache disk full.
    const cacheDiskFull = slot(true);
    const request = deferred();
    const running = checkPermissions(request, error, timedOut, cacheDiskFull);
    await flush();
    assert.deepEqual(error.writes, [], 'the Recheck click hid the failure');
    assert.deepEqual(timedOut.writes, [], 'the Recheck click hid the timeout');
    if (ending === 'answers') request.resolve(permissions(true));
    else request.resolve({ ok: false });
    await running;
    if (ending === 'answers') {
      assert.equal(error.value, null);
      assert.equal(timedOut.value, false);
    } else {
      assert.equal(error.value, 'initialization.permissionsCheck.failedToCheck');
      assert.equal(timedOut.value, false, 'the old timeout hides the new failure');
      assert.ok(!error.writes.includes(null));
      assert.equal(cacheDiskFull.value, false, 'a failed check still shows the old full disk');
    }
  });
