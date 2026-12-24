import assert from 'node:assert/strict';
import test from 'node:test';
import { mountBulkRemoval } from './bulk-removal-page.mjs';
import { turns } from './component-hooks.mjs';
import { appTranslator, ordersOf } from './transpile-module.mjs';

/**
 * Management > Remove All, X pressed while an item is in flight. The item's run can still finish
 * after the press (its cancel request failed, or arrived after the run's last cancel check), and its
 * cache files are then gone. The batch card's closing line counts the items whose files were
 * removed, so that item is in the count whether the X lands before or after its run ends.
 *
 * The shipped bulk removal provider and the shipped batch queue run on one hook store; the server's
 * removal requests answer at once, and each run's end is given by the test.
 */

const CANCELED_KEY = 'management.sections.data.gameCacheRemoveAllCanceled';

const t = (key, options) => appTranslator.t(key, options);

const ITEMS = [
  { kind: 'service', service: { service_name: 'steam' } },
  { kind: 'service', service: { service_name: 'wsus' } }
];

test('an item whose run finished after X is counted in the canceled line', async () => {
  for (const order of ordersOf(['X pressed', 'first run completes'])) {
    const page = mountBulkRemoval();
    const running = page.shown().runCacheRemoval(ITEMS, {});
    await turns(5);
    assert.ok(page.runEnds.has('run-1'), 'the first item never sent its removal');

    const ended = new Set();
    const steps = {
      'X pressed': () => page.pressX(),
      'first run completes': () => {
        ended.add('run-1');
        page.runEnds.get('run-1')({ operationId: 'run-1', status: 'completed' });
      }
    };
    for (const step of order) {
      steps[step]();
      await turns(5);
      page.shown();
      await turns(5);
    }
    // Any later item the X reached ends canceled.
    for (const [operationId, end] of page.runEnds) {
      if (!ended.has(operationId)) end({ operationId, status: 'canceled' });
    }
    await running;

    assert.equal(
      page.card().message,
      t(CANCELED_KEY, { count: 1, total: ITEMS.length }),
      `the first item's files were removed, but the canceled line left it out (${order.join(' then ')})`
    );
  }
});
