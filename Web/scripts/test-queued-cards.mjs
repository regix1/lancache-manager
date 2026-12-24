import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import {
  bindLifted,
  compileToUrl,
  findSoleNode,
  liftConstArrow,
  loadNotificationModules,
  MemoryStorage,
  moduleUrl,
  nextRunRevision,
  operationRunRow,
  parseSource,
  pushRun,
  server,
  settle,
  translator,
  withBrowser
} from './transpile-module.mjs';
import { openTab, answers } from './tab-page.mjs';
import { dashboardBatch } from './live-refetch-harness.mjs';

const BULK_CONTEXT = 'src/contexts/BulkRemovalContext/BulkRemovalContext.tsx';
const HELPERS = 'src/components/features/management/game-detection/cacheRemovalHelpers.ts';
const BUSY_HOOK = 'src/hooks/useIsEntityBusy.ts';

const en = translator('en');

const loadRunModules = () => {
  globalThis.localStorage = new MemoryStorage();
  globalThis.sessionStorage = new MemoryStorage();
  return loadNotificationModules(
    moduleUrl("export default { t: (key) => key, exists: (key) => key.startsWith('signalr.') };")
  );
};

const liftFunction = (relativePath, name) => {
  const sourceFile = parseSource(
    relativePath,
    relativePath.endsWith('.tsx') ? ts.ScriptKind.TSX : ts.ScriptKind.TS
  );
  return findSoleNode(
    sourceFile,
    `${name} function`,
    (node) => ts.isFunctionDeclaration(node) && node.name?.getText(sourceFile) === name
  ).getText(sourceFile);
};

const liftCallbackArrow = (relativePath, name) => {
  const sourceFile = parseSource(
    relativePath,
    relativePath.endsWith('.tsx') ? ts.ScriptKind.TSX : ts.ScriptKind.TS
  );
  return findSoleNode(
    sourceFile,
    `${name} useCallback`,
    (node) =>
      ts.isVariableDeclaration(node) &&
      node.name.getText(sourceFile) === name &&
      node.initializer !== undefined &&
      ts.isCallExpression(node.initializer) &&
      node.initializer.expression.getText(sourceFile) === 'useCallback'
  ).initializer.arguments[0].getText(sourceFile);
};

const liftRunCacheRemoval = () => liftCallbackArrow(BULK_CONTEXT, 'runCacheRemoval');

test('runStore accepts new wire fields, treats waitingForLogLock as queued while running, and preserves error in locateRun for both writers', async () => {
  const modules = await loadRunModules();

  const logLockRow = operationRunRow('log-lock-1', {
    operationType: 'serviceRemoval',
    name: 'Service Cache Removal (wsus)',
    target: 'wsus',
    status: 'running',
    waitingForLogLock: true,
    blockedByName: null,
    percentComplete: 35,
    message: 'signalr.serviceRemove.starting.default'
  });
  assert.ok(modules.readOperationRun(logLockRow), 'readOperationRun accepts new wire fields');

  let state = pushRun(modules, modules.createRunStoreState(), logLockRow);
  const drawn = modules.deriveNotifications(state, []);
  assert.equal(drawn.length, 1);
  assert.equal(drawn[0].status, 'queued', 'log-lock waiting running row draws as queued');
  const liveRuns = modules.deriveRuns(state);
  assert.equal(liveRuns[0].status, 'running', 'deriveRuns keeps log-lock waiting row running');

  // Once finished, a stale waitingForLogLock flag must not draw the finished row as waiting.
  state = pushRun(
    modules,
    state,
    operationRunRow('log-lock-1', {
      ...logLockRow,
      revision: nextRunRevision(),
      status: 'completed',
      retained: true,
      waitingForLogLock: true,
      filesDeleted: 7,
      bytesFreed: 4096
    })
  );
  const finished = modules.deriveNotifications(state, []);
  assert.equal(finished[0].status, 'completed');
  assert.equal(finished[0].details.filesDeleted, 7);
  assert.equal(finished[0].details.bytesFreed, 4096);

  // Writer 1: closed-row branch preserves error on EndedRecord for locateRun.
  let closedState = modules.createRunStoreState();
  for (const key of [
    'signalr.serviceRemove.noLogNeedsCount',
    'signalr.serviceRemove.noLogRefused'
  ]) {
    const id = `closed-${key}`;
    closedState = pushRun(
      modules,
      closedState,
      operationRunRow(id, {
        operationType: 'serviceRemoval',
        status: 'failed',
        closed: true,
        error: key
      })
    );
    const located = modules.locateRun(closedState, id);
    assert.equal(located.known, true);
    assert.equal(located.terminal?.status, 'failed');
    assert.equal(located.terminal?.error, key, `closed-row writer preserves ${key}`);
  }

  // Writer 2: endEntry preserves error on EndedRecord for locateRun.
  const endedState = pushRun(
    modules,
    modules.createRunStoreState(),
    operationRunRow('ended-no-entry', {
      operationType: 'serviceRemoval',
      status: 'failed',
      retained: false,
      error: 'signalr.serviceRemove.noLogNeedsCount'
    })
  );
  const locatedEnded = modules.locateRun(endedState, 'ended-no-entry');
  assert.equal(locatedEnded.known, true);
  assert.equal(locatedEnded.terminal?.status, 'failed');
  assert.equal(
    locatedEnded.terminal?.error,
    'signalr.serviceRemove.noLogNeedsCount',
    'endEntry writer preserves error'
  );
});

test('scoped and unscoped unmapped_file_removal rows, reloaded counts, and useIsEntityBusy', async () => {
  const modules = await loadRunModules();

  // Scoped unmapped removal: running & completed carry formatted service label and details.service.
  const scopedRunning = operationRunRow('unmapped-wsus', {
    operationType: 'unmappedFileRemoval',
    name: 'Unmapped File Removal',
    target: 'wsus',
    status: 'running',
    message: 'signalr.generic.unknown'
  });
  let state = pushRun(modules, modules.createRunStoreState(), scopedRunning);
  let [card] = modules.deriveNotifications(state, []);
  assert.equal(card.type, 'unmapped_file_removal');
  assert.equal(card.details.service, 'wsus');
  assert.equal(card.detailMessage, 'Wsus');

  // useIsEntityBusy marks that service busy while running and clears when ended.
  const runsStoreUrl = moduleUrl(
    `let currentRuns = [];
     export const setRuns = (runs) => { currentRuns = runs; };
     export const useNotifications = () => ({ runs: currentRuns });`
  );
  const { setRuns } = await import(runsStoreUrl);
  const { useIsEntityBusy } = await import(
    await compileToUrl(`../${BUSY_HOOK}`, {
      react: moduleUrl('export const useMemo = (fn) => fn();'),
      '../contexts/notifications/useNotifications': runsStoreUrl
    })
  );
  setRuns(modules.deriveRuns(state));
  assert.equal(
    useIsEntityBusy({ kind: 'service', service: 'wsus' }),
    true,
    'service busy while running'
  );
  assert.equal(
    useIsEntityBusy({ kind: 'service', service: 'steam' }),
    false,
    'other service not busy'
  );

  // Completed scoped unmapped row carries filesDeleted/bytesFreed and is no longer busy.
  state = pushRun(
    modules,
    state,
    operationRunRow('unmapped-wsus', {
      ...scopedRunning,
      revision: nextRunRevision(),
      status: 'completed',
      retained: true,
      filesDeleted: 12,
      bytesFreed: 2048
    })
  );
  setRuns(modules.deriveRuns(state));
  assert.equal(
    useIsEntityBusy({ kind: 'service', service: 'wsus' }),
    false,
    'service not busy after end'
  );
  [card] = modules.deriveNotifications(state, []);
  assert.equal(card.details.service, 'wsus');
  assert.equal(card.detailMessage, 'Wsus');
  assert.equal(card.details.filesDeleted, 12);
  assert.equal(card.details.bytesFreed, 2048);

  // Unscoped unmapped row carries no service and still carries counts.
  const unscopedState = pushRun(
    modules,
    modules.createRunStoreState(),
    operationRunRow('unmapped-all', {
      operationType: 'unmappedFileRemoval',
      name: 'Unmapped File Removal',
      target: null,
      status: 'completed',
      retained: true,
      filesDeleted: 4,
      bytesFreed: 512
    })
  );
  const [unscopedCard] = modules.deriveNotifications(unscopedState, []);
  assert.equal(unscopedCard.details.service, undefined);
  assert.equal(unscopedCard.detailMessage, undefined);
  assert.equal(unscopedCard.details.filesDeleted, 4);
  assert.equal(unscopedCard.details.bytesFreed, 512);

  // Reload snapshot with Keep Notifications Visible ON vs OFF.
  const reloadRows = [
    operationRunRow('svc-reload', {
      operationType: 'serviceRemoval',
      name: 'Service Cache Removal (wsus)',
      target: 'wsus',
      status: 'completed',
      retained: false,
      filesDeleted: 9,
      bytesFreed: 8192
    }),
    operationRunRow('game-reload', {
      operationType: 'gameRemoval',
      name: 'Game Cache Removal (Half-Life)',
      target: 'Half-Life',
      status: 'completed',
      retained: false,
      filesDeleted: 15,
      bytesFreed: 16384
    })
  ];
  const keptSnap = modules.applySnapshot(
    modules.createRunStoreState(),
    { runs: reloadRows, revision: 500 },
    { keepSuccessVisible: true, localCards: [], requestSeq: 1, issuedSeq: 1, sessionId: null }
  ).next;
  const keptCards = modules.deriveNotifications(keptSnap, []);
  assert.equal(keptCards.length, 2, 'Keep Notifications Visible ON keeps reloaded Completed cards');
  assert.equal(keptCards[0].details.filesDeleted, 9);
  assert.equal(keptCards[0].details.bytesFreed, 8192);
  assert.equal(keptCards[1].details.filesDeleted, 15);
  assert.equal(keptCards[1].details.bytesFreed, 16384);
  assert.equal(keptCards[1].details.logEntriesRemoved, undefined);

  const droppedSnap = modules.applySnapshot(
    modules.createRunStoreState(),
    { runs: reloadRows, revision: 500 },
    { keepSuccessVisible: false, localCards: [], requestSeq: 1, issuedSeq: 1, sessionId: null }
  ).next;
  assert.equal(
    modules.deriveNotifications(droppedSnap, []).length,
    0,
    'Keep Notifications Visible OFF draws no plain Completed card after reload'
  );
});

test('bulk card status lifecycle, progress-before-answer, and Remove All reason lines', async () => {
  const modules = await loadRunModules();
  const updateBulkProgress = bindLifted(liftFunction(BULK_CONTEXT, 'updateBulkProgress'), {});
  const settleBatchItem = bindLifted(liftFunction(BULK_CONTEXT, 'settleBatchItem'), {});
  const finalizeBulkRemovalNotification = bindLifted(
    liftConstArrow(HELPERS, 'finalizeBulkRemovalNotification'),
    { FULL_PROGRESS_PERCENT: 100 }
  );

  // Drive followBatchItem + updateBulkProgress + onStarted through Queued, Running and parked.
  const makeBulkDriver = () => {
    const listeners = new Map();
    const runsRef = { current: [] };
    let card = {
      id: 'bulk-1',
      type: 'bulk_removal',
      status: 'queued',
      message: 'Removing 0 of 2 cached items...',
      progress: 0,
      queuedLeft: 2,
      startedAt: new Date(0),
      details: { itemTypes: ['service_removal', 'game_removal'], itemOperationIds: [] }
    };
    const updateNotification = (_id, updates) => {
      card = { ...card, ...(typeof updates === 'function' ? updates(card) : updates) };
    };
    const on = (name, fn) => {
      if (!listeners.has(name)) listeners.set(name, new Set());
      listeners.get(name).add(fn);
    };
    const off = (name, fn) => listeners.get(name)?.delete(fn);
    const emit = (name, event) => {
      for (const fn of listeners.get(name) ?? []) fn(event);
    };
    let resolveEnd;
    const waitForRunEnd = () => new Promise((resolve) => (resolveEnd = resolve));
    const followBatchItem = bindLifted(liftCallbackArrow(BULK_CONTEXT, 'followBatchItem'), {
      on,
      off,
      runsRef,
      waitForRunEnd
    });
    return {
      getCard: () => card,
      setCard: (next) => (card = next),
      updateNotification,
      emit,
      end: (terminal) => resolveEnd(terminal),
      followBatchItem,
      onPercent: (currentIndex, total) => (inner) =>
        updateBulkProgress({
          bulkNotifId: card.id,
          currentIndex,
          total,
          inner,
          updateNotification
        }),
      onStarted: () => updateNotification(card.id, { status: 'running' })
    };
  };

  // Case A: normal order — waiting before progress, running after progress, stays running while
  // item 2 is in flight, waiting while item 2 is parked via runStore overlay.
  const d1 = makeBulkDriver();
  assert.equal(d1.getCard().status, 'queued');
  let resolvePost1;
  const item1 = d1.followBatchItem({
    progressEvent: 'ServiceRemovalProgress',
    request: () => new Promise((r) => (resolvePost1 = r)),
    ctx: { setOperationId: () => undefined },
    onPercent: d1.onPercent(1, 2),
    onStarted: d1.onStarted
  });
  resolvePost1({ operationId: 'op-1', status: 'running' });
  await Promise.resolve();
  assert.equal(d1.getCard().status, 'queued', 'still queued before first progress event');
  d1.emit('ServiceRemovalProgress', { operationId: 'op-1', percentComplete: 25 });
  assert.equal(d1.getCard().status, 'running', 'flips to running on first progress event');
  d1.end({ operationId: 'op-1', status: 'completed' });
  await item1;
  // Between items / item 2 request in flight: stays running.
  d1.updateNotification('bulk-1', {
    message: 'Removing 2 of 2 - wsus',
    progress: 50,
    queuedLeft: 0
  });
  assert.equal(d1.getCard().status, 'running', 'stays running while item 2 request is in flight');
  // While item 2's server run is parked, runStore overlays waiting.
  d1.setCard({
    ...d1.getCard(),
    details: {
      ...d1.getCard().details,
      currentOperationId: 'op-2',
      itemOperationIds: ['op-1', 'op-2']
    }
  });
  const parkedState = pushRun(
    modules,
    modules.createRunStoreState(),
    operationRunRow('op-2', {
      operationType: 'serviceRemoval',
      target: 'wsus',
      status: 'queued'
    }),
    [d1.getCard()]
  );
  const [overlaid] = modules.deriveNotifications(parkedState, [d1.getCard()]);
  assert.equal(overlaid.status, 'queued', 'parked item overlays queued onto running bulk card');

  // Case B: progress event arrives BEFORE the POST answer resolves, with no later progress.
  const d2 = makeBulkDriver();
  let resolvePostEarly;
  const itemEarly = d2.followBatchItem({
    progressEvent: 'ServiceRemovalProgress',
    request: () => new Promise((r) => (resolvePostEarly = r)),
    ctx: { setOperationId: () => undefined },
    onPercent: d2.onPercent(1, 2),
    onStarted: d2.onStarted
  });
  // Stray progress for another operation must NOT flip the card.
  d2.emit('ServiceRemovalProgress', { operationId: 'other-op', percentComplete: 50 });
  assert.equal(d2.getCard().status, 'queued', 'stray progress does not flip before answer');
  // Real progress for this item arrives before POST answers.
  d2.emit('ServiceRemovalProgress', { operationId: 'op-early', percentComplete: 15 });
  assert.equal(d2.getCard().status, 'queued', 'stays queued until POST names op-early');
  resolvePostEarly({ operationId: 'op-early', status: 'running' });
  await Promise.resolve();
  await Promise.resolve();
  assert.equal(
    d2.getCard().status,
    'running',
    'card reads running once POST resolves after early progress'
  );
  d2.end({ operationId: 'op-early', status: 'completed' });
  await itemEarly;

  // Remove All batches, executed through the real runCacheRemoval callback.
  const runBatchOutcomes = async (outcomes) => {
    let card = null;
    const addNotification = (input) => {
      card = { ...input, id: 'bulk-r', startedAt: new Date(0) };
      return 'bulk-r';
    };
    const updateNotification = (_id, updates) => {
      card = { ...card, ...(typeof updates === 'function' ? updates(card) : updates) };
    };
    let outcomeIndex = 0;
    const runCacheQueue = async ({
      items,
      openNotification,
      onItemStart,
      processItem,
      finalize
    }) => {
      const id = openNotification();
      let succeeded = 0;
      let failed = 0;
      for (let i = 0; i < items.length; i++) {
        onItemStart(items[i], i + 1, items.length, id);
        try {
          await processItem(items[i], {
            setOperationId: () => undefined,
            cancelRun: () => undefined,
            wasCanceled: () => false
          });
          succeeded++;
        } catch {
          failed++;
        }
      }
      finalize({
        id,
        succeeded,
        failed,
        canceled: false,
        failedAfterCancel: false,
        total: items.length
      });
    };
    const runCacheRemoval = bindLifted(liftRunCacheRemoval(), {
      cacheRunOptionsRef: { current: null },
      addNotification,
      updateNotification,
      updateBulkProgress,
      runCacheQueue,
      followBatchItem: async () => outcomes[outcomeIndex++],
      settleBatchItem,
      finalizeBulkRemovalNotification,
      SERVICE_REMOVE_NO_LOG_NEEDS_COUNT_KEY: 'signalr.serviceRemove.noLogNeedsCount',
      SERVICE_REMOVE_NO_LOG_REFUSED_KEY: 'signalr.serviceRemove.noLogRefused',
      ApiService: { removeServiceFromCache: async () => ({ operationId: 'op' }) },
      classifyGameFromCacheInfo: () => ({ kind: 'service' }),
      formatServiceLabel: (name) => name,
      FAILED_TO_REMOVE_GAME_I18N_KEY: 'common.error',
      t: en
    });
    const items = outcomes.map((_, index) => ({
      kind: 'service',
      service: { service_name: `svc-${index}` }
    }));
    await runCacheRemoval(items, {});
    return card;
  };

  // Batch 1: 1 noLogNeedsCount + 1 other error
  const b1 = await runBatchOutcomes([
    { operationId: 'a', status: 'failed', error: 'signalr.serviceRemove.noLogNeedsCount' },
    { operationId: 'b', status: 'failed', error: 'signalr.serviceRemove.failed.generic' }
  ]);
  assert.equal(b1.message, 'Removed 0 cached items, but 2 failed');
  assert.equal(b1.detailMessage, "1 need a count first: open each one's Remove dialog.");

  // Batch 2: 1 noLogRefused
  const b2 = await runBatchOutcomes([
    { operationId: 'a', status: 'failed', error: 'signalr.serviceRemove.noLogRefused' }
  ]);
  assert.equal(
    b2.detailMessage,
    "1 can't be removed: no logged address tells their files apart from other traffic."
  );
  assert.doesNotMatch(b2.detailMessage, /Remove dialog/);

  // Batch 3: both
  const b3 = await runBatchOutcomes([
    { operationId: 'a', status: 'failed', error: 'signalr.serviceRemove.noLogNeedsCount' },
    { operationId: 'b', status: 'failed', error: 'signalr.serviceRemove.noLogRefused' }
  ]);
  assert.equal(
    b3.detailMessage,
    "1 need a count first: open each one's Remove dialog. 1 can't be removed: no logged address tells their files apart from other traffic."
  );

  // Batch 4: neither
  const b4 = await runBatchOutcomes([
    { operationId: 'a', status: 'failed', error: 'signalr.serviceRemove.failed.generic' }
  ]);
  assert.equal(b4.message, 'Removed 0 cached items, but 1 failed');
  assert.equal(b4.detailMessage, undefined);
});

test(
  'browser: queued cards, handoff continuity, log-lock strip, kept-until clock switch, and unmapped counts',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const baseStub = {
        ...answers(),
        '/api/system/schedules/notification-display-mode': { mode: 'full' },
        '/api/system/schedules': [],
        '/api/system/refresh-rate': { refreshRate: 'LIVE' },
        '/api/dashboard/batch': dashboardBatch()
      };

      const waitingRuns = [
        operationRunRow('op-count', {
          operationType: 'cacheFileCount',
          name: 'Cache File Count (Counter-Strike 2)',
          target: 'Counter-Strike 2',
          status: 'queued',
          percentComplete: 0,
          message: 'signalr.cacheFileCount.running'
        }),
        operationRunRow('op-game', {
          operationType: 'gameRemoval',
          name: 'Game Cache Removal (Fortnite)',
          target: 'Fortnite',
          status: 'queued',
          percentComplete: 0,
          message: 'signalr.gameRemove.starting',
          blockedByOperationType: 'cacheFileCount',
          blockedByTarget: 'Counter-Strike 2'
        }),
        operationRunRow('op-service', {
          operationType: 'serviceRemoval',
          name: 'Service Cache Removal (wsus)',
          target: 'wsus',
          status: 'queued',
          percentComplete: 0,
          message: 'signalr.serviceRemove.starting.default'
        }),
        operationRunRow('op-log', {
          operationType: 'logRemoval',
          name: 'Log Removal (riot)',
          target: 'riot',
          status: 'queued',
          percentComplete: 0,
          message: 'signalr.logRemoval.removing'
        })
      ];

      const { context, page, hub } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: server({
          ...baseStub,
          '/api/operations/runs': { runs: waitingRuns, revision: 999 }
        }),
        tab: 'dashboard',
        shown: '.notification-card',
        fixedClock: true
      });
      try {
        const vw = await page.evaluate(() => globalThis.innerWidth);
        assert.equal(vw, 1440);
        await page.evaluate(settle);

        // Every waiting card shows purple clock, "Queued" once, no spinner, no progress bar.
        const waitingAudit = await page.evaluate(() => {
          const cards = [...globalThis.document.querySelectorAll('.notification-card')];
          globalThis.__countCardNode = cards[0];
          return cards.map((card) => {
            const text = card.innerText;
            const queuedMatches = text.match(/queued/gi) ?? [];
            return {
              hasWaitingClass: card.classList.contains('notification-status--waiting'),
              hasClock: card.querySelector('.lucide-clock') !== null,
              hasSpinner: card.querySelector('.lucide-loader-circle') !== null,
              hasProgressBar: card.querySelector('[role="progressbar"]') !== null,
              queuedCount: queuedMatches.length,
              height: card.getBoundingClientRect().height,
              text
            };
          });
        });
        assert.equal(waitingAudit.length, 4);
        for (const card of waitingAudit) {
          assert.equal(card.hasWaitingClass, true);
          assert.equal(card.hasClock, true);
          assert.equal(card.hasSpinner, false);
          assert.equal(card.hasProgressBar, false);
          assert.equal(card.queuedCount, 1, `Queued appears once: ${card.text}`);
        }
        const beforeHeight = waitingAudit[0].height;

        // Handoff step 1: waiting -> running 10% keeps the exact DOM node, non-empty message,
        // and grows only by the progress bar row.
        hub.send(
          'OperationUpdated',
          operationRunRow('op-count', {
            ...waitingRuns[0],
            status: 'running',
            percentComplete: 10,
            message: 'signalr.cacheFileCount.running',
            revision: 1001
          })
        );
        await page.waitForSelector('.notification-progress-track');
        await page.evaluate(settle);

        const runningStep = await page.evaluate(() => {
          const card = globalThis.document.querySelector('.notification-card');
          const msg = card.querySelector('.text-sm.font-medium')?.textContent?.trim() ?? '';
          const barWrap = card.querySelector('[role="progressbar"]')?.parentElement;
          const barStyle = barWrap ? globalThis.getComputedStyle(barWrap) : null;
          const barHeight = barWrap
            ? barWrap.getBoundingClientRect().height + parseFloat(barStyle.marginTop || '0')
            : 0;
          return {
            sameNode: card === globalThis.__countCardNode,
            hasInfoClass: card.classList.contains('notification-status--info'),
            msg,
            height: card.getBoundingClientRect().height,
            barHeight
          };
        });
        assert.equal(runningStep.sameNode, true, 'handoff keeps the card DOM node');
        assert.equal(runningStep.hasInfoClass, true);
        assert.ok(runningStep.msg.length > 0 && !runningStep.msg.includes('waiting'));
        assert.ok(
          Math.abs(runningStep.height - beforeHeight - runningStep.barHeight) <= 1.5,
          `height delta (${runningStep.height - beforeHeight}) matches bar row (${runningStep.barHeight})`
        );

        // Handoff step 2: completed with future expiry shows kept-until line and follows header time-format switch.
        const futureExpiry = new Date(Date.now() + 3600_000).toISOString();
        hub.send(
          'OperationUpdated',
          operationRunRow('op-count', {
            ...waitingRuns[0],
            status: 'completed',
            percentComplete: 100,
            message: 'signalr.cacheFileCount.ready',
            retained: true,
            targetKind: 'steam',
            targetKey: '730',
            resultExpiresAt: futureExpiry,
            revision: 1002
          })
        );
        await page.waitForSelector('.notification-status--success');
        await page.evaluate(settle);
        const completedText24h = await page.locator('.notification-card').first().innerText();
        assert.match(completedText24h, /Count kept until/);

        // Switch 24h -> 12h via preference event so useFormattedDateTime updates without reopening.
        await page.evaluate(() => {
          globalThis.dispatchEvent(
            new globalThis.CustomEvent('preference-changed', {
              detail: { key: 'use24HourFormat', value: false }
            })
          );
        });
        await page.evaluate(settle);
        const completedText12h = await page.locator('.notification-card').first().innerText();
        assert.match(completedText12h, /AM|PM/i, 'kept-until time updates to 12h format in place');

        // Past expiry hides the kept-until line.
        hub.send(
          'OperationUpdated',
          operationRunRow('op-expired-count', {
            operationType: 'cacheFileCount',
            name: 'Cache File Count (Portal)',
            target: 'Portal',
            status: 'completed',
            percentComplete: 100,
            message: 'signalr.cacheFileCount.ready',
            retained: true,
            targetKind: 'steam',
            targetKey: '400',
            resultExpiresAt: new Date(Date.now() - 60_000).toISOString(),
            revision: 1003
          })
        );
        await page.evaluate(settle);
        const expiredText = await page
          .locator('.notification-card', { hasText: 'Portal' })
          .innerText();
        assert.doesNotMatch(expiredText, /Count kept until/, 'past expiry hides kept-until line');

        // Log-lock-waiting running row in full mode draws queued, then switches to running.
        hub.send(
          'OperationUpdated',
          operationRunRow('op-loglock-ui', {
            operationType: 'serviceRemoval',
            name: 'Service Cache Removal (steam)',
            target: 'steam',
            status: 'running',
            waitingForLogLock: true,
            blockedByName: null,
            percentComplete: 25,
            message: 'signalr.serviceRemove.starting.default',
            revision: 1004
          })
        );
        await page.evaluate(settle);
        const logLockCard = page.locator('.notification-card', { hasText: 'steam' }).first();
        assert.equal(
          await logLockCard.evaluate((el) => el.classList.contains('notification-status--waiting')),
          true
        );
        assert.equal(await logLockCard.locator('.lucide-clock').count(), 1);
        assert.equal(await logLockCard.locator('[role="progressbar"]').count(), 0);
        assert.match(await logLockCard.innerText(), /QUEUED/i);

        // Scoped unmapped removal Completed shows service + deleted count; Failed shows no count.
        hub.send(
          'OperationUpdated',
          operationRunRow('op-unmapped-done', {
            operationType: 'unmappedFileRemoval',
            name: 'Unmapped File Removal',
            target: 'wsus',
            status: 'completed',
            retained: true,
            filesDeleted: 8,
            bytesFreed: 1048576,
            message: 'signalr.generic.completed',
            revision: 1005
          })
        );
        hub.send(
          'OperationUpdated',
          operationRunRow('op-unmapped-fail', {
            operationType: 'unmappedFileRemoval',
            name: 'Unmapped File Removal',
            target: 'riot',
            status: 'failed',
            retained: true,
            filesDeleted: 8,
            bytesFreed: 1048576,
            message: 'signalr.generic.failed',
            error: 'disk full',
            revision: 1006
          })
        );
        await page.evaluate(settle);
        const doneUnmapped = await page
          .locator('.notification-card', { hasText: 'UNMAPPED FILE REMOVAL' })
          .filter({ hasText: 'Wsus' })
          .first()
          .innerText();
        assert.match(doneUnmapped, /8 cache files deleted/);
        assert.match(doneUnmapped, /1\.00 MB|1 MB/);

        const failedUnmapped = await page
          .locator('.notification-card', { hasText: 'UNMAPPED FILE REMOVAL' })
          .filter({ hasText: 'Riot' })
          .first()
          .innerText();
        assert.doesNotMatch(
          failedUnmapped,
          /cache files deleted/,
          'failed unmapped draws no count'
        );
      } finally {
        await context.close();
      }

      // Condensed strip: waiting + log-lock-waiting running rows draw full purple segments (100%).
      const condensedRuns = [
        operationRunRow('strip-wait', {
          operationType: 'cacheFileCount',
          name: 'Cache File Count (Counter-Strike 2)',
          target: 'Counter-Strike 2',
          status: 'queued',
          percentComplete: 0,
          message: 'signalr.cacheFileCount.running'
        }),
        operationRunRow('strip-loglock', {
          operationType: 'serviceRemoval',
          name: 'Service Cache Removal (wsus)',
          target: 'wsus',
          status: 'running',
          waitingForLogLock: true,
          blockedByName: null,
          percentComplete: 40,
          message: 'signalr.serviceRemove.starting.default'
        })
      ];
      const condensedCtx = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: server({
          ...baseStub,
          '/api/system/schedules/notification-display-mode': { mode: 'condensed' },
          '/api/operations/runs': { runs: condensedRuns, revision: 999 }
        }),
        tab: 'dashboard',
        shown: '.condensed-strip-seg',
        fixedClock: true
      });
      try {
        await condensedCtx.page.evaluate(settle);
        const segments = await condensedCtx.page.evaluate(() =>
          [...globalThis.document.querySelectorAll('.condensed-strip-seg')].map((seg) => ({
            isWaiting: seg.classList.contains('notification-status--waiting'),
            segFill: seg.style.getPropertyValue('--seg-fill').trim(),
            fillWidth:
              seg.querySelector('.condensed-strip-fill')?.getBoundingClientRect().width ?? 0,
            segWidth: seg.getBoundingClientRect().width
          }))
        );
        assert.equal(segments.length, 2);
        for (const seg of segments) {
          assert.equal(seg.isWaiting, true, 'condensed segment uses waiting purple');
          assert.equal(seg.segFill, '100%', 'condensed waiting segment fills 100%');
          assert.ok(Math.abs(seg.fillWidth - seg.segWidth) <= 1, 'fill spans full segment width');
        }
      } finally {
        await condensedCtx.context.close();
      }
    });
  }
);
