import assert from 'node:assert/strict';
import test from 'node:test';
import { ApiError, changeFailure, failedWith, isUnansweredError } from './failure-attempt.mjs';
import { bindLifted, liftConstArrow } from './transpile-module.mjs';

const LOG_REMOVAL_PATH = 'src/components/features/management/log-processing/LogRemovalManager.tsx';
const DELETE_HANDLER = liftConstArrow(LOG_REMOVAL_PATH, 'executeDeleteLogFile');
const WARNING_KEY = 'common.notifications.warnings.logFilePositionsNotSaved';

test('a log file delete that could not save updated positions shows an amber warning notification', async () => {
  const notifications = [];
  const bindings = {
    authMode: 'authenticated',
    ApiService: {
      deleteLogFile: () =>
        Promise.resolve({
          message: 'deleted',
          reopenError: null,
          warningStageKey: WARNING_KEY
        })
    },
    pendingLogFileDeletionRef: { current: 'alpha' },
    deletingLogFiles: { setMany: () => undefined },
    deletingLogFileRef: { current: new Set() },
    setPendingLogFileDeletion: () => undefined,
    setLogFileDeleteError: () => undefined,
    failedWith,
    changeFailure,
    isUnansweredError,
    addNotification: (entry) => notifications.push(entry),
    loadData: () => Promise.resolve(),
    t: (key) => key,
    getErrorMessage: (error) => error.message,
    onError: () => undefined
  };
  await bindLifted(DELETE_HANDLER, bindings)('alpha');

  assert.equal(notifications.length, 1);
  assert.equal(notifications[0].status, 'completed');
  assert.equal(notifications[0].message, WARNING_KEY);
  assert.equal(notifications[0].details?.notificationType, 'warning');
});

test('a log file delete refused after its files were gone still shows the positions warning it carries', async () => {
  const notifications = [];
  const shownErrors = [];
  const bindings = {
    authMode: 'authenticated',
    ApiError,
    ApiService: {
      deleteLogFile: () =>
        Promise.reject(
          new ApiError({
            message: 'logrotate moved access.log while it was being deleted',
            status: 409,
            kind: 'conflict',
            body: {
              error: 'logrotate moved access.log while it was being deleted',
              stageKey: 'errors.logs.fileMovedDuringDelete',
              context: { warningStageKey: WARNING_KEY }
            }
          })
        )
    },
    pendingLogFileDeletionRef: { current: 'alpha' },
    deletingLogFiles: { setMany: () => undefined },
    deletingLogFileRef: { current: new Set() },
    setPendingLogFileDeletion: () => undefined,
    setLogFileDeleteError: (attempt) => shownErrors.push(attempt),
    failedWith,
    changeFailure,
    isUnansweredError,
    addNotification: (entry) => notifications.push(entry),
    loadData: () => Promise.resolve(),
    t: (key) => key,
    getErrorMessage: (error) => error.message,
    onError: () => undefined
  };
  await bindLifted(DELETE_HANDLER, bindings)('alpha');

  assert.equal(shownErrors.length, 1, 'the refusal itself must still be shown in the open dialog');
  assert.equal(
    notifications.length,
    1,
    'a delete refused after its files were gone did not show the positions warning it carried'
  );
  assert.equal(notifications[0].message, WARNING_KEY);
  assert.equal(notifications[0].details?.notificationType, 'warning');
});
