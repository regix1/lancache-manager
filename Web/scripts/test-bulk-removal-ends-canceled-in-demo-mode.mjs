import assert from 'node:assert/strict';
import test from 'node:test';
import { mountBulkRemoval } from './bulk-removal-page.mjs';
import { turns } from './component-hooks.mjs';
import { appTranslator, loadApi, ordersOf } from './transpile-module.mjs';

/**
 * Demo Mode goes on while the second of five items of a bulk removal runs. Demo Mode sends no
 * removal, so the items that are left were never tried: the batch ends as canceled after the items
 * that were removed, and names no failure. The shipped provider, batch queue and API service run;
 * the server's answers and the end of each run are given by the test.
 */

const SERVICES = ['steam', 'wsus', 'epicgames', 'riot', 'blizzard'];
const cacheItems = SERVICES.map((name) => ({ kind: 'service', service: { service_name: name } }));

/** Each bulk removal the provider offers: its items, and the line of a batch that was canceled. */
const REMOVALS = {
  runCacheRemoval: {
    items: cacheItems,
    canceledKey: 'management.sections.data.gameCacheRemoveAllCanceled'
  },
  runEvictedRemoval: {
    items: cacheItems,
    canceledKey: 'management.sections.data.evictionRemoveSelectedCanceled'
  },
  runLogRemoval: {
    items: SERVICES.map((service) => ({ datasource: 'default', service })),
    canceledKey: 'management.batchSelect.batchCanceled'
  }
};

test('a bulk removal still running when Demo Mode goes on ends as canceled, with no failed item', async (t) => {
  const answers = [];
  t.mock.method(
    globalThis,
    'fetch',
    () =>
      new Promise((resolve) => {
        const operationId = `run-${answers.length + 1}`;
        answers.push(() => resolve(Response.json({ operationId, status: 'running' })));
      })
  );
  t.mock.method(console, 'error', () => undefined);

  const offered = Object.keys(mountBulkRemoval().shown()).filter((name) => /^run[A-Z]/.test(name));
  assert.deepEqual(offered.sort(), Object.keys(REMOVALS).sort(), 'the bulk removals of the app');

  const actual = {};
  const expected = {};
  for (const [name, { items, canceledKey }] of Object.entries(REMOVALS)) {
    for (const order of ordersOf(['Demo Mode goes on', 'the second request is answered'])) {
      const label = `${name}, ${order.join(' then ')}`;
      answers.length = 0;
      const ApiService = await loadApi(label);
      const page = mountBulkRemoval(ApiService);
      const completeRun = async (operationId) => {
        page.runEnds.get(operationId)({ operationId, status: 'completed' });
        await turns(5);
      };
      const steps = {
        'Demo Mode goes on': () => {
          ApiService.mockMode = true;
        },
        'the second request is answered': () => answers[1]()
      };

      const running = page.shown()[name](items, {});
      await turns(5);
      answers[0]();
      await turns(5);
      await completeRun('run-1');
      assert.equal(answers.length, 2, `${label}: the second item was sent`);
      for (const step of order) {
        steps[step]();
        await turns(5);
      }
      await completeRun('run-2');
      await running;

      const { status, message } = page.card();
      actual[label] = { requests: answers.length, status, message };
      expected[label] = {
        requests: 2,
        status: 'canceled',
        message: appTranslator.t(canceledKey, { count: 2, total: items.length })
      };
    }
  }
  assert.deepEqual(actual, expected);
});
