import assert from 'node:assert/strict';
import test from 'node:test';
import { mountBulkRemoval } from './bulk-removal-page.mjs';
import { turns } from './component-hooks.mjs';
import {
  appTranslator,
  bindLifted,
  compileToUrl,
  compileTree,
  liftConstArrow,
  loadNotificationModules,
  nextRunRevision,
  operationRunRow,
  pushRun
} from './transpile-module.mjs';

/**
 * Exercises the real useBatchQueue compiled from product source.
 *
 * The behavior under test: canceling a batch must not settle the in-flight item's wait
 * early. The batch card has to stay 'running' until that item's own terminal event has
 * arrived, because findBulkCardOwningType only suppresses a per-item card while the batch
 * card is running or waiting - a batch finalized before the event lands puts a second card
 * ("<game> removal canceled") next to "Bulk removal canceled after N items". The click
 * still has to act immediately: the server-side cancel fires at once (or as soon as the
 * operation id exists), and the card message flips to the canceling line.
 *
 * The batch card also keeps every item operation id it owned, so an item's kept failure stays
 * folded inside the batch card after the batch has moved on or ended, canceled or not.
 */

const moduleUrl = (source) =>
  `data:text/javascript;base64,${Buffer.from(source).toString('base64')}`;

const storeModules = await loadNotificationModules(
  moduleUrl('export default { t: (key) => key, exists: () => true };')
);
const { applyRun, createRunStoreState, deriveNotifications, settleBulkCards } = storeModules;

/**
 * Builds fresh stub modules and a freshly compiled hook per test - data URLs are cached by
 * content, so the nonce keeps one test's state out of the next.
 */
const loadQueueHook = async (nonce) => {
  const reactUrl = moduleUrl(`// ${nonce}
export const __effects = [];
export const useCallback = (fn) => fn;
export const useRef = (initial) => ({ current: initial });
export const useState = (initial) => [initial, () => undefined];
export const useEffect = (fn) => {
  __effects.push(fn);
};`);

  const apiUrl = moduleUrl(`// ${nonce}
export const cancelCalls = [];
/**
 * Failures of the next cancels, in order; a cancel with none left is answered. A promise in the
 * list is the answer itself, for a test that holds it back.
 */
export const cancelFailures = [];
const ApiService = {
  cancelOperation: (opId) => {
    cancelCalls.push(opId);
    const failure = cancelFailures.shift();
    if (failure instanceof Promise) return failure;
    return failure ? Promise.reject(failure) : Promise.resolve({});
  }
};
export default ApiService;`);

  const notificationsUrl = moduleUrl(`// ${nonce}
export const notifications = [];
export const updateNotification = (id, updates) => {
  const found = notifications.find((n) => n.id === id);
  if (found) {
    Object.assign(found, typeof updates === 'function' ? updates(found) : updates);
  }
};
export const useNotifications = () => ({ notifications, updateNotification });`);

  const i18nUrl = moduleUrl(`// ${nonce}
export default { t: (key) => key };`);

  const errorHandlerUrl = moduleUrl(`// ${nonce}
export const shownErrors = [];
export const shownReasons = [];
export const useErrorHandler = () => ({
  notifyError: (message, error, options) => {
    if (options?.silent) return;
    shownErrors.push(message);
    shownReasons.push(typeof error === 'string' ? error : error?.message);
  }
});`);

  const apiErrorUrl = moduleUrl(`// ${nonce}
export class ApiError extends Error {
  constructor(status, message) {
    super(message);
    this.status = status;
  }
}`);

  const hookUrl = await compileToUrl('../src/hooks/useBatchQueue.ts', {
    react: reactUrl,
    '@services/api.service': apiUrl,
    '@services/apiError': apiErrorUrl,
    '@contexts/notifications': notificationsUrl,
    '@/i18n': i18nUrl,
    './useErrorHandler': errorHandlerUrl,
    '@utils/error': await compileTree('../src/utils/error.ts', { '@/i18n': i18nUrl })
  });

  return {
    hook: await import(hookUrl),
    react: await import(reactUrl),
    api: await import(apiUrl),
    errors: await import(errorHandlerUrl),
    ApiError: (await import(apiErrorUrl)).ApiError,
    notificationsModule: await import(notificationsUrl)
  };
};

/** Starts a run whose current item settles only when the test says its terminal event landed. */
const startRun = (hook, notifications, items) => {
  const { run } = hook.useBatchQueue();
  const finalizeCalls = [];
  const itemContexts = [];
  let settleItem;

  const runPromise = run({
    items,
    openNotification: () => {
      notifications.push({
        id: 'bulk',
        type: 'bulk_removal',
        status: 'running',
        details: { itemTypes: ['game_removal'], canceling: false }
      });
      return 'bulk';
    },
    processItem: (_item, ctx) => {
      itemContexts.push(ctx);
      return new Promise((resolve) => {
        settleItem = resolve;
        // Stand-in for the completion wait. If the hook ever hands the item a cancel
        // signal that settles it early again, this resolves on the click instead of on
        // the terminal event, and the finalize-ordering assertions below catch it.
        ctx.signal?.addEventListener?.('abort', () => resolve(false), { once: true });
      });
    },
    finalize: (args) => {
      finalizeCalls.push(args);
    }
  });

  return { runPromise, finalizeCalls, itemContexts, settleCurrentItem: () => settleItem(false) };
};

const clickCancel = (notifications, effects) => {
  notifications.find((n) => n.id === 'bulk').details.canceling = true;
  effects.forEach((effect) => effect());
};

test('cancel keeps the batch card live until the in-flight item settles', async () => {
  const { hook, react, api, notificationsModule } = await loadQueueHook('settle');
  const { notifications } = notificationsModule;

  const { runPromise, finalizeCalls, itemContexts, settleCurrentItem } = startRun(
    hook,
    notifications,
    ['a', 'b']
  );
  itemContexts[0].setOperationId('op-1');

  clickCancel(notifications, react.__effects);

  assert.deepEqual(api.cancelCalls, ['op-1'], 'the click must cancel the in-flight item at once');
  assert.equal(
    notifications.find((n) => n.id === 'bulk').message,
    'common.notifications.canceling',
    'the click must be visible on the card while the item settles'
  );
  await Promise.resolve();
  assert.equal(
    finalizeCalls.length,
    0,
    'the batch card must still be running while its item has not reached its terminal event'
  );

  settleCurrentItem();
  await runPromise;

  assert.deepEqual(finalizeCalls, [
    {
      id: 'bulk',
      succeeded: 0,
      failed: 0,
      unanswered: 0,
      canceled: true,
      failedAfterCancel: false,
      total: 2
    }
  ]);
  assert.equal(itemContexts.length, 1, 'the second item must never start after a cancel');
});

test('a cancel that lands before the operation id fires the cancel when the id arrives', async () => {
  const { hook, react, api, notificationsModule } = await loadQueueHook('deferred');
  const { notifications } = notificationsModule;

  const { runPromise, finalizeCalls, itemContexts, settleCurrentItem } = startRun(
    hook,
    notifications,
    ['a']
  );

  clickCancel(notifications, react.__effects);
  assert.deepEqual(api.cancelCalls, [], 'no id exists yet, so nothing can be canceled');

  itemContexts[0].setOperationId('op-9');
  assert.deepEqual(
    api.cancelCalls,
    ['op-9'],
    'the id arriving after the click must cancel the item rather than let it run out'
  );

  settleCurrentItem();
  await runPromise;
  assert.equal(finalizeCalls[0].canceled, true);
});

for (const [name, failWith] of [
  ['takes too long', () => new DOMException('The operation timed out.', 'TimeoutError')],
  ['loses its connection', () => new TypeError('Failed to fetch')]
])
  test(`a cancel that ${name} says no answer came and the next press sends it again`, async () => {
    const { hook, react, api, errors, notificationsModule } = await loadQueueHook(name);
    const { notifications } = notificationsModule;
    const { runPromise, finalizeCalls, itemContexts, settleCurrentItem } = startRun(
      hook,
      notifications,
      ['a', 'b']
    );
    itemContexts[0].setOperationId('op-1');
    api.cancelFailures.push(failWith());

    clickCancel(notifications, react.__effects);
    await new Promise((resolve) => setImmediate(resolve));
    assert.deepEqual(errors.shownErrors, ['common.notifications.cancelBulkRemoval']);
    assert.deepEqual(errors.shownReasons, ['common.errors.changeNoAnswer']);
    react.__effects.forEach((effect) => effect());
    assert.deepEqual(api.cancelCalls, ['op-1'], 'a render without a press sent the cancel again');

    clickCancel(notifications, react.__effects);
    assert.deepEqual(api.cancelCalls, ['op-1', 'op-1'], 'the second press sent nothing');

    settleCurrentItem();
    await runPromise;
    assert.equal(finalizeCalls[0].canceled, true);
    assert.equal(itemContexts.length, 1, 'the second item must never start after a cancel');
  });

test('a cancel that the server refuses shows the reason and the next press sends it again', async () => {
  const { hook, react, api, errors, ApiError, notificationsModule } =
    await loadQueueHook('refused');
  const { notifications } = notificationsModule;
  const { runPromise, finalizeCalls, itemContexts, settleCurrentItem } = startRun(
    hook,
    notifications,
    ['a', 'b']
  );
  itemContexts[0].setOperationId('op-1');
  const failure = new ApiError(400, 'Operation cannot be canceled');
  api.cancelFailures.push(failure);

  clickCancel(notifications, react.__effects);
  await new Promise((resolve) => setImmediate(resolve));
  assert.deepEqual(errors.shownErrors, ['common.notifications.cancelOperationFailed']);
  assert.deepEqual(errors.shownReasons, [failure.message]);
  const card = notifications.find((n) => n.id === 'bulk');
  assert.equal(card.details.canceling, false, 'the X stays busy after the refusal');
  assert.equal(card.details.cancelRequested, false, 'the X stays busy after the refusal');
  react.__effects.forEach((effect) => effect());
  assert.deepEqual(api.cancelCalls, ['op-1'], 'a render without a press sent the cancel again');

  clickCancel(notifications, react.__effects);
  assert.deepEqual(api.cancelCalls, ['op-1', 'op-1'], 'the second press sent nothing');

  settleCurrentItem();
  await runPromise;
  assert.equal(finalizeCalls[0].canceled, true);
  assert.equal(itemContexts.length, 1, 'the second item must never start after a cancel');
});

test('a cancel that finds no operation shows no error, because the item has ended', async () => {
  const { hook, react, api, errors, ApiError, notificationsModule } = await loadQueueHook('gone');
  const { notifications } = notificationsModule;
  const { runPromise, finalizeCalls, itemContexts, settleCurrentItem } = startRun(
    hook,
    notifications,
    ['a', 'b']
  );
  itemContexts[0].setOperationId('op-1');
  api.cancelFailures.push(new ApiError(404, 'Operation not found'));

  clickCancel(notifications, react.__effects);
  await new Promise((resolve) => setImmediate(resolve));
  assert.deepEqual(errors.shownErrors, []);
  assert.equal(notifications.find((n) => n.id === 'bulk').details.canceling, true);

  settleCurrentItem();
  await runPromise;
  assert.equal(finalizeCalls[0].canceled, true);
});

for (const [name, failWith] of [
  ['refusal', (ApiError) => new ApiError(400, 'Operation cannot be canceled')],
  ['time-out', () => new DOMException('The operation timed out.', 'TimeoutError')]
])
  test(`a cancel ${name} that lands after its item ended shows no error`, async () => {
    const { hook, react, api, errors, ApiError, notificationsModule } = await loadQueueHook(
      `late ${name}`
    );
    const { notifications } = notificationsModule;
    const { runPromise, itemContexts, settleCurrentItem } = startRun(hook, notifications, ['a']);
    itemContexts[0].setOperationId('op-1');
    const late = Promise.withResolvers();
    api.cancelFailures.push(late.promise);

    clickCancel(notifications, react.__effects);
    settleCurrentItem();
    await runPromise;
    late.reject(failWith(ApiError));
    await new Promise((resolve) => setImmediate(resolve));
    assert.deepEqual(errors.shownErrors, []);
  });

test('an uncanceled run still finalizes with its full tally', async () => {
  const { hook, api, notificationsModule } = await loadQueueHook('complete');
  const { notifications } = notificationsModule;
  const { run } = hook.useBatchQueue();
  const finalizeCalls = [];

  await run({
    items: ['a', 'b'],
    openNotification: () => {
      notifications.push({
        id: 'bulk',
        type: 'bulk_removal',
        status: 'running',
        details: { itemTypes: ['game_removal'], canceling: false }
      });
      return 'bulk';
    },
    processItem: () => Promise.resolve(true),
    finalize: (args) => {
      finalizeCalls.push(args);
    }
  });

  assert.deepEqual(finalizeCalls, [
    {
      id: 'bulk',
      succeeded: 2,
      failed: 0,
      unanswered: 0,
      canceled: false,
      failedAfterCancel: false,
      total: 2
    }
  ]);
  assert.deepEqual(api.cancelCalls, []);
});

// The shipped finalize writer, run against the same card the queue writes.
const finalizeBulkRemovalNotification = bindLifted(
  liftConstArrow(
    'src/components/features/management/game-detection/cacheRemovalHelpers.ts',
    'finalizeBulkRemovalNotification'
  ),
  { FULL_PROGRESS_PERCENT: 100 }
);
const FINALIZE_TEXT = {
  completeKey: 'complete',
  partialFailureKey: 'partial',
  canceledKey: 'canceled',
  canceledWithFailuresKey: 'canceledWithFailures'
};

const openBatchCard = (notifications) => () => {
  notifications.push({
    id: 'bulk',
    type: 'bulk_removal',
    status: 'running',
    message: '',
    details: { itemTypes: ['game_removal'], itemOperationIds: [] }
  });
  return 'bulk';
};

const finalizeWith =
  (updateNotification) =>
  ({ id, succeeded, failed, unanswered, canceled, failedAfterCancel, total }) =>
    finalizeBulkRemovalNotification({
      id,
      succeeded,
      failed,
      unanswered,
      total,
      canceled,
      failedAfterCancel,
      t: (key) => key,
      updateNotification,
      text: FINALIZE_TEXT
    });

test('a kept failure stays folded inside a batch that is then canceled', async () => {
  const { hook, react, notificationsModule } = await loadQueueHook('canceled-keeps');
  const { notifications, updateNotification } = notificationsModule;
  const { run } = hook.useBatchQueue();
  let settleSecond;

  const runPromise = run({
    items: ['a', 'b', 'c'],
    openNotification: openBatchCard(notifications),
    processItem: (item, ctx) => {
      ctx.setOperationId(`op-${item}`);
      if (item === 'a') return Promise.reject(new Error('Game removal failed for a'));
      return new Promise((resolve) => {
        settleSecond = resolve;
      });
    },
    finalize: finalizeWith(updateNotification)
  });

  await new Promise((resolve) => setImmediate(resolve));
  clickCancel(notifications, react.__effects);
  settleSecond(false);
  await runPromise;

  const card = notifications.find((n) => n.id === 'bulk');
  assert.equal(card.status, 'canceled', 'a canceled batch ends as canceled');
  assert.equal(card.details.canceled, true);
  assert.deepEqual(card.details.itemOperationIds, ['op-a', 'op-b'], 'no owned id is dropped');
  assert.deepEqual(card.details.itemTypes, ['game_removal']);
  assert.equal(card.details.currentOperationId, undefined);

  const state = pushRun(
    storeModules,
    createRunStoreState(),
    operationRunRow('op-a', {
      operationType: 'gameRemoval',
      name: 'Game Removal',
      status: 'failed',
      error: 'disk full',
      retained: true
    }),
    notifications
  );
  const drawn = deriveNotifications(state, notifications);
  assert.deepEqual(
    drawn.map((n) => n.id),
    ['bulk'],
    'the kept failure draws no card beside the batch card'
  );
  assert.deepEqual(drawn[0].details.closeOperationIds, ['op-a']);
});

test('an item that fails after X ends the batch red and counts it', async () => {
  const { hook, react, notificationsModule } = await loadQueueHook('failed-after-cancel');
  const { notifications, updateNotification } = notificationsModule;
  const { run } = hook.useBatchQueue();
  let failSecond;

  const runPromise = run({
    items: ['a', 'b', 'c'],
    openNotification: openBatchCard(notifications),
    processItem: (item, ctx) => {
      ctx.setOperationId(`op-${item}`);
      return new Promise((_resolve, reject) => {
        failSecond = reject;
      });
    },
    finalize: finalizeWith(updateNotification)
  });

  await new Promise((resolve) => setImmediate(resolve));
  clickCancel(notifications, react.__effects);
  failSecond(new Error('Game removal failed for a'));
  await runPromise;

  const card = notifications.find((n) => n.id === 'bulk');
  assert.equal(card.status, 'failed', 'a failure after X keeps the batch card red');
  assert.equal(card.details.canceled, false);
  assert.equal(card.message, 'canceledWithFailures', 'the failure is counted in the message');
});

test('a warned item of a bulk removal draws its own amber card', () => {
  const notifications = [
    {
      id: 'bulk',
      type: 'bulk_removal',
      status: 'completed',
      message: '',
      details: { itemTypes: ['game_removal'], itemOperationIds: ['op-a'] }
    }
  ];
  const state = pushRun(
    storeModules,
    createRunStoreState(),
    operationRunRow('op-a', {
      operationType: 'gameRemoval',
      name: 'Game Removal',
      status: 'completed',
      retained: true,
      warnings: [{ stageKey: 'datasourcesFailed', context: { datasources: 'beta' } }]
    }),
    notifications
  );

  const drawn = deriveNotifications(state, notifications);
  const itemCard = drawn.find((n) => n.id === 'op-a');
  assert.ok(itemCard, 'the warned item draws a card of its own');
  assert.equal(itemCard.details.notificationType, 'warning');
  const batchCard = drawn.find((n) => n.id === 'bulk');
  assert.equal(batchCard.details.closeOperationIds, undefined, 'the batch card does not own it');
});

test('an item canceled with a warning draws its own card', () => {
  const notifications = [
    {
      id: 'bulk',
      type: 'bulk_removal',
      status: 'canceled',
      message: '',
      details: { itemTypes: ['game_removal'], itemOperationIds: ['op-a'] }
    }
  ];
  const state = pushRun(
    storeModules,
    createRunStoreState(),
    operationRunRow('op-a', {
      operationType: 'gameRemoval',
      name: 'Game Removal',
      status: 'canceled',
      retained: true,
      warnings: [{ stageKey: 'datasourcesFailed', context: { datasources: 'beta' } }]
    }),
    notifications
  );

  const drawn = deriveNotifications(state, notifications);
  const itemCard = drawn.find((n) => n.id === 'op-a');
  assert.ok(itemCard, 'the item canceled with a warning draws a card of its own');
  assert.equal(itemCard.details.canceled, true);
  const batchCard = drawn.find((n) => n.id === 'bulk');
  assert.equal(batchCard.details.closeOperationIds, undefined, 'the batch card does not own it');
});

test('an item that failed before the server answered keeps its amber batch card', async () => {
  const { hook, notificationsModule } = await loadQueueHook('failed-without-run');
  const { notifications, updateNotification } = notificationsModule;
  const { run } = hook.useBatchQueue();

  await run({
    items: ['a', 'b'],
    openNotification: openBatchCard(notifications),
    processItem: (item, ctx) => {
      if (item === 'a') return Promise.reject(new Error('request refused'));
      ctx.setOperationId('op-b');
      return Promise.resolve(true);
    },
    finalize: finalizeWith(updateNotification)
  });

  const card = notifications.find((n) => n.id === 'bulk');
  assert.equal(card.status, 'completed');
  assert.equal(card.details.notificationType, 'warning');
  assert.equal(card.details.failedWithoutRun, true);
  assert.deepEqual(card.details.itemOperationIds, ['op-b']);

  const state = { ...createRunStoreState(), keptBatches: new Set(['bulk']) };
  assert.deepEqual(
    settleBulkCards(state, notifications).release,
    [],
    'no other screen can close that failure, so the batch card waits to be closed here'
  );
});

test('a batch whose every item failed ends red', async () => {
  const { hook, notificationsModule } = await loadQueueHook('all-failed');
  const { notifications, updateNotification } = notificationsModule;
  const { run } = hook.useBatchQueue();

  await run({
    items: ['a', 'b'],
    openNotification: openBatchCard(notifications),
    processItem: (item) => Promise.reject(new Error(`request refused for ${item}`)),
    finalize: finalizeWith(updateNotification)
  });

  const card = notifications.find((n) => n.id === 'bulk');
  assert.equal(card.status, 'failed');
  assert.equal(card.details.notificationType, undefined);
});

test('an amber batch card leaves once the failure folded under it was closed elsewhere', () => {
  const amber = [
    {
      id: 'bulk',
      type: 'bulk_removal',
      status: 'completed',
      message: '',
      details: {
        itemTypes: ['game_removal'],
        itemOperationIds: ['op-a'],
        notificationType: 'warning'
      }
    }
  ];
  const state = { ...createRunStoreState(), keptBatches: new Set(['bulk']) };
  assert.deepEqual(settleBulkCards(state, amber).release, ['bulk']);
});

test('a bulk removal whose item completed with a warning ends amber', () => {
  const notifications = [
    {
      id: 'bulk',
      type: 'bulk_removal',
      status: 'running',
      message: '',
      details: { itemTypes: ['game_removal'], itemOperationIds: ['op-a', 'op-b'] }
    }
  ];
  const updateNotification = (id, updates) => {
    const found = notifications.find((n) => n.id === id);
    Object.assign(found, typeof updates === 'function' ? updates(found) : updates);
  };

  finalizeBulkRemovalNotification({
    id: 'bulk',
    succeeded: 2,
    failed: 0,
    unanswered: 0,
    total: 2,
    canceled: false,
    failedAfterCancel: false,
    warned: 1,
    t: (key) => key,
    updateNotification,
    text: FINALIZE_TEXT
  });

  const card = notifications[0];
  assert.equal(card.status, 'completed');
  assert.equal(card.details.notificationType, 'warning');
  assert.equal(card.detailMessage, 'common.notifications.warnings.bulkItemsWarned');
  assert.deepEqual(card.details.itemOperationIds, ['op-a', 'op-b'], 'the folded item ids stay');
});

test('a timed-out batch item counts as unanswered and does not fail the batch', async () => {
  const { hook, notificationsModule } = await loadQueueHook('timeout-unanswered');
  const { notifications, updateNotification } = notificationsModule;
  const { run } = hook.useBatchQueue();

  await run({
    items: ['a', 'b'],
    openNotification: openBatchCard(notifications),
    processItem: (item, ctx) => {
      if (item === 'a') return Promise.reject(new DOMException('timed out', 'TimeoutError'));
      ctx.setOperationId('op-b');
      return Promise.resolve(true);
    },
    finalize: finalizeWith(updateNotification)
  });

  const card = notifications.find((n) => n.id === 'bulk');
  assert.equal(card.status, 'completed');
  assert.equal(card.details.notificationType, 'warning');
  assert.equal(card.detailMessage, 'common.errors.changeNoAnswer');
  assert.notEqual(card.details.failedWithoutRun, true);
});

test('a timed-out item after X ends the batch canceled with warning, not failed', async () => {
  const { hook, react, notificationsModule } = await loadQueueHook('timeout-after-cancel');
  const { notifications, updateNotification } = notificationsModule;
  const { run } = hook.useBatchQueue();
  let failFirst;

  const runPromise = run({
    items: ['a', 'b'],
    openNotification: openBatchCard(notifications),
    processItem: () =>
      new Promise((_resolve, reject) => {
        failFirst = reject;
      }),
    finalize: finalizeWith(updateNotification)
  });

  await new Promise((resolve) => setImmediate(resolve));
  clickCancel(notifications, react.__effects);
  failFirst(new DOMException('timed out', 'TimeoutError'));
  await runPromise;

  const card = notifications.find((n) => n.id === 'bulk');
  assert.equal(card.status, 'canceled');
  assert.equal(card.details.canceled, true);
  assert.equal(card.details.notificationType, 'warning');
  assert.equal(card.detailMessage, 'common.errors.changeNoAnswer');
  assert.notEqual(card.details.failedWithoutRun, true);
});

for (const [name, xFirst] of [
  ['before', true],
  ['after', false]
])
  test(`a canceled batch leaves once its item's failure is closed elsewhere, X pressed ${name} the id arrived`, async () => {
    const { hook, react, notificationsModule } = await loadQueueHook(`failure-closed-${name}`);
    const { notifications, updateNotification } = notificationsModule;
    const { run } = hook.useBatchQueue();
    let context;
    let failItem;

    const runPromise = run({
      items: ['a', 'b'],
      openNotification: openBatchCard(notifications),
      processItem: (_item, ctx) => {
        context = ctx;
        return new Promise((_resolve, reject) => {
          failItem = reject;
        });
      },
      finalize: finalizeWith(updateNotification)
    });

    if (xFirst) clickCancel(notifications, react.__effects);
    context.setOperationId('op-a');
    if (!xFirst) clickCancel(notifications, react.__effects);
    failItem(new Error('Game removal failed for a'));
    await runPromise;

    const card = notifications.find((n) => n.id === 'bulk');
    assert.equal(card.status, 'failed', 'the batch must end red, or this case proves nothing');
    assert.notEqual(card.details.failedWithoutRun, true, 'the item had a run of this batch');

    const failure = operationRunRow('op-a', {
      operationType: 'gameRemoval',
      name: 'Game Removal',
      status: 'failed',
      error: 'disk full',
      retained: true
    });
    const kept = settleBulkCards(
      pushRun(storeModules, createRunStoreState(), failure, notifications),
      notifications
    );
    assert.deepEqual(kept.release, [], 'the batch card stays while the failure is open');
    const closed = pushRun(
      storeModules,
      kept.next,
      { ...failure, closed: true, revision: nextRunRevision() },
      notifications
    );
    assert.deepEqual(
      settleBulkCards(closed, notifications).release,
      ['bulk'],
      'the failure was closed on another screen, but the red batch card stays'
    );
  });

const warnedRemoval = (operationId) =>
  operationRunRow(operationId, {
    operationType: 'serviceRemoval',
    name: 'Service Removal',
    status: 'completed',
    retained: true,
    warnings: [{ stageKey: 'datasourcesFailed', context: { datasources: 'beta' } }]
  });

test('a batch that waits for an item which left something behind ends amber', async () => {
  const page = mountBulkRemoval();
  const items = ['steam', 'wsus'].map((service_name) => ({
    kind: 'service',
    service: { service_name }
  }));
  const running = page.shown().runCacheRemoval(items, {});
  await turns(5);
  assert.ok(page.runEnds.has('run-1'), 'the batch does not wait for its first item');

  // The end the store reports for the row, handed to the waiting batch as the provider does.
  const [warnedEnd] = applyRun(createRunStoreState(), warnedRemoval('run-1'), {
    keepSuccessVisible: false,
    localCards: [],
    pushed: true
  }).ended;
  page.runEnds.get('run-1')(warnedEnd);
  await turns(5);
  page.runEnds.get('run-2')({ operationId: 'run-2', status: 'completed' });
  await running;

  assert.equal(page.card().status, 'completed');
  assert.equal(page.card().details.notificationType, 'warning', 'the batch card ends green');
  assert.equal(
    page.card().detailMessage,
    appTranslator.t('common.notifications.warnings.bulkItemsWarned', { count: 1 })
  );
});

test('a closed row reports that its run left something behind', () => {
  const [end] = applyRun(
    createRunStoreState(),
    { ...warnedRemoval('op-closed'), closed: true },
    { keepSuccessVisible: false, localCards: [], pushed: true }
  ).ended;
  assert.equal(end.warned, true);
});
