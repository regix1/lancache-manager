import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { eventHub, hookStore, turns } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import {
  appTranslator,
  bindLifted,
  declaredValue,
  liftConstArrow,
  make,
  ordersOf
} from './transpile-module.mjs';

/**
 * Management > Remove All, X pressed while an item is in flight. The item's run can still finish
 * after the press (its cancel request failed, or arrived after the run's last cancel check), and its
 * cache files are then gone. The batch card's closing line counts the items whose files were
 * removed, so that item is in the count whether the X lands before or after its run ends.
 *
 * The shipped bulk removal provider and the shipped batch queue run on one hook store; the server's
 * removal requests answer at once, and each run's end is given by the test.
 */

const BULK_CONTEXT = 'src/contexts/BulkRemovalContext/BulkRemovalContext.tsx';
const BATCH_QUEUE = 'src/hooks/useBatchQueue.ts';
const HELPERS = 'src/components/features/management/game-detection/cacheRemovalHelpers.ts';
const CANCELED_KEY = 'management.sections.data.gameCacheRemoveAllCanceled';

const t = (key, options) => appTranslator.t(key, options);

const finalizeBulkRemovalNotification = bindLifted(
  liftConstArrow(HELPERS, 'finalizeBulkRemovalNotification'),
  {
    FULL_PROGRESS_PERCENT: declaredValue(
      'src/contexts/notifications/constants.ts',
      'FULL_PROGRESS_PERCENT'
    )
  }
);

/** The provider over a notification list, with every removal run held until the test ends it. */
const mountBulkRemoval = () => {
  const { hooks, draw } = hookStore();
  const box = { notifications: [] };
  const runEnds = new Map();
  let nextRun = 0;
  const updateNotification = (id, updates) => {
    box.notifications = box.notifications.map((card) =>
      card.id === id
        ? { ...card, ...(typeof updates === 'function' ? updates(card) : updates) }
        : card
    );
  };
  const notifications = {
    addNotification: (input) => {
      box.notifications = [...box.notifications, { ...input, id: 'bulk' }];
      return 'bulk';
    },
    updateNotification,
    runs: [],
    waitForRunEnd: (operationId) => new Promise((resolve) => runEnds.set(operationId, resolve))
  };
  const useNotifications = () => ({ ...notifications, notifications: box.notifications });
  const ApiService = {
    removeServiceFromCache: async () => ({ operationId: `run-${++nextRun}`, status: 'running' }),
    cancelOperation: async () => ({})
  };
  const useBatchQueue = make(
    BATCH_QUEUE,
    'useBatchQueue',
    withStubs(BATCH_QUEUE, {
      ...hooks,
      ApiService,
      useNotifications,
      i18n: { t },
      useErrorHandler: () => ({ notifyError: () => undefined })
    })
  );
  const Removals = make(
    BULK_CONTEXT,
    'BulkRemovalProvider',
    withStubs(BULK_CONTEXT, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t }),
      ApiService,
      useNotifications,
      useSignalR: () => eventHub(),
      useBatchQueue,
      finalizeBulkRemovalNotification,
      BulkRemovalContext: { Provider: 'Provider' }
    })
  );
  const shown = () => draw(() => Removals({ children: null })).props.value;
  return {
    shown,
    runEnds,
    card: () => box.notifications.find((card) => card.id === 'bulk'),
    /** The X on the batch card, as the card's cancel handler marks it. */
    pressX: () =>
      updateNotification('bulk', (card) => ({ details: { ...card.details, canceling: true } }))
  };
};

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
