import { turns } from './component-hooks.mjs';
import { ApiError } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

/**
 * Status Check's cancel, run and SignalR handlers lifted from the shipped file on one set of refs,
 * with every cancel request held until the test answers it. Moved from
 * `test-status-check-late-cancel-answer-keeps-next-run-busy.mjs`.
 */

const SECTION = 'src/components/features/management/status-check/StatusCheckSection.tsx';
const keys = 'management.sections.statusCheck';

/** Lets every reply already released run its continuation. */
export const flush = () => turns(10);

/**
 * Opens the section on sweep `run-a` running. `page` holds whether Cancel is busy, whether a sweep
 * runs, every cancel sent, every error the section shows and how often it read the outcome again.
 */
export const openPage = () => {
  const page = { canceling: false, isRunning: true, cancels: [], runErrors: [], reads: 0 };
  const replies = [];
  const handlers = new Map();
  const refs = {
    currentOperationRef: { current: 'run-a' },
    canceledOperationRef: { current: null },
    lastFinishedOperationRef: { current: null },
    finishedOperationIdsRef: { current: new Set() },
    statusVersionRef: { current: 0 }
  };
  const ignore = () => undefined;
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
    runStatusCheck: () => Promise.resolve({ operationId: 'run-b' })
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
  const handleCancel = bindLifted(
    liftHookCallback(SECTION, 'useCallback', 'cancelOperation(operationId)'),
    {
      ...refs,
      ApiService,
      ApiError,
      clearCancel,
      loadAll: () => {
        page.reads += 1;
        return Promise.resolve();
      },
      setCanceling: (value) => {
        page.canceling = value;
      },
      setRunError: (value) => {
        page.runErrors.push(value);
      }
    }
  );
  const handleRun = bindLifted(liftHookCallback(SECTION, 'useCallback', 'runStatusCheck()'), {
    ...refs,
    ApiService,
    ApiError,
    clearCancel,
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

  return { page, replies, handlers, handleCancel, handleRun };
};
