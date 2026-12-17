import assert from 'node:assert/strict';
import test from 'node:test';
import { heldPage, hookStore } from './component-hooks.mjs';
import { elementsIn, textsIn } from './component-tree.mjs';
import { corruptionManagerOn, heldTimers } from './removal-managers.mjs';

test('a stale cached corruption read that rejects after a refused scan start still lowers loading', async () => {
  const { hooks, draw, unmount } = hookStore();
  const runs = [];
  const noop = () => undefined;
  let startCalls = 0;
  let page;
  const Manager = corruptionManagerOn(hooks, heldTimers(), {
    API_BASE: '/api',
    fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
    useNotifications: () => ({ runs, addNotification: noop, isAnyRemovalRunning: false }),
    useErrorHandler: () => ({ notifyError: noop }),
    useNotifySuccess: () => ({ notifySuccess: noop }),
    useCacheScanBlocked: () => ({ available: true, tooltip: '' }),
    ApiService: {
      getCachedCorruptionDetection: (...args) => page.held('cached')(...args),
      startCorruptionDetection: async () => {
        startCalls += 1;
        throw new Error('scan refused');
      },
      getFetchOptions: (options) => options ?? {}
    }
  });
  const drawOnce = () => draw(() => Manager({ authMode: 'authenticated', mockMode: false }));
  page = heldPage(drawOnce, unmount);
  try {
    await page.settle();
    assert.equal(page.reads.length, 1, 'initial cached corruption read was not sent');
    const beforeTree = page.drawOnce();
    assert.ok(
      textsIn(beforeTree).includes('management.corruption.loadingCachedData'),
      'loading state should be shown while initial read runs'
    );

    const scanAction = elementsIn(beforeTree, () => undefined).find(
      (element) =>
        element.type?.name === 'ActionMenuItem' && element.props.children === 'common.scan'
    );
    assert.ok(scanAction, 'scan action menu item not found');
    scanAction.props.onClick();
    await page.settle();
    assert.equal(startCalls, 1, 'startScan did not run');
    assert.equal(
      page.reads.length,
      2,
      'refused scan start should trigger a replacement cached read'
    );

    page.reads[0].reject(new Error('stale cached read failed'));
    await page.settle();

    page.reads[1].resolve({ hasCachedResults: false });
    await page.settle();

    const afterTree = page.drawOnce();
    assert.equal(
      textsIn(afterTree).includes('management.corruption.loadingCachedData'),
      false,
      'loading state stayed up after the stale cached read rejected'
    );
    assert.equal(
      elementsIn(afterTree, () => undefined).some((element) => element.type?.name === 'ErrorBlock'),
      false,
      'stale cached read rejection should not write cachedLoadError'
    );
  } finally {
    page.unmount();
  }
});
