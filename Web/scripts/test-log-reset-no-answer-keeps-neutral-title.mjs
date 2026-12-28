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

const DATASOURCES_PATH = 'src/components/features/management/datasources/DatasourcesInfo.tsx';
const RESET_HANDLER = liftConstArrow(DATASOURCES_PATH, 'handleResetPosition');
const RESET_FAILED_KEY = 'management.datasources.errors.resetFailed';
const NO_ANSWER_KEY = 'common.errors.changeNoAnswer';

const resetAlertOpening = () => {
  const sourceFile = parseSource(DATASOURCES_PATH, typescript.ScriptKind.TSX);
  return {
    sourceFile,
    element: findSoleNode(
      sourceFile,
      'reset position error Alert',
      (node) =>
        typescript.isJsxElement(node) &&
        node.openingElement.tagName.getText(sourceFile) === 'Alert' &&
        node.openingElement.attributes.getText(sourceFile).includes('resetError.attempt')
    )
  };
};

const runReset = async (datasource, error, dialogOpen) => {
  const dialog = { datasource, all: datasource === null };
  let shownError = null;
  const reported = [];
  const bindings = {
    isAdmin: true,
    ApiService: {
      resetDatasourceLogPosition: () => Promise.reject(error),
      resetLogPosition: () => Promise.reject(error)
    },
    resetModal: dialog,
    resetModalRef: { current: dialogOpen ? dialog : null },
    isResetRunning: () => false,
    runningResets: { setMany: () => undefined },
    refreshPositions: () => Promise.resolve(),
    setResetModal: () => undefined,
    setResetError: (update) => {
      shownError = typeof update === 'function' ? update(shownError) : update;
    },
    failedAttempt,
    failedWith,
    changeFailure,
    isUnansweredError,
    onSuccess: () => undefined,
    onDataRefresh: () => undefined,
    t: (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key),
    getErrorMessage: (err) => (err instanceof ApiError ? err.message : String(err)),
    onError: (...args) => reported.push(args)
  };
  await bindLifted(RESET_HANDLER, bindings)('top');

  const { sourceFile, element } = resetAlertOpening();
  const titleAttr = attributeOf(sourceFile, element, 'title');
  const renderedTitle =
    shownError === null
      ? null
      : bindLifted(`() => (${titleAttr.initializer.expression.getText(sourceFile)})`, {
          resetError: shownError,
          t: (key) => key
        })();
  const iconAttr = attributeOf(sourceFile, element, 'icon');
  return { shownError, renderedTitle, reported, hasIconProp: iconAttr !== undefined };
};

test('a log position reset with no answer shows no failed title when the dialog is open or closed', async () => {
  const dropped = new TypeError('Failed to fetch');

  for (const datasource of ['alpha', null]) {
    const label = datasource === null ? 'all datasources' : datasource;
    const openResult = await runReset(datasource, dropped, true);
    assert.equal(
      openResult.renderedTitle,
      undefined,
      `${label}: an unanswered reset inside its dialog must not show a failed title`
    );
    assert.equal(openResult.shownError?.text, NO_ANSWER_KEY, label);
    assert.equal(openResult.hasIconProp, false, `${label}: the default alert icon stays`);
    assert.deepEqual(openResult.reported, [], label);

    const closedResult = await runReset(datasource, dropped, false);
    assert.equal(closedResult.shownError, null, label);
    const expectedTitle =
      datasource === null
        ? 'management.datasources.modal.repositionAll'
        : `management.datasources.modal.repositionSingle ${JSON.stringify({ datasource })}`;
    assert.deepEqual(closedResult.reported, [[expectedTitle, NO_ANSWER_KEY]], label);
  }
});

test('a log position reset refused by the server keeps its failed title when open or closed', async () => {
  const refused = new ApiError({
    message: 'log processing is running',
    status: 409,
    kind: 'conflict',
    body: { error: 'log processing is running' }
  });

  for (const datasource of ['alpha', null]) {
    const label = datasource === null ? 'all datasources' : datasource;
    const openResult = await runReset(datasource, refused, true);
    assert.equal(openResult.renderedTitle, RESET_FAILED_KEY, label);
    assert.equal(openResult.shownError?.text, 'log processing is running', label);
    assert.deepEqual(openResult.reported, [], label);

    const closedResult = await runReset(datasource, refused, false);
    assert.equal(closedResult.shownError, null, label);
    assert.deepEqual(closedResult.reported, [[RESET_FAILED_KEY, refused]], label);
  }
});
