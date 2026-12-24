import assert from 'node:assert/strict';
import test from 'node:test';
import {
  bindLifted,
  declaredValue,
  liftConstArrow,
  localFunction,
  parseSource,
  translator
} from './transpile-module.mjs';

const BULK_CONTEXT = 'src/contexts/BulkRemovalContext/BulkRemovalContext.tsx';
const HELPERS = 'src/components/features/management/game-detection/cacheRemovalHelpers.ts';

const bulkSource = parseSource(BULK_CONTEXT);
const lift = (name) => localFunction(bulkSource, name).getText(bulkSource);

test('a Remove All card that reported progress stays Running when its next item starts', async () => {
  let card = null;
  const statusAfterStart = [];
  const updateNotification = (_id, updates) => {
    card = { ...card, ...(typeof updates === 'function' ? updates(card) : updates) };
  };
  // The batch queue's order: open the card, then per item its start, then the item itself.
  const runCacheQueue = async ({ items, openNotification, onItemStart, processItem, finalize }) => {
    const id = openNotification();
    for (let index = 0; index < items.length; index++) {
      onItemStart(items[index], index + 1, items.length, id);
      statusAfterStart.push(card.status);
      await processItem(items[index], {
        setOperationId: () => undefined,
        cancelRun: () => undefined,
        wasCanceled: () => false
      });
    }
    finalize({
      id,
      succeeded: items.length,
      failed: 0,
      canceled: false,
      failedAfterCancel: false,
      total: items.length
    });
  };
  const runCacheRemoval = bindLifted(lift('runCacheRemoval'), {
    cacheRunOptionsRef: { current: null },
    addNotification: (input) => {
      card = { ...input, id: 'bulk-run', startedAt: new Date(0) };
      return card.id;
    },
    updateNotification,
    updateBulkProgress: bindLifted(lift('updateBulkProgress'), {}),
    runCacheQueue,
    // Each item's run reports progress, then ends.
    followBatchItem: async ({ onPercent }) => {
      onPercent(50);
      return { operationId: 'op', status: 'completed' };
    },
    settleBatchItem: bindLifted(lift('settleBatchItem'), {}),
    finalizeBulkRemovalNotification: bindLifted(
      liftConstArrow(HELPERS, 'finalizeBulkRemovalNotification'),
      { FULL_PROGRESS_PERCENT: 100 }
    ),
    SERVICE_REMOVE_NO_LOG_NEEDS_COUNT_KEY: declaredValue(
      BULK_CONTEXT,
      'SERVICE_REMOVE_NO_LOG_NEEDS_COUNT_KEY'
    ),
    SERVICE_REMOVE_NO_LOG_REFUSED_KEY: declaredValue(
      BULK_CONTEXT,
      'SERVICE_REMOVE_NO_LOG_REFUSED_KEY'
    ),
    ApiService: { removeServiceFromCache: async () => ({ operationId: 'op' }) },
    classifyGameFromCacheInfo: () => ({ kind: 'service' }),
    formatServiceLabel: (name) => name,
    FAILED_TO_REMOVE_GAME_I18N_KEY: 'common.error',
    t: translator('en')
  });

  await runCacheRemoval(
    [
      { kind: 'service', service: { service_name: 'wsus' } },
      { kind: 'service', service: { service_name: 'steam' } }
    ],
    {}
  );

  assert.deepEqual(statusAfterStart, ['queued', 'running']);
  assert.equal(card.status, 'completed');
});
