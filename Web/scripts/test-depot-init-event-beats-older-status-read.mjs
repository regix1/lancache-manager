import assert from 'node:assert/strict';
import test from 'node:test';
import { failedAttempt } from './failure-attempt.mjs';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

/**
 * The setup depot step reads the server's status on mount and on every reconnect, and the GitHub
 * import's own events move the step while that read is out. The read answers with what the server
 * held when it left, so an event that landed meanwhile is newer: a finished or failed import must
 * not go back to "in progress", and an import started elsewhere must not read as already done.
 * These cases run the shipped status check, its finish and its event handlers on one state, with
 * the status read held until the test answers it.
 */

const componentPath = 'src/components/initialization/steps/DepotInitStep.tsx';
const checkSource = liftHookCallback(componentPath, 'useCallback', 'getPicsStatus');
const finishSource = liftHookCallback(componentPath, 'useCallback', 'mappingsImportedSuccess');
const eventsSource = liftHookCallback(componentPath, 'useEffect', 'handleDepotMappingComplete');

const RUNNING = { steamKit2: { isRebuildRunning: true }, database: { totalMappings: 0 } };
const STORED = { steamKit2: { isRebuildRunning: false }, database: { totalMappings: 42 } };

const githubEvent = (fields) => ({ scanMode: 'github', context: {}, message: 'x', ...fields });

/** The step mounted on `selectedMethod`, its status read held and answered with `status`. */
const mountStep = (status, selectedMethod) => {
  const state = {
    error: null,
    initializing: selectedMethod !== null,
    selectedMethod,
    downloadStatus: null
  };
  const calls = { onComplete: 0 };
  const handlers = {};
  const reads = [];
  const timers = [];
  const bindings = {
    t: (key) => key,
    onComplete: () => {
      calls.onComplete += 1;
    },
    setDownloadStatus: (value) => {
      state.downloadStatus = value;
    },
    setProgress: (value) => {
      state.progress = value;
    },
    setInitializing: (value) => {
      state.initializing = value;
    },
    setSelectedMethod: (value) => {
      state.selectedMethod = value;
      bindings.selectedMethodRef.current = value;
    },
    setError: (value) => {
      state.failure = typeof value === 'function' ? value(state.failure) : value;
      state.error = state.failure === null ? null : state.failure.text;
    },
    failedAttempt,
    completeTimeoutRef: { current: undefined },
    selectedMethodRef: { current: selectedMethod },
    // The read is a mount or reconnect check, with no import request open in this tab.
    importRequestRef: { current: false },
    importFailedRef: { current: false },
    statusRequestRef: { current: 0 },
    setTimeout: (run) => {
      const timer = { run, cleared: false };
      timers.push(timer);
      return timer;
    },
    clearTimeout: (timer) => {
      timer.cleared = true;
    },
    getErrorMessage: (error) => String(error),
    console,
    signalR: {
      on: (name, handler) => {
        handlers[name] = handler;
      },
      off: () => undefined
    },
    ApiService: {
      getPicsStatus: () => {
        const { promise, resolve } = Promise.withResolvers();
        reads.push(() => resolve(status));
        return promise;
      }
    }
  };
  const finishImport = bindLifted(finishSource, bindings);
  const checking = [];
  const checkActiveOperation = bindLifted(checkSource, { ...bindings, finishImport });
  // The step's effect subscribes and runs its mount check, which leaves now and answers later.
  bindLifted(eventsSource, {
    ...bindings,
    finishImport,
    checkActiveOperation: () => checking.push(checkActiveOperation())
  })();
  assert.equal(reads.length, 1, 'the mount did not read the status');
  const answer = async () => {
    reads.shift()();
    await Promise.all(checking);
    timers.filter((timer) => !timer.cleared).forEach((timer) => timer.run());
  };
  return { state, calls, handlers, answer };
};

test('a failed import event beats an older read that saw the import running', async () => {
  const step = mountStep(RUNNING, 'cloud');
  step.handlers.DepotMappingComplete(
    githubEvent({ success: false, stageKey: 'signalr.depotMapping.github.invalidJson' })
  );
  await step.answer();

  const wrong = [];
  if (step.state.initializing) wrong.push('the step went back to running after the import failed');
  if (step.state.downloadStatus !== null)
    wrong.push(`the step shows ${step.state.downloadStatus} after the import failed`);
  if (step.state.error !== 'signalr.depotMapping.github.invalidJson')
    wrong.push(`the failure shows ${step.state.error}`);
  assert.deepEqual(wrong, [], wrong.join('; '));
});

test('a finished import event beats an older read that saw the import running', async () => {
  const step = mountStep(RUNNING, 'cloud');
  step.handlers.DepotMappingComplete(
    githubEvent({ success: true, stageKey: 'signalr.depotMapping.github.complete' })
  );
  await step.answer();

  assert.equal(step.state.initializing, false, 'the step went back to running after it finished');
  assert.equal(step.calls.onComplete, 1);
});

test('an import started elsewhere is not finished by an older read of stored mappings', async () => {
  const step = mountStep(STORED, null);
  step.handlers.DepotMappingStarted(
    githubEvent({ stageKey: 'signalr.depotMapping.github.downloading' })
  );
  await step.answer();

  assert.equal(step.calls.onComplete, 0, 'the step moved on while the import still runs');
  assert.equal(step.state.initializing, true);
  assert.equal(step.state.downloadStatus, 'signalr.depotMapping.github.downloading');
});
