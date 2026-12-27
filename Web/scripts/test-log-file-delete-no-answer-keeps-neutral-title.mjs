import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import {
  ApiError,
  changeFailure,
  failedAttempt,
  failedWith,
  isUnansweredError
} from './failure-attempt.mjs';
import { attributeOf } from './source-contracts.mjs';
import { bindLifted, findSoleNode, liftConstArrow, parseSource } from './transpile-module.mjs';

const LOG_REMOVAL_PATH = 'src/components/features/management/log-processing/LogRemovalManager.tsx';
const DELETE_HANDLER = liftConstArrow(LOG_REMOVAL_PATH, 'executeDeleteLogFile');
const DELETE_FAILED_KEY = 'management.logRemoval.errors.deleteFailed';
const DELETE_TITLE_KEY = 'management.logRemoval.modal.deleteEntireLogFile';
const NO_ANSWER_KEY = 'common.errors.changeNoAnswer';

const alertTitleExpression = () => {
  const sourceFile = parseSource(LOG_REMOVAL_PATH, typescript.ScriptKind.TSX);
  const alert = findSoleNode(
    sourceFile,
    'log file delete error Alert',
    (node) =>
      typescript.isJsxElement(node) &&
      node.openingElement.tagName.getText(sourceFile) === 'Alert' &&
      node.openingElement.attributes.getText(sourceFile).includes('logFileDeleteError.attempt')
  );
  const titleAttr = attributeOf(sourceFile, alert, 'title');
  return titleAttr.initializer.expression.getText(sourceFile);
};

const runDelete = async (error, dialogOpen) => {
  let shownError = null;
  const reported = [];
  const bindings = {
    authMode: 'authenticated',
    ApiError,
    ApiService: { deleteLogFile: () => Promise.reject(error) },
    pendingLogFileDeletionRef: { current: dialogOpen ? 'alpha' : null },
    deletingLogFiles: { setMany: () => undefined },
    deletingLogFileRef: { current: new Set() },
    setPendingLogFileDeletion: () => undefined,
    setLogFileDeleteError: (update) => {
      shownError = typeof update === 'function' ? update(shownError) : update;
    },
    failedAttempt,
    failedWith,
    changeFailure,
    isUnansweredError,
    addNotification: () => undefined,
    loadData: () => Promise.resolve(),
    t: (key) => key,
    getErrorMessage: (err) => (err instanceof ApiError ? err.message : String(err)),
    onError: (...args) => reported.push(args)
  };
  await bindLifted(DELETE_HANDLER, bindings)('alpha');
  const renderedTitle =
    shownError === null
      ? null
      : bindLifted(`() => (${alertTitleExpression()})`, {
          logFileDeleteError: shownError,
          t: (key) => key
        })();
  return { shownError, renderedTitle, reported };
};

test('a log file delete with no answer shows no failed title when the dialog is open or closed', async () => {
  const dropped = new TypeError('Failed to fetch');

  const openResult = await runDelete(dropped, true);
  assert.equal(
    openResult.renderedTitle,
    undefined,
    'an unanswered delete inside its dialog must not show a failed title'
  );
  assert.equal(openResult.shownError?.text, NO_ANSWER_KEY);
  assert.deepEqual(openResult.reported, []);

  const closedResult = await runDelete(dropped, false);
  assert.equal(closedResult.shownError, null);
  assert.deepEqual(closedResult.reported, [[DELETE_TITLE_KEY, NO_ANSWER_KEY]]);
});

test('a log file delete refused by the server keeps its failed title when open or closed', async () => {
  const refused = new ApiError({
    message: 'log removal is already running',
    status: 409,
    kind: 'conflict',
    body: { error: 'log removal is already running' }
  });

  const openResult = await runDelete(refused, true);
  assert.equal(openResult.renderedTitle, DELETE_FAILED_KEY);
  assert.equal(openResult.shownError?.text, 'log removal is already running');
  assert.deepEqual(openResult.reported, []);

  const closedResult = await runDelete(refused, false);
  assert.equal(closedResult.shownError, null);
  assert.deepEqual(closedResult.reported, [[DELETE_FAILED_KEY, refused]]);
});
