import assert from 'node:assert/strict';
import { turns } from './component-hooks.mjs';
import { ApiError, isUnansweredError } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

/**
 * Status Check's cancel, run and SignalR handlers lifted from the shipped file on one set of refs,
 * with every cancel request held until the test answers it. Moved from
 * `test-status-check-late-cancel-answer-keeps-next-run-busy.mjs`.
 */

const SECTION = 'src/components/features/management/status-check/StatusCheckSection.tsx';
const keys = 'management.sections.statusCheck';

/** The shipped status read, which asks again while a newer state was applied, on the caller's refs. */
export const statusRead = ({ ApiService, statusVersionRef, savedModeRef }) =>
  bindLifted(liftHookCallback(SECTION, 'useCallback', 'let asked'), {
    ApiService,
    statusVersionRef,
    savedModeRef
  });

/** The server's refusal of a request. */
export const refusal = () =>
  new ApiError({ message: 'refused', status: 500, kind: 'http', body: null });

/** Lets every reply already released run its continuation. */
export const flush = () => turns(10);

/**
 * Opens the section on sweep `run-a` running. `page` holds whether Cancel is busy, whether a sweep
 * runs, the current status and run error, every cancel sent, every error the section showed and how
 * often it read the outcome again. Pass `getStatusCheck` (and optionally `getCacheDomains`) to
 * lift the shipped `loadAll` instead of the no-op read stub.
 */
export const openPage = ({ getStatusCheck, getCacheDomains } = {}) => {
  const page = {
    canceling: false,
    isRunning: true,
    status: null,
    runError: null,
    cancels: [],
    runErrors: [],
    reads: 0
  };
  const replies = [];
  const handlers = new Map();
  const refs = {
    currentOperationRef: { current: 'run-a' },
    canceledOperationRef: { current: null },
    lastFinishedOperationRef: { current: null },
    finishedOperationIdsRef: { current: new Set() },
    statusVersionRef: { current: 0 },
    domainsRequestRef: { current: 0 },
    domainsShownRef: { current: 0 },
    savedModeRef: { current: { mode: 'auto' } },
    savingModeRef: { current: null },
    keepPickedMode: (current) => current
  };
  const ignore = () => undefined;
  const setStatus = (value) => {
    page.status = typeof value === 'function' ? value(page.status) : value;
  };
  const setRunError = (value) => {
    page.runError = value;
    page.runErrors.push(value);
  };
  const setIsRunning = (value) => {
    const wasRunning = page.isRunning;
    page.isRunning = value;
    // The page's useReconnectRefetch(!isRunning, clearCancel) runs when a sweep stops running.
    if (wasRunning && !value) clearCancel();
  };
  const ApiService = {
    cancelOperation: (operationId) => {
      page.cancels.push(operationId);
      const reply = deferred();
      replies.push(reply);
      return reply.promise;
    },
    runStatusCheck: () => Promise.resolve({ operationId: 'run-b' }),
    ...(getStatusCheck
      ? {
          getStatusCheck: (...args) => {
            page.reads += 1;
            return getStatusCheck(...args);
          },
          getCacheDomains: getCacheDomains ?? (() => Promise.resolve({ services: [] }))
        }
      : {})
  };

  const clearCancel = bindLifted(
    liftHookCallback(SECTION, 'useCallback', '(operationId?: string | null)'),
    {
      ...refs,
      setCanceling: (value) => {
        page.canceling = value;
      }
    }
  );
  let loadAll;
  if (getStatusCheck) {
    loadAll = bindLifted(liftHookCallback(SECTION, 'useCallback', 'getCacheDomains(signal)'), {
      ...refs,
      mockMode: false,
      ApiService,
      loadAll: (signal) => loadAll(signal),
      setStatus,
      setIsRunning,
      setRunError,
      setStatusError: ignore,
      setDomainGroups: ignore,
      setReloadError: ignore,
      setIsLoading: ignore,
      clearCancel,
      isAbortError: () => false,
      getErrorMessage: (error) => error.message
    });
  } else {
    loadAll = () => {
      page.reads += 1;
      return Promise.resolve();
    };
  }
  const handleCancel = bindLifted(
    liftHookCallback(SECTION, 'useCallback', 'cancelOperation(operationId)'),
    {
      ...refs,
      ApiService,
      ApiError,
      isUnansweredError,
      clearCancel,
      loadAll,
      setCanceling: (value) => {
        page.canceling = value;
      },
      setRunError
    }
  );
  const handleRun = bindLifted(liftHookCallback(SECTION, 'useCallback', 'runStatusCheck()'), {
    ...refs,
    ApiService,
    ApiError,
    clearCancel,
    readCurrentStatus: statusRead({ ...refs, ApiService }),
    keys,
    setRunError: ignore,
    setIsRunning,
    setProgress: ignore,
    setStatus: ignore
  });
  bindLifted(liftHookCallback(SECTION, 'useEffect', 'handleComplete'), {
    ...refs,
    on: (name, handler) => handlers.set(name, handler),
    off: ignore,
    setIsRunning,
    setProgress: ignore,
    setRunError: ignore,
    setStatus: ignore,
    reloadDomains: ignore,
    clearCancel
  })();

  return { page, replies, handlers, handleCancel, handleRun, loadAll };
};

/** Presses Cancel on the running sweep and lets that cancel run out of time. */
export const cancelWithoutAnswer = async () => {
  const opened = openPage();
  void opened.handleCancel();
  await flush();
  opened.replies[0].reject(LOST_ANSWERS['the answer took too long']());
  await flush();
  assert.equal(opened.page.canceling, false, 'Cancel stayed busy after no answer');
  assert.equal(opened.page.runError?.stageKey, 'common.errors.changeNoAnswer');
  return opened;
};
