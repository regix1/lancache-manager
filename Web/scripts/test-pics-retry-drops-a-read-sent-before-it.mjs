import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { failed as failedCrawl, mountProgress, mountRetryStep } from './pics-step.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * The setup wizard's depot step is open on a failed crawl, restored from the page's cache, and the
 * page's progress read is still out. The person presses Retry and the server starts a new crawl.
 * The read sent before the Retry can answer after that, with the old crawl's failure. Once the
 * Retry is sent, that read is older than the Retry: the step never shows the old failure again with
 * a Retry the person can press, which the server would refuse because the new crawl runs. The
 * shipped step is drawn over the shipped progress provider, whose reads are held.
 */

const OLD_START = '2026-11-24T10:00:00Z';
const NEW_START = '2026-11-24T10:05:00Z';
const failed = { ...failedCrawl, startTime: OLD_START };

/** What the server sends when the new crawl starts (`DepotMappingStarted`). */
const started = {
  serviceKey: 'depotMapping',
  operationId: '0c8f3d2e-6a1b-4e5f-9c7d-2b4a6e8f1d3c',
  status: 'running',
  stageKey: 'signalr.depotMapping.starting',
  context: {},
  totalApps: 5000,
  processedApps: 0,
  percentComplete: 0,
  startTime: NEW_START
};

const STEPS = [
  'the Retry start answers that a crawl started',
  'the read sent before the Retry answers with the old failed crawl',
  "the new crawl's Started event arrives"
];

test('a progress read sent before Retry never shows the old failure with a live Retry', async () => {
  const wrong = [];
  const orders = ordersOf(STEPS);
  for (const order of orders) {
    const rebuild = deferred();
    const page = mountProgress(
      { ...failed },
      { getFetchOptions: () => ({}), triggerSteamKitRebuild: () => rebuild.promise }
    );
    try {
      page.shown();
      assert.equal(page.reads.length, 1, 'the page read is not out, so this case proves nothing');
      const step = mountRetryStep(null, { usePicsProgress: page.shown, rebuild });
      assert.equal(
        step.retry()?.props.loading,
        false,
        'the failed crawl offers no Retry, so this case proves nothing'
      );
      step.retry().props.onClick();
      await turns(3);
      for (const name of order) {
        if (name === STEPS[0]) rebuild.resolve({ started: true });
        else if (name === STEPS[1])
          page.reads[0].resolve({ ok: true, json: async () => ({ ...failed }) });
        else page.hub.deliver('DepotMappingStarted', { ...started });
        await turns(4);
        const retry = step.retry();
        if (retry && retry.props.loading !== true)
          wrong.push(`after "${name}" in ${order.join(', ')}`);
      }
    } finally {
      page.unmount();
    }
  }
  assert.ok(orders.length > 0, 'no order of the steps was run');
  assert.deepEqual(
    wrong,
    [],
    'the Retry had started a new crawl, yet the step showed the old crawl as failed with a Retry ' +
      'the person can press again, which the server refuses while the new crawl runs:\n' +
      wrong.join('\n')
  );
});
