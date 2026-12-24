import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import { stubTimeout, turns } from './component-hooks.mjs';
import { collectNodes, loadApi, ordersOf, parseSource } from './transpile-module.mjs';

/**
 * The app is built for browsers that have no `AbortSignal.any` (before Chrome 116, Firefox 124 and
 * Safari 17.4). The Epic and Xbox sign-in requests end on the dialog's own signal or on the save
 * limit, so on such a browser each one still leaves the page and still ends with the reason of
 * whichever came first. The requests are the API service methods that cannot be called without a
 * signal.
 */

const API = 'src/services/api.service.ts';

/** What `fetch` rejects an aborted request with, by browser. */
const ABORT_ERRORS = {
  'fetch passes the reason on': (signal) => signal.reason,
  // Chrome and Edge before 124, whatever the reason is.
  'fetch hides the reason': () => new DOMException('', 'AbortError')
};

/** Each async API service method whose `signal` parameter is required, with its parameter names. */
const signInRequests = () => {
  const sourceFile = parseSource(API);
  return collectNodes(
    sourceFile,
    (node) =>
      typescript.isMethodDeclaration(node) &&
      node.modifiers.some((modifier) => modifier.kind === typescript.SyntaxKind.AsyncKeyword) &&
      node.parameters.some(
        (parameter) =>
          parameter.name.getText(sourceFile) === 'signal' &&
          !parameter.questionToken &&
          !parameter.initializer
      )
  ).map((node) => ({
    name: node.name.getText(sourceFile),
    parameters: node.parameters.map((parameter) => parameter.name.getText(sourceFile))
  }));
};

test('a sign-in request is sent and ends by its first reason on a browser without AbortSignal.any', async (t) => {
  const { any } = AbortSignal;
  delete AbortSignal.any;
  t.after(() => {
    AbortSignal.any = any;
  });
  const { controllers } = stubTimeout(t);
  let sent = 0;
  let answered = false;
  let abortError;
  t.mock.method(globalThis, 'fetch', (_url, { signal }) => {
    sent += 1;
    if (answered)
      return Promise.resolve(
        new Response('{}', { headers: { 'Content-Type': 'application/json' } })
      );
    return new Promise((_resolve, reject) => {
      if (signal.aborted) reject(abortError(signal));
      else signal.addEventListener('abort', () => reject(abortError(signal)), { once: true });
    });
  });

  const ApiService = await loadApi('without-abort-signal-any');
  const requests = signInRequests();
  assert.ok(requests.length > 0, 'no API service method requires a signal');

  /** How the request `name` ended, and how many requests left the page, once `end` ran. */
  const outcome = async ({ name, parameters }, dialog, end) => {
    sent = 0;
    let ending = 'still running';
    ApiService[name](
      ...parameters.map((parameter) => (parameter === 'signal' ? dialog.signal : undefined))
    ).then(
      () => (ending = 'answered'),
      (error) => (ending = error.name)
    );
    await turns(3);
    await end();
    await turns(3);
    return { ending, sent };
  };

  const actual = {};
  const expected = {};
  for (const [browser, rejection] of Object.entries(ABORT_ERRORS)) {
    abortError = rejection;
    for (const request of requests) {
      const check = async (label, result, dialog, end) => {
        expected[`${request.name}, ${browser}, ${label}`] = result;
        actual[`${request.name}, ${browser}, ${label}`] = await outcome(request, dialog, end);
      };

      answered = true;
      await check(
        'the server answers',
        { ending: 'answered', sent: 1 },
        new AbortController(),
        () => undefined
      );
      answered = false;

      for (const order of ordersOf(['the limit passes', 'the dialog closes'])) {
        const dialog = new AbortController();
        const steps = {
          'the limit passes': () =>
            controllers.at(-1).abort(new DOMException('The limit passed', 'TimeoutError')),
          'the dialog closes': () => dialog.abort()
        };
        await check(
          order.join(' then '),
          { ending: order[0] === 'the limit passes' ? 'TimeoutError' : 'AbortError', sent: 1 },
          dialog,
          async () => {
            for (const step of order) {
              steps[step]();
              await turns(1);
            }
          }
        );
      }
    }
  }
  assert.deepEqual(actual, expected);

  for (const [browser, rejection] of Object.entries(ABORT_ERRORS)) {
    abortError = rejection;
    for (const request of requests) {
      const closed = new AbortController();
      closed.abort();
      const { ending } = await outcome(request, closed, () => undefined);
      assert.equal(
        ending,
        'AbortError',
        `${request.name}, ${browser}, the dialog closed before the request`
      );
    }
  }
});
