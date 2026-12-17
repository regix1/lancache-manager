import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import { turns } from './component-hooks.mjs';
import { findSoleNode, parseSource, transpile } from './transpile-module.mjs';

/**
 * Each prefill settings pick waits for the save of the pick before it, so a save the server never
 * answers would hold every later pick on that control, and none of them would be saved. The save's
 * deadline ends it, so the picks behind it go out.
 */

test('a prefill defaults save nothing answers ends by its deadline', async () => {
  const api = parseSource('src/services/api.service.ts');
  const method = findSoleNode(
    api,
    'updatePrefillDefaults method',
    (node) => ts.isMethodDeclaration(node) && node.name.getText(api) === 'updatePrefillDefaults'
  ).getText(api);
  const source = transpile(
    `
    class ApiService {
      static getJsonFetchOptions(body, options = {}) { return { ...options, body: JSON.stringify(body) }; }
      static async handleResponse(response) { return response; }
      ${method}
    }
  `,
    ts.ModuleKind.CommonJS
  );

  const deadlines = [];
  const deadlineSignals = {
    timeout() {
      const deadline = new AbortController();
      deadlines.push(deadline);
      return deadline.signal;
    }
  };
  // The connection the browser never gets an answer on and is never told about.
  const fetch = (_url, options) =>
    new Promise((_, reject) => {
      options.signal?.addEventListener('abort', () => reject(options.signal.reason));
    });
  const PrefillApi = new Function(
    'fetch',
    'API_BASE',
    'AbortSignal',
    `${source}\nreturn ApiService;`
  )(fetch, '/api', deadlineSignals);

  const saving = PrefillApi.updatePrefillDefaults({ mode: 'all' }).then(
    () => 'saved',
    (error) => error.name
  );
  await turns(2);
  for (const deadline of deadlines)
    deadline.abort(new DOMException('The operation timed out.', 'TimeoutError'));

  const answer = await Promise.race([saving, turns(5).then(() => 'no answer')]);
  assert.equal(
    answer,
    'TimeoutError',
    'a prefill defaults save nothing answered has to end, as a timeout'
  );
});
