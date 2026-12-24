import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, hookStore } from './component-hooks.mjs';
import { elementsIn, textsIn } from './component-tree.mjs';
import { cachedCorruptionScan, corruptionManagerOn, heldTimers } from './removal-managers.mjs';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

/**
 * When a local clear, refused scan start, or removal prune retires an in-flight read by moving its
 * epoch or request sequence counter, a follow-up reload must run so newer server results carried by
 * the retired read are not dropped.
 */

const NEWER_CORRUPTION_SCAN = {
  ...cachedCorruptionScan,
  scanId: '33333333-3333-4333-8333-333333333333',
  detectionCounts: { repeated_miss: 5 },
  corruptionCounts: { epic: 5 },
  totalServicesWithCorruption: 1,
  totalCorruptedChunks: 5,
  lastDetectionTime: '2026-11-29T00:00:00Z'
};

const STORAGE = 'src/components/features/management/sections/StorageSection.tsx';

test('CorruptionManager reloads cached detection after deleting the current snapshot while a completion read is in flight', async () => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const noop = () => undefined;
  let page;
  const Manager = corruptionManagerOn(hooks, heldTimers(), {
    API_BASE: '/api',
    fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
    useSignalR: () => hub,
    useNotifications: () => ({ runs: [], addNotification: noop, isAnyRemovalRunning: false }),
    useErrorHandler: () => ({ notifyError: noop }),
    useNotifySuccess: () => ({ notifySuccess: noop }),
    useCacheScanBlocked: () => ({ available: true, tooltip: '' }),
    ApiService: {
      getCachedCorruptionDetection: (...args) => page.held('cached')(...args),
      getFetchOptions: (options) => options ?? {}
    }
  });
  const drawOnce = () => draw(() => Manager({ authMode: 'authenticated', mockMode: false }));
  page = heldPage(drawOnce, unmount);

  try {
    await page.settle();
    assert.equal(page.reads.length, 1, 'initial cached detection read started');
    page.reads[0].resolve(cachedCorruptionScan);
    await page.settle();

    // A newer scan finishes and starts a reload read while the user deletes the old current snapshot.
    hub.deliver('CorruptionDetectionComplete', { detectionMethod: 'repeated_miss' });
    await page.settle();
    assert.equal(page.reads.length, 2, 'completion event started a reload read');

    const historyElement = elementsIn(page.drawOnce(), () => undefined).find(
      (element) => typeof element.props?.onCurrentSnapshotDeleted === 'function'
    );
    assert.ok(historyElement, 'CorruptionScanHistory rendered with onCurrentSnapshotDeleted');
    historyElement.props.onCurrentSnapshotDeleted(cachedCorruptionScan.scanId, 'repeated_miss');
    await page.settle();

    assert.equal(
      page.reads.length,
      3,
      'deleting the current snapshot must start a replacement cached-detection read'
    );

    // The retired completion read answers first and is dropped by the bumped epoch.
    page.reads[1].resolve(NEWER_CORRUPTION_SCAN);
    await page.settle();

    // The replacement read answers with the newer scan and paints it on the card.
    page.reads[2].resolve(NEWER_CORRUPTION_SCAN);
    await page.settle();

    const tree = page.drawOnce();
    assert.equal(
      textsIn(tree).includes('management.corruption.emptyStates.noCachedData.title'),
      false,
      'card must not stay empty when a newer scan exists after deleting the prior current snapshot'
    );
    assert.ok(
      textsIn(tree).includes('epic'),
      'replacement read must render the newer scan service row'
    );
  } finally {
    page.unmount();
  }
});

test('CorruptionManager reloads cached detection after a refused scan start retires an in-flight saved-scan read', async () => {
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
      startCorruptionDetection: async () => {
        throw new Error('scan refused');
      },
      getFetchOptions: (options) => options ?? {}
    }
  });
  const drawOnce = () => draw(() => Manager({ authMode: 'authenticated', mockMode: false }));
  page = heldPage(drawOnce, unmount);

  try {
    await page.settle();
    assert.equal(page.reads.length, 1, 'initial cached detection read started');

    const scanAction = elementsIn(page.drawOnce(), () => undefined).find(
      (element) =>
        element.type?.name === 'ActionMenuItem' && element.props.children === 'common.scan'
    );
    assert.ok(scanAction, 'scan action menu item rendered');
    scanAction.props.onClick();
    await page.settle();

    assert.equal(
      page.reads.length,
      2,
      'refused scan start must trigger a replacement cached-detection read'
    );

    // The pre-click read answers and is dropped because startScan bumped resultEpochRef.
    page.reads[0].resolve(cachedCorruptionScan);
    await page.settle();

    // The replacement read answers and renders the saved scan results.
    page.reads[1].resolve(cachedCorruptionScan);
    await page.settle();

    const tree = page.drawOnce();
    assert.equal(
      textsIn(tree).includes('management.corruption.emptyStates.noCachedData.title'),
      false,
      'card must not show empty state when a saved scan existed behind the refused start'
    );
    assert.ok(
      textsIn(tree).includes('steam'),
      'replacement read after refused start must render the saved scan results'
    );
  } finally {
    page.unmount();
  }
});

test('CorruptionManager keeps a failed saved-scan read on screen when the scan start waits behind another operation', async () => {
  // A waiting scan can be canceled or declined without running, and then no completion event reads
  // the saved scan again, so only a start that ran may take the read failure off the card.
  for (const status of ['queued', 'alreadyRunning']) {
    const shown = [];
    const loads = [];
    await bindLifted(
      liftHookCallback(
        'src/components/features/management/cache/CorruptionManager.tsx',
        'useCallback',
        'startCorruptionDetection('
      ),
      {
        detectionMethod: 'repeated_miss',
        scanBlocked: false,
        scanRequestInFlightRef: { current: false },
        scanRequestRef: { current: 0 },
        waitForRunEnd: () => new Promise(() => undefined),
        setStartingScanAction: () => undefined,
        cachedReadPendingRef: { current: false },
        resultEpochRef: { current: 0 },
        cachedReadRef: { current: 0 },
        setCachedLoadError: (value) => shown.push(value),
        ApiService: {
          startCorruptionDetection: async () => ({ operationId: 'scan', message: '', status })
        },
        missThreshold: 3,
        lookbackDays: 30,
        loadCachedData: () => loads.push('read'),
        notifyError: () => undefined,
        t: (key) => key
      }
    )();
    assert.deepEqual(shown, [], `a ${status} start took the read failure off the card`);
    assert.deepEqual(loads, [], `a ${status} start with no read out read the saved scan again`);
  }
});

test('StorageSection dropOlderEvictedReads schedules a reload only when no evicted removal is running', () => {
  const evictedItemsRequestRef = { current: 0 };
  const isAnyEvictedRemovalRunningRef = { current: false };
  const hasLoadedEvictedItemsRef = { current: true };
  const scheduled = [];
  let fetchCalls = 0;
  const noop = () => undefined;

  const dropOlderEvictedReads = bindLifted(
    liftHookCallback(STORAGE, 'useCallback', 'evictedItemsRequestRef.current += 1'),
    {
      evictedItemsRequestRef,
      setEvictedItemsLoading: noop,
      setEvictedItemsRetrying: noop,
      setEvictedItemsError: noop,
      isAnyEvictedRemovalRunningRef,
      hasLoadedEvictedItemsRef,
      scheduleEvictedItemsRefresh: (callback) => scheduled.push(callback),
      fetchEvictedItems: () => {
        fetchCalls += 1;
      }
    }
  );

  // Idle: retiring an in-flight read schedules one follow-up fetchEvictedItems().
  dropOlderEvictedReads();
  assert.equal(evictedItemsRequestRef.current, 1);
  assert.equal(
    scheduled.length,
    1,
    'dropOlderEvictedReads must schedule a reload when no evicted removal is running'
  );
  scheduled[0]();
  assert.equal(fetchCalls, 1, 'scheduled callback must invoke fetchEvictedItems');

  // Running: another removal is active, so pruning must not schedule a reload yet.
  isAnyEvictedRemovalRunningRef.current = true;
  dropOlderEvictedReads();
  assert.equal(evictedItemsRequestRef.current, 2);
  assert.equal(
    scheduled.length,
    1,
    'dropOlderEvictedReads must skip scheduling while an evicted removal is running'
  );

  // Running, and the retired read was the first one: nothing else fills the list until the other
  // removal ends, so it is read again now.
  hasLoadedEvictedItemsRef.current = false;
  dropOlderEvictedReads();
  assert.equal(scheduled.length, 2, 'the first read was dropped with no read after it');
});
