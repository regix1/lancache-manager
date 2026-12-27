import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import { quietConsole, stubTimeout, turns } from './component-hooks.mjs';
import {
  failedAttempt,
  isAbortError,
  isTimeoutError,
  isUnansweredError,
  slot
} from './failure-attempt.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import {
  bindLifted,
  compileTree,
  findSoleNode,
  liftConstArrow,
  loadApi,
  moduleUrl,
  parseSource
} from './transpile-module.mjs';

/**
 * Chrome and Edge before 124 end every aborted request as an `AbortError`, so a save whose time ran
 * out read as one the person canceled and said nothing. The page's `fetch` throws the time limit's
 * own reason; a real cancel and every answer pass through as they are.
 */

const { throwTimeoutReason } = await import(
  await compileTree('../src/utils/fetchTimeout.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);
const ApiService = await loadApi('fetch-time-limit');
const canceled = () => new DOMException('The user aborted a request.', 'AbortError');
const timedOut = LOST_ANSWERS['the answer took too long'];

/** The page's `fetch` over a browser that ends every abort as an `AbortError`. */
const olderBrowser = (t, send = () => new Promise(() => undefined)) => {
  const shipped = globalThis.fetch;
  t.after(() => {
    globalThis.fetch = shipped;
  });
  globalThis.fetch = (input, init) =>
    new Promise((resolve, reject) => {
      const signal = init?.signal ?? input.signal;
      if (signal?.aborted) reject(canceled());
      signal?.addEventListener('abort', () => reject(canceled()));
      send(input, init).then(resolve, reject);
    });
  throwTimeoutReason();
};

const failureOf = (request) =>
  request.then(
    () => assert.fail('the request was answered'),
    (error) => error
  );

test('a save of the API service that gets no answer in time fails as a timeout', async (t) => {
  olderBrowser(t);
  const { controllers } = stubTimeout(t);
  const failure = failureOf(ApiService.updateEvent(1, {}));
  await turns(1);
  controllers.at(-1).abort(timedOut());
  assert.ok(isTimeoutError(await quietConsole(() => failure)));
});

test('a save a component sends itself says that no answer came', async (t) => {
  olderBrowser(t);
  const { controllers } = stubTimeout(t);
  const shown = slot(null);
  const regenerate = bindLifted(
    liftConstArrow(
      'src/components/features/management/steam/AuthenticationManager.tsx',
      'handleRegenerate'
    ),
    {
      ApiService,
      LONG_CHANGE_TIMEOUT_MS: 1,
      setRegenerating: () => undefined,
      setShowRegenerateConfirm: () => undefined,
      setRotatedStageKey: () => undefined,
      setRotatedKey: () => undefined,
      setRegenerateError: shown.set,
      holdAuth: () => () => undefined,
      releaseRotationHoldRef: { current: null },
      releaseRotationHold: () => undefined,
      failedAttempt,
      getChangeErrorMessage: (error) => (isUnansweredError(error) ? 'no answer' : error.message),
      isUnansweredError,
      refreshAuth: () => undefined
    }
  );
  const running = regenerate();
  await turns(1);
  controllers.at(-1).abort(timedOut());
  await running;
  assert.equal(shown.value.text, 'no answer');
});

test('a cancel, an answer and a lost connection pass through as they are', async (t) => {
  const answer = new Response('{}');
  const lost = new TypeError('Failed to fetch');
  const answers = { '/answer': () => Promise.resolve(answer), '/lost': () => Promise.reject(lost) };
  olderBrowser(t, (input) => answers[input]?.() ?? new Promise(() => undefined));

  assert.equal(await fetch('/answer', { signal: AbortSignal.timeout(60_000) }), answer);
  assert.equal(await failureOf(fetch('/lost', { signal: AbortSignal.timeout(60_000) })), lost);
  assert.equal(await fetch('/answer'), answer);

  // A closed dialog aborts without a reason; a leaving page or a newer read can give its own.
  for (const reason of [undefined, new Error('left')]) {
    const controller = new AbortController();
    const failure = failureOf(fetch('/silent', { signal: controller.signal }));
    controller.abort(reason);
    assert.ok(isAbortError(await failure));
  }

  // The live connection hands over the signal inside a Request in some browsers.
  const controller = new AbortController();
  const request = new Request('http://lancache.test/hubs', { signal: controller.signal });
  const failure = failureOf(fetch(request));
  controller.abort(timedOut());
  assert.ok(isTimeoutError(await failure));
});

test('the page sets it before its first request', () => {
  const file = parseSource('src/main.tsx', typescript.ScriptKind.TSX);
  const callOf = (name) =>
    findSoleNode(
      file,
      `first call of ${name}`,
      (node) =>
        typescript.isCallExpression(node) &&
        node.expression.getText(file).replace(/\s/g, '') === name &&
        typescript.isSourceFile(node.parent.parent)
    ).getStart(file);
  const firstStatement = file.statements.find(
    (statement) => !typescript.isImportDeclaration(statement)
  );
  assert.equal(callOf('throwTimeoutReason'), firstStatement.getStart(file));
});
