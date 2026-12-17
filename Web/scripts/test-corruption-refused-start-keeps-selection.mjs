import assert from 'node:assert/strict';
import test from 'node:test';
import { heldPage, hookStore } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { cachedCorruptionScan, corruptionManagerOn, heldTimers } from './removal-managers.mjs';

/**
 * A refused scan start leaves the saved scan as it was. When no saved-scan read was out at the
 * click, the person's checked services, the service they expanded and the detail rows it loaded
 * must still be on the card once the refusal has been handled.
 */

const STEAM_DETAILS = [{ url: '/steam/depot/chunk-1', missCount: 4 }];

const named = (tree, typeName, label) =>
  tree.find((element) => element.type?.name === typeName && element.props['aria-label'] === label);

test('a refused scan start with no saved-scan read out keeps the checked service and its open detail rows', async () => {
  const { hooks, draw, unmount } = hookStore();
  const noop = () => undefined;
  let page;
  const Manager = corruptionManagerOn(hooks, heldTimers(), {
    API_BASE: '/api',
    fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
    useNotifications: () => ({ runs: [], addNotification: noop, isAnyRemovalRunning: false }),
    useErrorHandler: () => ({ notifyError: noop }),
    useNotifySuccess: () => ({ notifySuccess: noop }),
    useCacheScanBlocked: () => ({ available: true, tooltip: '' }),
    ApiService: {
      getCachedCorruptionDetection: (...args) => page.held('cached')(...args),
      getCorruptionDetails: async () => structuredClone(STEAM_DETAILS),
      startCorruptionDetection: async () => {
        throw new Error('scan refused');
      },
      getFetchOptions: (options) => options ?? {}
    }
  });
  const drawOnce = () => draw(() => Manager({ authMode: 'authenticated', mockMode: false }));
  page = heldPage(drawOnce, unmount);
  const tree = () => elementsIn(page.drawOnce(), () => undefined);
  const steamCheckbox = 'management.batchSelect.selectItem {"name":"steam"}';

  try {
    await page.settle();
    assert.equal(page.reads.length, 1, 'the card read the saved scan once');
    page.reads[0].resolve(cachedCorruptionScan);
    await page.settle();

    const checkbox = named(tree(), 'Checkbox', steamCheckbox);
    assert.ok(checkbox, 'the steam row drew its checkbox');
    checkbox.props.onChange();
    await page.settle();
    const expand = named(
      tree(),
      'Button',
      'management.corruption.expandDetails {"service":"steam"}'
    );
    assert.ok(expand, 'the steam row drew its expand button');
    expand.props.onClick();
    await page.settle();
    assert.equal(named(tree(), 'Checkbox', steamCheckbox).props.checked, true, 'steam is checked');
    assert.deepEqual(
      tree().find((element) => element.type?.name === 'CorruptionChunkList')?.props.chunks,
      STEAM_DETAILS,
      'the expanded steam row shows its detail rows'
    );

    // No saved-scan read is out: the only one was answered above.
    const readsBeforeClick = page.reads.length;
    const scanAction = tree().find(
      (element) =>
        element.type?.name === 'ActionMenuItem' && element.props.children === 'common.scan'
    );
    assert.ok(scanAction, 'the scan action was drawn');
    scanAction.props.onClick();
    await page.settle();

    // Any read the refusal sends finds the same saved scan on the server.
    for (const read of page.reads.slice(readsBeforeClick)) read.resolve(cachedCorruptionScan);
    await page.settle();

    const after = tree();
    const wrong = [];
    if (named(after, 'Checkbox', steamCheckbox)?.props.checked !== true) {
      wrong.push('the steam checkbox is no longer checked');
    }
    const collapse = named(
      after,
      'Button',
      'management.corruption.collapseDetails {"service":"steam"}'
    );
    if (collapse?.props['aria-expanded'] !== true) {
      wrong.push('the steam row is no longer expanded');
    }
    const chunkList = after.find((element) => element.type?.name === 'CorruptionChunkList');
    if (JSON.stringify(chunkList?.props.chunks) !== JSON.stringify(STEAM_DETAILS)) {
      wrong.push('the steam detail rows are gone');
    }
    assert.deepEqual(
      wrong,
      [],
      `after a refused scan start with no saved-scan read out, the card must keep what the person had open, but: ${wrong.join('; ')}`
    );
  } finally {
    page.unmount();
  }
});
