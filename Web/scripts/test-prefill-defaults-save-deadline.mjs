import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import { advanceSeconds, turns } from './component-hooks.mjs';
import { mountPanel } from './prefill-panel.mjs';
import { findSoleNode, loadApi, parseSource, transpile } from './transpile-module.mjs';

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
  const timeouts = [];
  const deadlineSignals = {
    timeout(ms) {
      timeouts.push(ms);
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
    'SAVE_TIMEOUT_MS',
    `${source}\nreturn ApiService;`
  )(fetch, '/api', deadlineSignals, 30000);

  const saving = PrefillApi.updatePrefillDefaults({ mode: 'all' }).then(
    () => 'saved',
    (error) => error.name
  );
  await turns(2);
  for (const deadline of deadlines)
    deadline.abort(new DOMException('The operation timed out.', 'TimeoutError'));

  const answer = await Promise.race([saving, turns(5).then(() => 'no answer')]);
  assert.deepEqual(timeouts, [30000], 'the prefill defaults save must use a 30 s deadline');
  assert.equal(
    answer,
    'TimeoutError',
    'a prefill defaults save nothing answered has to end, as a timeout'
  );
});

test('prefill defaults keep the second pick shown while waiting behind a 20 s first save', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const timeouts = [];
  t.mock.method(AbortSignal, 'timeout', (ms) => {
    timeouts.push(ms);
    const controller = new AbortController();
    setTimeout(
      () => controller.abort(new DOMException('The operation timed out.', 'TimeoutError')),
      ms
    );
    return controller.signal;
  });
  const apiClient = await loadApi('prefill-order-20s');
  const sent = [];
  let currentSecond = 0;
  const previousFetch = globalThis.fetch;
  globalThis.fetch = (_url, options) =>
    new Promise((resolve, reject) => {
      const request = {
        body: JSON.parse(options.body),
        second: currentSecond,
        resolve: () =>
          resolve({ ok: true, status: 200, text: async () => '', headers: new Headers() }),
        reject
      };
      sent.push(request);
      options.signal?.addEventListener('abort', () => reject(options.signal.reason));
    });
  const panel = await mountPanel({
    api: { updatePrefillDefaults: (body) => apiClient.updatePrefillDefaults(body) }
  });
  try {
    panel.propsOf('PrefillCommandButtons').onMaxConcurrencyChange('4');
    await panel.settle();
    assert.equal(sent.length, 1);
    assert.deepEqual(sent[0].body, { maxConcurrency: '4' });

    await advanceSeconds(
      t,
      20,
      (sec) => {
        currentSecond = sec;
      },
      async (sec) => {
        if (sec === 2) {
          panel.propsOf('PrefillCommandButtons').onMaxConcurrencyChange('8');
          await panel.settle();
        }
        if (sec >= 2) {
          assert.equal(
            panel.propsOf('PrefillCommandButtons').maxConcurrency,
            '8',
            `control did not hold the second pick at ${sec} s`
          );
        }
        if (sec < 20) {
          assert.equal(sent.length, 1, `second save left at ${sec} s before first answered`);
          assert.equal(panel.notified.length, 0, `unexpected notice at ${sec} s`);
        }
        if (sec === 20) {
          sent[0].resolve();
          await panel.settle();
        }
      }
    );

    assert.equal(sent.length, 2);
    assert.equal(sent[1].second, 20);
    assert.deepEqual(sent[1].body, { maxConcurrency: '8' });
    assert.equal(panel.notified.length, 0);
    assert.deepEqual(timeouts, [30000, 30000]);
    sent[1].resolve();
    await panel.settle();
    assert.equal(panel.propsOf('PrefillCommandButtons').maxConcurrency, '8');
  } finally {
    panel.unmount();
    globalThis.fetch = previousFetch;
  }
});

test('an unanswered prefill defaults save shows one no-answer notice at 30 s and sends the next pick', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  t.mock.method(AbortSignal, 'timeout', (ms) => {
    const controller = new AbortController();
    setTimeout(
      () => controller.abort(new DOMException('The operation timed out.', 'TimeoutError')),
      ms
    );
    return controller.signal;
  });
  const apiClient = await loadApi('prefill-order-30s');
  const sent = [];
  let currentSecond = 0;
  const previousFetch = globalThis.fetch;
  globalThis.fetch = (_url, options) =>
    new Promise((resolve, reject) => {
      const request = {
        body: JSON.parse(options.body),
        second: currentSecond,
        resolve: () =>
          resolve({ ok: true, status: 200, text: async () => '', headers: new Headers() }),
        reject
      };
      sent.push(request);
      options.signal?.addEventListener('abort', () => reject(options.signal.reason));
    });
  const panel = await mountPanel({
    api: { updatePrefillDefaults: (body) => apiClient.updatePrefillDefaults(body) }
  });
  try {
    panel.propsOf('PrefillCommandButtons').onMaxConcurrencyChange('4');
    await panel.settle();
    panel.propsOf('PrefillCommandButtons').onMaxConcurrencyChange('8');
    await panel.settle();

    await advanceSeconds(
      t,
      30,
      (sec) => {
        currentSecond = sec;
      },
      async (sec) => {
        assert.equal(
          panel.propsOf('PrefillCommandButtons').maxConcurrency,
          '8',
          `control did not hold the second pick at ${sec} s`
        );
        if (sec < 30) {
          assert.equal(panel.notified.length, 0, `no-answer notice appeared early at ${sec} s`);
          assert.equal(sent.length, 1, `second save left early at ${sec} s`);
        }
      }
    );

    assert.deepEqual(panel.notified, ['prefill.settings.downloadThreads']);
    assert.equal(sent.length, 2);
    assert.equal(sent[1].second, 30);
    assert.deepEqual(sent[1].body, { maxConcurrency: '8' });
    sent[1].resolve();
    await panel.settle();
  } finally {
    panel.unmount();
    globalThis.fetch = previousFetch;
  }
});

test('a waiting prefill defaults save keeps its order after closing and reopening the page', async () => {
  const shared = [];
  const api = {
    updatePrefillDefaults: (body) =>
      new Promise((resolve, reject) => {
        shared.push({ body, resolve, reject });
      })
  };
  const firstPanel = await mountPanel({ stored: { maxConcurrency: 'auto' }, api });
  let reopened;
  try {
    firstPanel.propsOf('PrefillCommandButtons').onMaxConcurrencyChange('4');
    await firstPanel.settle();
    firstPanel.propsOf('PrefillCommandButtons').onMaxConcurrencyChange('8');
    await firstPanel.settle();
    assert.equal(shared.length, 1);
    assert.equal(firstPanel.propsOf('PrefillCommandButtons').maxConcurrency, '8');

    firstPanel.unmount();
    reopened = await mountPanel({
      stored: { maxConcurrency: 'auto' },
      api,
      saveInTurn: firstPanel.saveInTurn
    });
    assert.equal(reopened.propsOf('PrefillCommandButtons').maxConcurrency, 'auto');
    reopened.propsOf('PrefillCommandButtons').onMaxConcurrencyChange('16');
    await reopened.settle();
    assert.equal(
      shared.length,
      1,
      'picking after reopening sent the third save before the first save answered'
    );
    assert.equal(reopened.propsOf('PrefillCommandButtons').maxConcurrency, '16');

    shared[0].resolve(undefined);
    await reopened.settle();
    assert.equal(shared.length, 2);
    assert.deepEqual(shared[1].body, { maxConcurrency: '8' });
    shared[1].resolve(undefined);
    await reopened.settle();
    assert.equal(shared.length, 3);
    assert.deepEqual(shared[2].body, { maxConcurrency: '16' });
    shared[2].resolve(undefined);
    await reopened.settle();
  } finally {
    reopened?.unmount();
  }
});

test('a waiting prefill defaults save is dropped when the session changes and sent when it stays', async () => {
  for (const { label, nextSession, expectedSent } of [
    { label: 'sign-out', nextSession: null, expectedSent: 1 },
    { label: 'new user', nextSession: 'session-2', expectedSent: 1 },
    { label: 'same session', nextSession: 'session-1', expectedSent: 2 }
  ]) {
    const panel = await mountPanel({
      auth: { isAdmin: true, sessionType: 'admin', sessionId: 'session-1' }
    });
    try {
      panel.propsOf('PrefillCommandButtons').onMaxConcurrencyChange('4');
      await panel.settle();
      panel.propsOf('PrefillCommandButtons').onMaxConcurrencyChange('8');
      await panel.settle();
      panel.queueAuth.sessionId = nextSession;
      await panel.answer(panel.server.sent[0]);
      assert.equal(panel.server.sent.length, expectedSent, label);
      if (panel.server.sent[1]) await panel.answer(panel.server.sent[1]);
    } finally {
      panel.unmount();
    }
  }
});
